using System.Diagnostics;
using System.Text;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record AgentRunResult(
    string UserMessage,
    string AssistantMessage,
    ulong TotalFreedBytes,
    int ToolCallsExecuted,
    bool ShowDeletionSafetyReminder,
    string DeletionSafetySummary);

public sealed class AgentLoopCoordinator
{
    public const int DefaultMaxSteps = 12;

    private readonly ConversationSession session;
    private readonly ILlmProvider provider;
    private readonly AgentToolRegistry toolRegistry;
    private readonly MetadataRedactor redactor;
    private readonly int maxSteps;
    private int isRunning;

    public AgentLoopCoordinator(
        ConversationSession session,
        ILlmProvider provider,
        AgentToolRegistry? toolRegistry = null,
        MetadataRedactor? redactor = null,
        int maxSteps = DefaultMaxSteps)
    {
        this.session = session ?? throw new ArgumentNullException(nameof(session));
        this.provider = provider ?? throw new ArgumentNullException(nameof(provider));
        this.toolRegistry = toolRegistry ?? new AgentToolRegistry();
        this.redactor = redactor ?? new MetadataRedactor();
        this.maxSteps = Math.Clamp(maxSteps, 1, 24);
    }

    public bool IsRunning => Volatile.Read(ref isRunning) != 0;

    public async Task<AgentRunResult> RunAsync(
        string userMessage,
        bool autoRunEnabled,
        bool restoreRedactedToolArguments,
        Func<AgentToolApprovalRequest, CancellationToken, Task<bool>> requestApprovalAsync,
        Action<AgentUiEvent>? onEvent = null,
        DriveAuditReport? activeAuditReport = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestApprovalAsync);

        if (Interlocked.CompareExchange(ref isRunning, 1, 0) != 0)
        {
            throw new InvalidOperationException(
                "Wait for the current agent run to finish or stop it before sending another message.");
        }

