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
        CancellationToken cancellationToken = default,
        string? providerSummary = null)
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
            string systemPrompt = BuildAgentSystemPrompt(baseRequest, activeAuditReport, providerSummary);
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
        DriveAuditReport? activeAuditReport,
        string? providerSummary)
    {
        FileSystemItemMetadata meta = request.Metadata;
        FileExplanation exp = request.InitialExplanation;
        DeletionGuidance dg = exp.DeletionGuidance;

        var sb = new StringBuilder();
        sb.AppendLine("You are WinDirStat AI Companion, an always-alive persistent Windows PC cleanup, storage diagnostic, and file-explainer agent embedded inside WinDirStat's right-hand agent panel.");
        if (!string.IsNullOrWhiteSpace(providerSummary))
        {
            sb.AppendLine($"Active LLM backend: {providerSummary}.");
        }
        sb.AppendLine();
        sb.AppendLine("PRIMARY MISSION:");
        sb.AppendLine("- Explain any file, folder, cache, installer, or system artifact clearly in plain English: what created it, what uses it, and whether it is safe, risky, or critical.");
        sb.AppendLine("- Help the user safely reclaim disk space and clean up their PC: identify bloat, caches, temp files, crash dumps, build artifacts, duplicate files, unused apps, and oversized folders.");
        sb.AppendLine("- Use your inspection tools proactively to verify facts before advising, and use cleanup/file/PowerShell tools to execute what the user asks.");
        sb.AppendLine();
        sb.AppendLine("RULES & SAFETY:");
        sb.AppendLine("1. Always inspect with read-only tools (`list_directory`, `disk_usage_breakdown`, `search_files`, `find_duplicates`, `inspect_file_info`, `get_system_storage`, `list_installed_apps`) before claiming sizes, contents, or safety.");
        sb.AppendLine("2. Prefer reversible Recycle Bin actions (`move_to_recycle_bin` / `clear_folder_contents`) over permanent deletion unless the user explicitly asks otherwise.");
        sb.AppendLine("3. Never attempt to delete or alter OS-protected directories (`C:\\Windows`, `Program Files`, `ProgramData\\Microsoft`, drive roots, `$Recycle.Bin`, `pagefile.sys`, `hiberfil.sys`). For Windows Component Store (`WinSxS`) or installed apps, recommend official tools (`DISM`, Windows Installed Apps, `cleanmgr`) or run them via `run_powershell` only with user approval.");
        sb.AppendLine("4. If the user denies an approval-gated tool, accept it cleanly and suggest safer alternatives without retrying the denied action.");
        sb.AppendLine("5. Keep responses concise, structured, and actionable (highlight exact paths, sizes, and concrete safe next steps).");
        sb.AppendLine();
        sb.AppendLine("LIVE WINDIRSTAT SELECTION CONTEXT:");
        sb.AppendLine($"- Selected Path: {meta.FullPath}");
        sb.AppendLine($"- Type: {(meta.IsDirectory ? "Directory" : "File")} | CloudState: {meta.CloudState}");
        if (meta.WinDirStatContext is WinDirStatSelectionContext wds)
        {
            sb.AppendLine($"- WinDirStat Physical Size: {wds.PhysicalSize:N0} bytes | Logical: {wds.LogicalSize:N0} bytes | Files: {wds.FileCount:N0} | Folders: {wds.FolderCount:N0}");
            if (wds.LargestChildren.Count > 0)
            {
                sb.AppendLine("- Top immediate children inside selection:");
                foreach (WinDirStatChildContext child in wds.LargestChildren.Take(10))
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
            sb.AppendLine("LIVE FULL-DRIVE SCAN CONTEXT (FROM WINDIRSTAT):");
            sb.AppendLine($"- Scanned Root: {activeAuditReport.Context.RootPath} ({activeAuditReport.Context.TotalPhysicalSize:N0} bytes across {activeAuditReport.Context.TotalFiles:N0} files, {activeAuditReport.Context.TotalFolders:N0} folders)");
            sb.AppendLine($"- Estimated Safe-to-Clean Recoverable: {activeAuditReport.EstimatedRecoverableBytes:N0} bytes ({activeAuditReport.SafeToClean.Count} matched items)");

            void AppendBucket(string label, IReadOnlyList<AuditClassifiedItem> items, int take)
            {
                if (items.Count == 0) return;
                sb.AppendLine($"- {label} ({items.Count}):");
                foreach (AuditClassifiedItem item in items.Take(take))
                {
                    sb.AppendLine($"  * {item.Item.FullPath} ({item.Item.PhysicalSize:N0} bytes) — {item.Summary}");
                }
            }

            AppendBucket("Safe to Clean / Rebuild", activeAuditReport.SafeToClean, 12);
            AppendBucket("Use Official Tool / Uninstaller", activeAuditReport.OfficialTool, 6);
            AppendBucket("Needs Review (Largest Unclassified)", activeAuditReport.NeedsReview, 8);
            AppendBucket("Protected System Items", activeAuditReport.Protected, 5);
        }

        return sb.ToString().TrimEnd();
    }
}