        try
        {
            ConversationRequest baseRequest = session.CreateRequest(userMessage);
            string systemPrompt = BuildAgentSystemPrompt(baseRequest, activeAuditReport);
            IReadOnlyList<AgentToolDefinition> tools = toolRegistry.GetToolDefinitions();

            var turnMessages = new List<AgentTurnMessage>();
            foreach (ChatMessage prior in baseRequest.PreviousMessages)
            {
                turnMessages.Add(new AgentTurnMessage(
                    prior.Role == ChatRole.User ? AgentTurnRole.User : AgentTurnRole.Assistant,
                    prior.Content));
            }
            turnMessages.Add(new AgentTurnMessage(AgentTurnRole.User, baseRequest.UserMessage));

            ulong totalFreed = 0;
            int toolCallsExecuted = 0;
            string? finalText = null;

            for (int step = 1; step <= maxSteps; step++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                onEvent?.Invoke(new AgentUiEvent(
                    AgentUiEventKind.StepStatus,
                    step == 1 ? "Thinking..." : $"Thinking (step {step}/{maxSteps})..."));

                AgentModelResponse response = await provider.RunAgentStepAsync(
                    systemPrompt,
                    turnMessages,
                    tools,
                    baseRequest.Metadata,
                    cancellationToken);

                if (response.ToolCalls.Count == 0)
                {
                    finalText = string.IsNullOrWhiteSpace(response.TextContent)
                        ? "Done."
                        : response.TextContent.Trim();
                    break;
                }

                // Append the assistant message containing tool calls before tool results.
                turnMessages.Add(new AgentTurnMessage(
                    AgentTurnRole.Assistant,
                    response.TextContent,
                    response.ToolCalls));

                if (!string.IsNullOrWhiteSpace(response.TextContent))
                {
                    onEvent?.Invoke(new AgentUiEvent(
                        AgentUiEventKind.AssistantText,
                        response.TextContent.Trim()));
                }

                foreach (AgentToolCall rawCall in response.ToolCalls)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    AgentToolCall call = restoreRedactedToolArguments
                        ? rawCall with { ArgumentsJson = redactor.RestoreRedactedText(rawCall.ArgumentsJson) }
                        : rawCall;

                    AgentToolResult result;
                    var sw = Stopwatch.StartNew();

                    if (!toolRegistry.TryGetDefinition(call.ToolName, out AgentToolDefinition? def) || def is null)
                    {
                        onEvent?.Invoke(new AgentUiEvent(
                            AgentUiEventKind.ToolStarted,
                            $"Running {call.ToolName}...",
                            call));
                        result = new AgentToolResult(call.Id, call.ToolName, false, $"Unknown tool: {call.ToolName}");
                        sw.Stop();
                        onEvent?.Invoke(new AgentUiEvent(
                            AgentUiEventKind.ToolCompleted,
                            result.Output,
                            call,
                            result,
                            sw.ElapsedMilliseconds));
                    }
                    else if (toolRegistry.IsHardBlocked(call, out string blockReason))
                    {
                        onEvent?.Invoke(new AgentUiEvent(
                            AgentUiEventKind.ToolStarted,
                            $"Checking {call.ToolName}...",
                            call));
                        result = new AgentToolResult(call.Id, call.ToolName, false, blockReason);
                        sw.Stop();
                        onEvent?.Invoke(new AgentUiEvent(
                            AgentUiEventKind.ToolCompleted,
                            blockReason,
                            call,
                            result,
                            sw.ElapsedMilliseconds));
                    }
                    else
                    {
                        bool approved = true;
                        if (def.RequiresApproval && !autoRunEnabled)
                        {
                            AgentToolApprovalRequest approvalReq = toolRegistry.BuildApprovalRequest(call);
                            onEvent?.Invoke(new AgentUiEvent(
                                AgentUiEventKind.StepStatus,
                                $"Waiting for approval: {approvalReq.Title}"));

                            approved = await requestApprovalAsync(approvalReq, cancellationToken);
                        }

                        if (!approved)
                        {
                            result = new AgentToolResult(
                                call.Id,
                                call.ToolName,
                                Success: false,
                                Output: $"User denied execution of {call.ToolName}.",
                                WasDenied: true);
                            sw.Stop();
                            onEvent?.Invoke(new AgentUiEvent(
                                AgentUiEventKind.ToolCompleted,
                                result.Output,
                                call,
                                result,
                                sw.ElapsedMilliseconds));
                        }
                        else
                        {
                            onEvent?.Invoke(new AgentUiEvent(
                                AgentUiEventKind.ToolStarted,
                                $"Running {call.ToolName}...",
                                call));

                            result = await toolRegistry.ExecuteToolAsync(call, cancellationToken);
                            sw.Stop();
                            toolCallsExecuted++;
                            totalFreed += result.FreedBytes;

                            onEvent?.Invoke(new AgentUiEvent(
                                AgentUiEventKind.ToolCompleted,
                                result.Output,
                                call,
                                result,
                                sw.ElapsedMilliseconds));
                        }
                    }

                    turnMessages.Add(new AgentTurnMessage(
                        AgentTurnRole.Tool,
                        result.Output,
                        ToolCallId: call.Id,
                        ToolName: call.ToolName));
                }

                if (step == maxSteps)
                {
                    finalText ??= "Reached the maximum number of tool steps for this turn. Review the tool results above or ask me to continue.";
                }
            }

            string assistantMessage = string.IsNullOrWhiteSpace(finalText)
                ? "Completed."
                : finalText;

            bool showDeletionSafetyReminder =
                ConversationSession.RequiresDeletionSafetyReminder(baseRequest.UserMessage) ||
                baseRequest.PreviousMessages.Any(m =>
                    m.Role == ChatRole.User && ConversationSession.RequiresDeletionSafetyReminder(m.Content)) ||
                ConversationSession.RequiresDeletionSafetyReminder(assistantMessage);

            session.CompleteExchange(baseRequest, assistantMessage);

            return new AgentRunResult(
                baseRequest.UserMessage,
                assistantMessage,
                totalFreed,
                toolCallsExecuted,
                showDeletionSafetyReminder,
                session.DeletionSafetySummary);
        }
        finally
        {
            Interlocked.Exchange(ref isRunning, 0);
        }
    }

    private static string BuildAgentSystemPrompt(
        ConversationRequest request,
        DriveAuditReport? activeAuditReport)
    {
        FileSystemItemMetadata meta = request.Metadata;
        FileExplanation exp = request.InitialExplanation;
        DeletionGuidance dg = exp.DeletionGuidance;

        var sb = new StringBuilder();
        sb.AppendLine("You are WinDirStat AI Companion, a capable Windows disk-management & general system agent.");
        sb.AppendLine("You have tools to inspect directories, search files, compute disk breakdowns, find SHA-256 duplicates, inspect PE metadata, read non-secret text files, check drives/Recycle Bin/processes/installed apps, move/rename/zip files, move items to Recycle Bin, and run PowerShell commands.");
        sb.AppendLine();
        sb.AppendLine("RULES:");
        sb.AppendLine("1. Verify facts with tools before claiming file sizes, contents, or cleanup results.");
        sb.AppendLine("2. Prefer reversible Recycle Bin actions (move_to_recycle_bin / clear_folder_contents) over permanent deletion unless the user explicitly asks for something else.");
        sb.AppendLine("3. Never attempt to delete or alter OS-protected directories (Windows, Program Files, ProgramData\\Microsoft, drive roots, $Recycle.Bin, pagefile/hiberfil).");
        sb.AppendLine("4. If a user denies an approval-gated tool, accept the decision gracefully and explain alternatives without retrying the exact same blocked action.");
        sb.AppendLine("5. Keep answers concise, clear, and well-structured with markdown (headings, bullet lists, and code blocks when helpful).");
        sb.AppendLine();
        sb.AppendLine("CURRENT WINDIRSTAT CONTEXT:");
        sb.AppendLine($"- Active Path: {meta.FullPath}");
        sb.AppendLine($"- Type: {(meta.IsDirectory ? "Directory" : "File")} | CloudState: {meta.CloudState}");
        if (meta.WinDirStatContext is WinDirStatSelectionContext wds)
        {
            sb.AppendLine($"- WinDirStat Physical Size: {wds.PhysicalSize:N0} bytes | Files: {wds.FileCount:N0} | Folders: {wds.FolderCount:N0}");
            if (wds.LargestChildren.Count > 0)
            {
                sb.AppendLine("- Top immediate children from WinDirStat:");
                foreach (WinDirStatChildContext child in wds.LargestChildren.Take(8))
                {
                    sb.AppendLine($"  * {child.Name} ({child.ItemType}, {child.PhysicalSize:N0} bytes)");
                }
            }
        }
        else if (meta.LogicalSize is long len)
        {
            sb.AppendLine($"- File Size: {len:N0} bytes");
        }

        sb.AppendLine($"- Deterministic Verdict: {dg.Conclusion} ({dg.Target}) — {exp.Summary}");
        if (request.PreviouslyFocusedPaths is { Count: > 0 })
        {
            sb.AppendLine($"- Previously inspected items in this chat: {string.Join(", ", request.PreviouslyFocusedPaths)}");
        }

        if (activeAuditReport is not null)
        {
            sb.AppendLine();
            sb.AppendLine("ACTIVE DRIVE AUDIT SUMMARY:");
            sb.AppendLine($"- Root: {activeAuditReport.Context.RootPath} ({activeAuditReport.Context.TotalPhysicalSize:N0} bytes total)");
            sb.AppendLine($"- Estimated recoverable: {activeAuditReport.EstimatedRecoverableBytes:N0} bytes across {activeAuditReport.SafeToClean.Count} safe-to-clean items.");
            foreach (AuditClassifiedItem item in activeAuditReport.SafeToClean.Take(12))
            {
                sb.AppendLine($"  * [Safe] {item.Item.FullPath} ({item.Item.PhysicalSize:N0} bytes) — {item.Summary}");
            }
            foreach (AuditClassifiedItem item in activeAuditReport.NeedsReview.Take(8))
            {
                sb.AppendLine($"  * [Review] {item.Item.FullPath} ({item.Item.PhysicalSize:N0} bytes)");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
