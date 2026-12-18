using System.IO;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record TimelineEntryDto(
    string Id,
    string Kind,
    string Content,
    string? ToolCallId = null,
    string? ToolName = null,
    string? ArgumentsJson = null,
    string? Status = null,
    string? Output = null,
    long DurationMs = 0,
    ulong FreedBytes = 0,
    string? ApprovalTitle = null,
    string? ApprovalSummary = null,
    string? ApprovalTarget = null,
    string? RiskLabel = null,
    bool Resolved = false);

public sealed record SelectionSnapshotDto(
    string FullPath,
    string Name,
    string Extension,
    bool IsDirectory,
    ulong? PhysicalSize,
    ulong? LogicalSize,
    ulong FileCount,
    ulong FolderCount,
    string CloudState,
    string LastModifiedLocal,
    string Conclusion,
    string Target,
    string Summary,
    string RecommendedAction,
    string SourceLabel,
    string? BadgeLabel,
    IReadOnlyList<string> Evidence,
    IReadOnlyList<WinDirStatChildContext> LargestChildren,
    IReadOnlyList<ProposedFileAction> ProposedActions);

public sealed record ScanAuditBucketItemDto(
    string FullPath,
    string Name,
    string ItemType,
    ulong PhysicalSize,
    ulong LogicalSize,
    string Bucket,
    string Category,
    string Summary,
    string ActionKind,
    string ActionLabel,
    string ActionTarget,
    bool SupportsRecycleBin,
    bool SupportsClearContents);

public sealed record ScanSnapshotDto(
    string RootPath,
    string RootName,
    ulong TotalPhysicalSize,
    ulong TotalLogicalSize,
    ulong TotalFiles,
    ulong TotalFolders,
    ulong EstimatedRecoverableBytes,
    IReadOnlyList<ScanAuditBucketItemDto> SafeToClean,
    IReadOnlyList<ScanAuditBucketItemDto> OfficialTool,
    IReadOnlyList<ScanAuditBucketItemDto> Protected,
    IReadOnlyList<ScanAuditBucketItemDto> NeedsReview);

public sealed record SettingsSnapshotDto(
    string PresetId,
    LlmProviderType ProviderType,
    string Endpoint,
    string Model,
    bool HasApiKey,
    bool CloudConsentGiven,
    bool RedactCloudMetadata,
    bool AutoRunAgentActions);

public sealed record HistorySummaryDto(
    string Id,
    string Title,
    DateTime UpdatedUtc,
    int MessageCount,
    string? PrimaryPath);

public sealed record WorkspaceSnapshotDto(
    SettingsSnapshotDto Settings,
    IReadOnlyList<ProviderPreset> Presets,
    string ProviderSummary,
    string ActiveTab,
    bool IsRunning,
    string StepStatus,
    ulong FreedBytes,
    ScanSnapshotDto? Scan,
    SelectionSnapshotDto Selection,
    IReadOnlyList<TimelineEntryDto> Timeline,
    AgentToolApprovalRequest? PendingApproval,
    IReadOnlyList<HistorySummaryDto> History);

public sealed record SettingsUpdateInput(
    LlmProviderType? ProviderType = null,
    string? PresetId = null,
    string? Endpoint = null,
    string? Model = null,
    string? ApiKey = null,
    bool ClearApiKey = false,
    bool? CloudConsentGiven = null,
    bool? RedactCloudMetadata = null,
    bool? AutoRunAgentActions = null);

public sealed record QuickActionInput(
    string Kind,
    string? TargetPath = null,
    string? Command = null);

public sealed record BatchAuditCleanInput(
    IReadOnlyList<string>? MovePaths = null,
    IReadOnlyList<string>? ClearFolderPaths = null);

public sealed class AgentWorkspaceState : IDisposable
{
    private readonly object syncRoot = new();
    private readonly AppSettingsStore settingsStore;
    private readonly ChatHistoryStore historyStore;
    private readonly FileSystemMetadataCollector metadataCollector = new();
    private readonly AgentToolRegistry toolRegistry;
    private readonly Func<AppSettings, ILlmProvider>? providerFactoryOverride;

    private AppSettings settings;
    private FileSystemItemMetadata selectedMetadata;
    private KnownPathMatch? knownPathMatch;
    private WindowsEnrichedFacts? enrichedFacts;
    private FileExplanation currentExplanation;
    private DriveAuditReport? liveScanReport;
    private ConversationSession session;
    private readonly List<TimelineEntryDto> timeline = [];
    private string activeTab = "chat";
    private string activeSessionId = Guid.NewGuid().ToString("N");
    private DateTime activeSessionCreatedUtc = DateTime.UtcNow;
    private ulong sessionFreedBytes;
    private bool isRunning;
    private string stepStatus = string.Empty;
    private CancellationTokenSource? runCts;
    private AgentToolApprovalRequest? pendingApproval;
    private TaskCompletionSource<bool>? pendingApprovalTcs;
    private bool disposed;

    public AgentWorkspaceState(
        AppSettingsStore? settingsStore = null,
        ChatHistoryStore? historyStore = null,
        AgentToolRegistry? toolRegistry = null,
        Func<AppSettings, ILlmProvider>? providerFactoryOverride = null)
    {
        this.settingsStore = settingsStore ?? new AppSettingsStore();
        this.historyStore = historyStore ?? new ChatHistoryStore();
        this.toolRegistry = toolRegistry ?? new AgentToolRegistry();
        this.providerFactoryOverride = providerFactoryOverride;

        settings = this.settingsStore.Load();

        string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
        selectedMetadata = CreateDefaultMetadata(systemRoot);
        knownPathMatch = KnownPathKnowledgeBase.TryMatch(selectedMetadata);
        enrichedFacts = null;
        currentExplanation = BuildSelectionExplanation(selectedMetadata, knownPathMatch, enrichedFacts);
        session = new ConversationSession(selectedMetadata, currentExplanation);
    }

    public event Action<string, object>? EventPublished;

    public WorkspaceSnapshotDto GetSnapshot()
    {
        lock (syncRoot)
        {
            return BuildSnapshotLocked();
        }
    }

    public AppSettings GetCurrentSettings()
    {
        lock (syncRoot)
        {
            return settings;
        }
    }

    public void UpdateScanContext(WinDirStatAuditContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DriveAuditReport report = DriveAuditAnalyzer.Analyze(context);

        lock (syncRoot)
        {
            liveScanReport = report;
        }

        PublishEvent("state_changed", GetSnapshot());
    }

    public void OpenDriveAudit(WinDirStatAuditContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DriveAuditReport report = DriveAuditAnalyzer.Analyze(context);

        lock (syncRoot)
        {
            liveScanReport = report;
            activeTab = "audit";
        }

        WorkspaceSnapshotDto snapshot = GetSnapshot();
        PublishEvent("audit_opened", snapshot);
        PublishEvent("state_changed", snapshot);
    }

    public SelectionSnapshotDto UpdateSelectionContext(WinDirStatSelectionContext context, bool recordFocusDivider = false)
    {
        ArgumentNullException.ThrowIfNull(context);

        FileSystemItemMetadata metadata = BuildMetadataFromSelection(context);
        KnownPathMatch? kb = KnownPathKnowledgeBase.TryMatch(metadata);
        WindowsEnrichedFacts? facts = WindowsMetadataEnricher.TryCollect(metadata);
        FileExplanation explanation = BuildSelectionExplanation(metadata, kb, facts);

        lock (syncRoot)
        {
            bool changedPath = !string.Equals(
                selectedMetadata.FullPath,
                metadata.FullPath,
                StringComparison.OrdinalIgnoreCase);

            selectedMetadata = metadata;
            knownPathMatch = kb;
            enrichedFacts = facts;
            currentExplanation = explanation;

            if (!isRunning)
            {
                session.SwitchFocus(metadata, explanation);
            }

            if (recordFocusDivider && changedPath && timeline.Count > 0)
            {
                timeline.Add(new TimelineEntryDto(
                    Id: Guid.NewGuid().ToString("N"),
                    Kind: "focus",
                    Content: metadata.FullPath));
            }
        }

        WorkspaceSnapshotDto snapshot = GetSnapshot();
        PublishEvent("state_changed", snapshot);
        return snapshot.Selection;
    }

    public Task<bool> ExplainSelectionAsync(WinDirStatSelectionContext context)
    {
        SelectionSnapshotDto selection = UpdateSelectionContext(context, recordFocusDivider: true);
        lock (syncRoot)
        {
            activeTab = "chat";
        }

        string prompt = selection.IsDirectory
            ? $"Explain what '{selection.FullPath}' is ({FormatBytes((long)(selection.PhysicalSize ?? 0))}), what inside it takes the most space, and whether anything inside is safe to clean up."
            : $"Explain what '{selection.FullPath}' is ({FormatBytes((long)(selection.PhysicalSize ?? 0))}), what created/uses it, and whether it is safe to delete.";

        return Task.FromResult(StartUserMessage(prompt));
    }

    public void SetActiveTab(string tab)
    {
        string normalized = string.Equals(tab, "audit", StringComparison.OrdinalIgnoreCase) ? "audit" : "chat";
        lock (syncRoot)
        {
            activeTab = normalized;
        }

        PublishEvent("state_changed", GetSnapshot());
    }

    public void StartNewChat()
    {
        StopCurrentRun();

        lock (syncRoot)
        {
            activeSessionId = Guid.NewGuid().ToString("N");
            activeSessionCreatedUtc = DateTime.UtcNow;
            timeline.Clear();
            stepStatus = string.Empty;
            pendingApproval = null;
            pendingApprovalTcs = null;
            session = new ConversationSession(selectedMetadata, currentExplanation);
            activeTab = "chat";
        }

        PublishEvent("state_changed", GetSnapshot());
    }

    public bool StartUserMessage(string rawMessage)
    {
        string message = (rawMessage ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(message))
        {
            throw new ArgumentException("Message cannot be empty.", nameof(rawMessage));
        }

        AppSettings activeSettings;
        DriveAuditReport? auditSnapshot;
        ConversationSession activeSession;
        CancellationTokenSource cts;
        TimelineEntryDto userEntry;

        lock (syncRoot)
        {
            if (isRunning)
            {
                return false;
            }

            isRunning = true;
            stepStatus = "Starting...";
            activeTab = "chat";
            pendingApproval = null;
            pendingApprovalTcs = null;
            runCts?.Dispose();
            runCts = new CancellationTokenSource();
            cts = runCts;
            activeSettings = settings;
            auditSnapshot = liveScanReport;
            session.SwitchFocus(selectedMetadata, currentExplanation);
            activeSession = session;

            userEntry = new TimelineEntryDto(
                Id: Guid.NewGuid().ToString("N"),
                Kind: "user",
                Content: message);
            timeline.Add(userEntry);
        }

        PublishEvent("state_changed", GetSnapshot());
        _ = Task.Run(() => ExecuteAgentRunAsync(message, activeSettings, activeSession, auditSnapshot, cts));
        return true;
    }

    public void StopCurrentRun()
    {
        TaskCompletionSource<bool>? approvalTcs;
        CancellationTokenSource? cts;
        lock (syncRoot)
        {
            cts = runCts;
            approvalTcs = pendingApprovalTcs;
            pendingApprovalTcs = null;
            pendingApproval = null;
        }

        approvalTcs?.TrySetResult(false);
        try
        {
            cts?.Cancel();
        }
        catch
        {
        }
    }

    public bool ResolveApproval(string callId, bool approved)
    {
        TaskCompletionSource<bool>? tcs;
        lock (syncRoot)
        {
            if (pendingApproval is null ||
                (!string.IsNullOrEmpty(callId) && !string.Equals(pendingApproval.CallId, callId, StringComparison.Ordinal)))
            {
                return false;
            }

            tcs = pendingApprovalTcs;
            pendingApprovalTcs = null;

            for (int i = timeline.Count - 1; i >= 0; i--)
            {
                if (timeline[i].Kind == "approval" && timeline[i].ToolCallId == pendingApproval.CallId)
                {
                    timeline[i] = timeline[i] with
                    {
                        Resolved = true,
                        Status = approved ? "approved" : "denied"
                    };
                    break;
                }
            }

            pendingApproval = null;
        }

        tcs?.TrySetResult(approved);
        PublishEvent("state_changed", GetSnapshot());
        return true;
    }

    public WorkspaceSnapshotDto UpdateSettings(SettingsUpdateInput input)
    {
        ArgumentNullException.ThrowIfNull(input);

        lock (syncRoot)
        {
            LlmProviderType providerType = input.ProviderType ?? settings.ProviderType;
            string endpoint = input.Endpoint is not null ? input.Endpoint.Trim() : settings.Endpoint;
            string model = input.Model is not null ? input.Model.Trim() : settings.Model;

            if (input.PresetId is not null)
            {
                ProviderPreset? preset = ProviderPreset.FindById(input.PresetId);
                if (preset is not null)
                {
                    providerType = preset.ProviderType;
                    if (string.IsNullOrWhiteSpace(input.Endpoint))
                    {
                        endpoint = preset.DefaultBaseUrl;
                    }
                    if (string.IsNullOrWhiteSpace(input.Model))
                    {
                        model = preset.DefaultModel;
                    }
                }
            }

            string? encryptedKey = settings.EncryptedApiKey;
            if (input.ClearApiKey)
            {
                encryptedKey = null;
            }
            else if (!string.IsNullOrWhiteSpace(input.ApiKey))
            {
                encryptedKey = DpapiSecretProtector.Protect(input.ApiKey.Trim());
            }

            settings = new AppSettings
            {
                ProviderType = providerType,
                Endpoint = string.IsNullOrWhiteSpace(endpoint) ? AppSettings.DefaultEndpoint : endpoint,
                Model = string.IsNullOrWhiteSpace(model) ? AppSettings.DefaultModel : model,
                EncryptedApiKey = encryptedKey,
                CloudConsentGiven = input.CloudConsentGiven ?? settings.CloudConsentGiven,
                RedactCloudMetadata = input.RedactCloudMetadata ?? settings.RedactCloudMetadata,
                AutoRunAgentActions = input.AutoRunAgentActions ?? settings.AutoRunAgentActions
            };

            settingsStore.Save(settings);
        }

        WorkspaceSnapshotDto snapshot = GetSnapshot();
        PublishEvent("state_changed", snapshot);
        return snapshot;
    }

    public async Task<ConnectionTestResult> TestSettingsAsync(
        SettingsUpdateInput? previewInput = null,
        CancellationToken cancellationToken = default)
    {
        AppSettings candidate;
        string? plaintextOverride = null;

        lock (syncRoot)
        {
            candidate = settings;
            if (previewInput is not null)
            {
                LlmProviderType providerType = previewInput.ProviderType ?? candidate.ProviderType;
                string endpoint = !string.IsNullOrWhiteSpace(previewInput.Endpoint)
                    ? previewInput.Endpoint.Trim()
                    : candidate.Endpoint;
                string model = !string.IsNullOrWhiteSpace(previewInput.Model)
                    ? previewInput.Model.Trim()
                    : candidate.Model;

                candidate = candidate with
                {
                    ProviderType = providerType,
                    Endpoint = endpoint,
                    Model = model
                };

                if (!string.IsNullOrWhiteSpace(previewInput.ApiKey))
                {
                    plaintextOverride = previewInput.ApiKey.Trim();
                }
            }
        }

        return await LlmProviderFactory.TestConnectionAsync(
            candidate,
            plaintextOverride,
            cancellationToken: cancellationToken);
    }

    public async Task<FileActionExecutionResult> ExecuteQuickActionAsync(
        QuickActionInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        if (!Enum.TryParse<FileActionKind>(input.Kind, ignoreCase: true, out FileActionKind kind))
        {
            return new FileActionExecutionResult(false, $"Unsupported action kind '{input.Kind}'.", 0, 0, 0);
        }

        string target = (input.TargetPath ?? input.Command ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(target))
        {
            lock (syncRoot)
            {
                target = selectedMetadata.FullPath;
            }
        }

        var proposed = new ProposedFileAction(
            Id: "quick-action",
            Kind: kind,
            Title: input.Kind,
            Description: target,
            TargetPathOrCommandId: target,
            EstimatedBytes: null,
            IsUndoableViaRecycleBin: kind == FileActionKind.MoveToRecycleBin);

        FileActionExecutionResult result = await SafeFileActionExecutor.ExecuteAsync(proposed, cancellationToken);
        if (result.Success && result.FreedBytes > 0)
        {
            lock (syncRoot)
            {
                sessionFreedBytes += result.FreedBytes;
            }
        }

        PublishEvent("state_changed", GetSnapshot());
        return result;
    }

    public async Task<FileActionExecutionResult> CleanAuditBatchAsync(
        BatchAuditCleanInput input,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);

        ulong totalFreed = 0;
        int processed = 0;
        int skipped = 0;
        var notes = new List<string>();

        if (input.ClearFolderPaths is { Count: > 0 })
        {
            foreach (string path in input.ClearFolderPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                FileActionExecutionResult res = await SafeFileActionExecutor.ClearFolderContentsAsync(path, cancellationToken);
                if (res.Success)
                {
                    totalFreed += res.FreedBytes;
                    processed += Math.Max(1, res.ItemsProcessed);
                }
                else
                {
                    skipped += Math.Max(1, res.ItemsSkipped);
                    notes.Add(res.Summary);
                }
            }
        }

        if (input.MovePaths is { Count: > 0 })
        {
            foreach (string path in input.MovePaths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                FileActionExecutionResult res = await SafeFileActionExecutor.MoveToRecycleBinAsync(path, cancellationToken);
                if (res.Success)
                {
                    totalFreed += res.FreedBytes;
                    processed += Math.Max(1, res.ItemsProcessed);
                }
                else
                {
                    skipped += Math.Max(1, res.ItemsSkipped);
                    notes.Add(res.Summary);
                }
            }
        }

        if (totalFreed > 0)
        {
            lock (syncRoot)
            {
                sessionFreedBytes += totalFreed;
            }
        }

        PublishEvent("state_changed", GetSnapshot());
        bool anySuccess = processed > 0 || (skipped == 0 && totalFreed > 0);
        string summary = notes.Count > 0
            ? $"Processed {processed} item(s), freed {FormatBytes((long)totalFreed)}. Notes: {string.Join("; ", notes.Take(3))}"
            : $"Moved {processed} item(s) to the Recycle Bin · freed {FormatBytes((long)totalFreed)}.";

        return new FileActionExecutionResult(anySuccess, summary, totalFreed, processed, skipped);
    }

    public IReadOnlyList<HistorySummaryDto> ListHistory(int limit = 30)
    {
        return historyStore
            .ListSummaries(limit)
            .Select(r => new HistorySummaryDto(
                r.Id,
                r.Title,
                r.UpdatedUtc,
                r.Messages.Count,
                r.FocusedPaths.FirstOrDefault()))
            .ToArray();
    }

    public bool LoadHistorySession(string sessionId)
    {
        ChatSessionRecord? record = historyStore.Load(sessionId);
        if (record is null)
        {
            return false;
        }

        StopCurrentRun();

        lock (syncRoot)
        {
            activeSessionId = record.Id;
            activeSessionCreatedUtc = record.CreatedUtc;
            timeline.Clear();

            string? focusPath = record.FocusedPaths.LastOrDefault();
            if (!string.IsNullOrWhiteSpace(focusPath))
            {
                try
                {
                    FileSystemItemMetadata restored = CreateDefaultMetadata(focusPath);
                    selectedMetadata = restored;
                    knownPathMatch = KnownPathKnowledgeBase.TryMatch(restored);
                    enrichedFacts = WindowsMetadataEnricher.TryCollect(restored);
                    currentExplanation = BuildSelectionExplanation(restored, knownPathMatch, enrichedFacts);
                }
                catch
                {
                }
            }

            session = new ConversationSession(selectedMetadata, currentExplanation);
            session.LoadHistory(record.Messages);
            foreach (ChatMessage msg in record.Messages)
            {
                timeline.Add(new TimelineEntryDto(
                    Id: Guid.NewGuid().ToString("N"),
                    Kind: msg.Role == ChatRole.User ? "user" : "assistant",
                    Content: msg.Content));
            }

            activeTab = "chat";
        }

        PublishEvent("state_changed", GetSnapshot());
        return true;
    }

    public void DeleteHistorySession(string sessionId)
    {
        historyStore.Delete(sessionId);
        PublishEvent("state_changed", GetSnapshot());
    }

    private async Task ExecuteAgentRunAsync(
        string message,
        AppSettings runSettings,
        ConversationSession runSession,
        DriveAuditReport? auditSnapshot,
        CancellationTokenSource cts)
    {
        try
        {
            if (providerFactoryOverride is null &&
                runSettings.IsCloudProvider &&
                !LlmProviderFactory.HasResolvedApiKey(runSettings) &&
                (!Uri.TryCreate(runSettings.Endpoint, UriKind.Absolute, out Uri? epUri) || !epUri.IsLoopback))
            {
                string name = LlmProviderFactory.GetProviderDisplayName(runSettings);
                throw new InvalidOperationException(
                    $"No {name} API key is saved yet. Click the Settings cog in the top-right to paste your API key.");
            }

            ILlmProvider provider = providerFactoryOverride is not null
                ? providerFactoryOverride(runSettings)
                : LlmProviderFactory.Create(runSettings);

            var coordinator = new AgentLoopCoordinator(
                runSession,
                provider,
                toolRegistry,
                new MetadataRedactor());

            string providerSummary = BuildProviderSummary(runSettings);
            bool restoreRedactedArgs = runSettings.IsCloudProvider && runSettings.RedactCloudMetadata;

            AgentRunResult result = await coordinator.RunAsync(
                message,
                autoRunEnabled: runSettings.AutoRunAgentActions,
                restoreRedactedToolArguments: restoreRedactedArgs,
                requestApprovalAsync: (req, ct) => RequestApprovalAsync(req, ct),
                onEvent: HandleAgentUiEvent,
                activeAuditReport: auditSnapshot,
                cancellationToken: cts.Token,
                providerSummary: providerSummary);

            lock (syncRoot)
            {
                sessionFreedBytes += result.TotalFreedBytes;
                timeline.Add(new TimelineEntryDto(
                    Id: Guid.NewGuid().ToString("N"),
                    Kind: "assistant",
                    Content: result.AssistantMessage));
                stepStatus = string.Empty;
                isRunning = false;
                SaveSessionHistoryLocked();
            }

            WorkspaceSnapshotDto snapshot = GetSnapshot();
            PublishEvent("turn_completed", snapshot);
            PublishEvent("state_changed", snapshot);
        }
        catch (OperationCanceledException)
        {
            lock (syncRoot)
            {
                timeline.Add(new TimelineEntryDto(
                    Id: Guid.NewGuid().ToString("N"),
                    Kind: "error",
                    Content: "Stopped."));
                stepStatus = string.Empty;
                isRunning = false;
                pendingApproval = null;
                pendingApprovalTcs = null;
            }

            WorkspaceSnapshotDto snapshot = GetSnapshot();
            PublishEvent("turn_completed", snapshot);
            PublishEvent("state_changed", snapshot);
        }
        catch (Exception ex)
        {
            lock (syncRoot)
            {
                timeline.Add(new TimelineEntryDto(
                    Id: Guid.NewGuid().ToString("N"),
                    Kind: "error",
                    Content: ex.Message));
                stepStatus = string.Empty;
                isRunning = false;
                pendingApproval = null;
                pendingApprovalTcs = null;
            }

            WorkspaceSnapshotDto snapshot = GetSnapshot();
            PublishEvent("turn_error", new { error = ex.Message, snapshot });
            PublishEvent("state_changed", snapshot);
        }
    }

    private Task<bool> RequestApprovalAsync(AgentToolApprovalRequest request, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));

        lock (syncRoot)
        {
            pendingApproval = request;
            pendingApprovalTcs = tcs;
            stepStatus = $"Waiting for approval: {request.Title}";
            timeline.Add(new TimelineEntryDto(
                Id: Guid.NewGuid().ToString("N"),
                Kind: "approval",
                Content: request.Summary,
                ToolCallId: request.CallId,
                ToolName: request.ToolName,
                ApprovalTitle: request.Title,
                ApprovalSummary: request.Summary,
                ApprovalTarget: request.CommandOrTarget,
                RiskLabel: request.RiskLabel,
                Status: "pending",
                Resolved: false));
        }

        WorkspaceSnapshotDto snapshot = GetSnapshot();
        PublishEvent("approval_required", request);
        PublishEvent("state_changed", snapshot);
        return tcs.Task;
    }

    private void HandleAgentUiEvent(AgentUiEvent ev)
    {
        lock (syncRoot)
        {
            switch (ev.Kind)
            {
                case AgentUiEventKind.StepStatus:
                    stepStatus = ev.Message;
                    break;

                case AgentUiEventKind.AssistantText:
                    timeline.Add(new TimelineEntryDto(
                        Id: Guid.NewGuid().ToString("N"),
                        Kind: "assistant",
                        Content: ev.Message));
                    break;

                case AgentUiEventKind.ToolStarted when ev.ToolCall is not null:
                    timeline.Add(new TimelineEntryDto(
                        Id: Guid.NewGuid().ToString("N"),
                        Kind: "tool",
                        Content: ev.Message,
                        ToolCallId: ev.ToolCall.Id,
                        ToolName: ev.ToolCall.ToolName,
                        ArgumentsJson: ev.ToolCall.ArgumentsJson,
                        Status: "running"));
                    break;

                case AgentUiEventKind.ToolCompleted when ev.ToolCall is not null:
                {
                    string status = ev.ToolResult switch
                    {
                        { WasDenied: true } => "denied",
                        { Success: true } => "done",
                        _ => "failed"
                    };

                    int idx = timeline.FindLastIndex(t => t.Kind == "tool" && t.ToolCallId == ev.ToolCall.Id);
                    var updated = new TimelineEntryDto(
                        Id: idx >= 0 ? timeline[idx].Id : Guid.NewGuid().ToString("N"),
                        Kind: "tool",
                        Content: $"Tool `{ev.ToolCall.ToolName}` ({status})",
                        ToolCallId: ev.ToolCall.Id,
                        ToolName: ev.ToolCall.ToolName,
                        ArgumentsJson: ev.ToolCall.ArgumentsJson,
                        Status: status,
                        Output: ev.ToolResult?.Output ?? ev.Message,
                        DurationMs: ev.DurationMs,
                        FreedBytes: ev.ToolResult?.FreedBytes ?? 0);

                    if (idx >= 0)
                    {
                        timeline[idx] = updated;
                    }
                    else
                    {
                        timeline.Add(updated);
                    }

                    if (ev.ToolResult?.FreedBytes > 0)
                    {
                        sessionFreedBytes += ev.ToolResult.FreedBytes;
                    }
                    break;
                }
            }
        }

        PublishEvent("state_changed", GetSnapshot());
    }

    private WorkspaceSnapshotDto BuildSnapshotLocked()
    {
        DeletionGuidance dg = currentExplanation.DeletionGuidance;
        KnownPathMatch? kb = knownPathMatch;
        WindowsEnrichedFacts? facts = enrichedFacts;

        IReadOnlyList<ProposedFileAction> proposed =
            KnownPathKnowledgeBase.BuildProposedActions(selectedMetadata, dg, kb);

        string sourceLabel = !string.IsNullOrWhiteSpace(facts?.Publisher)
            ? facts.Publisher
            : (kb?.SourceLabel ?? currentExplanation.LikelyCreatedBy);

        string? badge = kb is not null
            ? "KB Match"
            : (facts?.Publisher is not null ? "Signed PE" : null);

        ulong? physicalSize = selectedMetadata.WinDirStatContext?.PhysicalSize
            ?? (selectedMetadata.LogicalSize is >= 0 ? (ulong?)selectedMetadata.LogicalSize : null);
        ulong? logicalSize = selectedMetadata.WinDirStatContext?.LogicalSize
            ?? (selectedMetadata.LogicalSize is >= 0 ? (ulong?)selectedMetadata.LogicalSize : null);

        var selectionDto = new SelectionSnapshotDto(
            FullPath: selectedMetadata.FullPath,
            Name: string.IsNullOrWhiteSpace(selectedMetadata.Name) ? selectedMetadata.FullPath : selectedMetadata.Name,
            Extension: selectedMetadata.Extension,
            IsDirectory: selectedMetadata.IsDirectory,
            PhysicalSize: physicalSize,
            LogicalSize: logicalSize,
            FileCount: selectedMetadata.WinDirStatContext?.FileCount ?? (selectedMetadata.IsDirectory ? 0UL : 1UL),
            FolderCount: selectedMetadata.WinDirStatContext?.FolderCount ?? 0UL,
            CloudState: selectedMetadata.CloudState.ToString(),
            LastModifiedLocal: selectedMetadata.LastModifiedUtc == DateTime.MinValue
                ? string.Empty
                : selectedMetadata.LastModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
            Conclusion: dg.Conclusion.ToString(),
            Target: dg.Target.ToString(),
            Summary: $"{currentExplanation.Summary} {currentExplanation.Purpose}".Trim(),
            RecommendedAction: dg.RecommendedAction,
            SourceLabel: sourceLabel,
            BadgeLabel: badge,
            Evidence: currentExplanation.Evidence.ToArray(),
            LargestChildren: selectedMetadata.WinDirStatContext?.LargestChildren.ToArray() ?? [],
            ProposedActions: proposed);

        ScanSnapshotDto? scanDto = null;
        if (liveScanReport is not null)
        {
            static ScanAuditBucketItemDto MapAuditItem(AuditClassifiedItem item, string bucketName)
            {
                bool isDir = item.Item.ItemType != WinDirStatItemType.File;
                bool isProtected = SafeFileActionExecutor.IsProtectedPath(item.Item.FullPath);
                bool canRecycle = item.Bucket == AuditBucket.SafeToClean && !isProtected;
                bool canClear = canRecycle && isDir;
                return new ScanAuditBucketItemDto(
                    FullPath: item.Item.FullPath,
                    Name: item.Item.Name,
                    ItemType: item.Item.ItemType.ToString(),
                    PhysicalSize: item.Item.PhysicalSize,
                    LogicalSize: item.Item.LogicalSize,
                    Bucket: bucketName,
                    Category: item.CategoryLabel,
                    Summary: item.Summary,
                    ActionKind: item.SafeAction.Kind.ToString(),
                    ActionLabel: item.SafeAction.Label,
                    ActionTarget: item.SafeAction.TargetOrCommand,
                    SupportsRecycleBin: canRecycle,
                    SupportsClearContents: canClear);
            }

            string cleanRootName = string.IsNullOrWhiteSpace(liveScanReport.Context.RootName)
                ? liveScanReport.Context.RootPath
                : liveScanReport.Context.RootName;
            int pipeIdx = cleanRootName.IndexOf('|');
            if (pipeIdx >= 0 && pipeIdx + 1 < cleanRootName.Length)
            {
                cleanRootName = cleanRootName[(pipeIdx + 1)..];
            }

            scanDto = new ScanSnapshotDto(
                RootPath: liveScanReport.Context.RootPath,
                RootName: cleanRootName,
                TotalPhysicalSize: liveScanReport.Context.TotalPhysicalSize,
                TotalLogicalSize: liveScanReport.Context.TotalLogicalSize,
                TotalFiles: liveScanReport.Context.TotalFiles,
                TotalFolders: liveScanReport.Context.TotalFolders,
                EstimatedRecoverableBytes: liveScanReport.EstimatedRecoverableBytes,
                SafeToClean: liveScanReport.SafeToClean.Select(i => MapAuditItem(i, "SafeToClean")).ToArray(),
                OfficialTool: liveScanReport.OfficialTool.Select(i => MapAuditItem(i, "OfficialTool")).ToArray(),
                Protected: liveScanReport.Protected.Select(i => MapAuditItem(i, "Protected")).ToArray(),
                NeedsReview: liveScanReport.NeedsReview.Select(i => MapAuditItem(i, "NeedsReview")).ToArray());
        }

        var settingsDto = new SettingsSnapshotDto(
            PresetId: ProviderPreset.InferPresetId(settings),
            ProviderType: settings.ProviderType,
            Endpoint: settings.Endpoint,
            Model: settings.Model,
            HasApiKey: LlmProviderFactory.HasResolvedApiKey(settings),
            CloudConsentGiven: settings.CloudConsentGiven,
            RedactCloudMetadata: settings.RedactCloudMetadata,
            AutoRunAgentActions: settings.AutoRunAgentActions);

        return new WorkspaceSnapshotDto(
            Settings: settingsDto,
            Presets: ProviderPreset.All,
            ProviderSummary: BuildProviderSummary(settings),
            ActiveTab: activeTab,
            IsRunning: isRunning,
            StepStatus: stepStatus,
            FreedBytes: sessionFreedBytes,
            Scan: scanDto,
            Selection: selectionDto,
            Timeline: timeline.ToArray(),
            PendingApproval: pendingApproval,
            History: ListHistory(25));
    }

    private void SaveSessionHistoryLocked()
    {
        if (session.Messages.Count == 0)
        {
            return;
        }

        string title = session.FocusedItems.Count > 1
            ? $"{session.ActiveMetadata.Name} (+{session.FocusedItems.Count - 1})"
            : session.ActiveMetadata.Name;

        if (string.IsNullOrWhiteSpace(title))
        {
            title = session.ActiveMetadata.FullPath;
        }

        var record = new ChatSessionRecord(
            Id: activeSessionId,
            Title: title,
            CreatedUtc: activeSessionCreatedUtc,
            UpdatedUtc: DateTime.UtcNow,
            FocusedPaths: session.FocusedItems.Select(i => i.FullPath).ToArray(),
            Messages: session.Messages.ToArray());

        try
        {
            historyStore.Save(record);
        }
        catch
        {
        }
    }

    private FileSystemItemMetadata BuildMetadataFromSelection(WinDirStatSelectionContext context)
    {
        try
        {
            if (File.Exists(context.FullPath) || Directory.Exists(context.FullPath))
            {
                return metadataCollector.Collect(context.FullPath) with
                {
                    WinDirStatContext = context
                };
            }
        }
        catch
        {
        }

        bool isDir = context.ItemType != WinDirStatItemType.File;
        ItemClassification classification = FileSystemItemClassifier.Classify(context.FullPath, isDir);
        DateTime modifiedUtc = context.LastChangedUtc ?? DateTime.UtcNow;

        return new FileSystemItemMetadata(
            FullPath: context.FullPath,
            Name: context.Name,
            Extension: isDir ? string.Empty : context.Extension,
            IsDirectory: isDir,
            LogicalSize: isDir ? null : (long)Math.Min(context.LogicalSize, (ulong)long.MaxValue),
            Attributes: context.Attributes is uint attrs ? (FileAttributes)attrs : (isDir ? FileAttributes.Directory : FileAttributes.Normal),
            CreatedUtc: modifiedUtc,
            LastModifiedUtc: modifiedUtc,
            CloudState: CloudFileState.Local,
            ContentKind: classification.ContentKind,
            IsLikelyUserContent: classification.IsLikelyUserContent,
            WinDirStatContext: context);
    }

    private FileSystemItemMetadata CreateDefaultMetadata(string path)
    {
        try
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                return metadataCollector.Collect(path);
            }
        }
        catch
        {
        }

        string name = Path.GetFileName(path.TrimEnd('\\'));
        if (string.IsNullOrEmpty(name))
        {
            name = path;
        }

        return new FileSystemItemMetadata(
            FullPath: path,
            Name: name,
            Extension: string.Empty,
            IsDirectory: true,
            LogicalSize: null,
            Attributes: FileAttributes.Directory,
            CreatedUtc: DateTime.UtcNow,
            LastModifiedUtc: DateTime.UtcNow,
            CloudState: CloudFileState.Local);
    }

    private static FileExplanation BuildSelectionExplanation(
        FileSystemItemMetadata metadata,
        KnownPathMatch? kbMatch,
        WindowsEnrichedFacts? facts)
    {
        if (kbMatch is not null)
        {
            return KnownPathKnowledgeBase.BuildExplanation(kbMatch, metadata, facts);
        }

        string creator = !string.IsNullOrWhiteSpace(facts?.Publisher)
            ? facts.Publisher
            : "Windows / Installed software";

        List<string> evidence = [];
        if (!string.IsNullOrWhiteSpace(facts?.ProductName))
        {
            evidence.Add($"PE Product: {facts.ProductName} {facts.FileVersion}".Trim());
        }
        if (metadata.WinDirStatContext is WinDirStatSelectionContext wds)
        {
            evidence.Add($"Physical size: {FormatBytes((long)wds.PhysicalSize)} ({wds.FileCount:N0} files, {wds.FolderCount:N0} folders)");
        }

        return new FileExplanation(
            Summary: string.IsNullOrWhiteSpace(metadata.Name) ? metadata.FullPath : metadata.Name,
            Purpose: metadata.IsDirectory ? "Selected folder in WinDirStat." : "Selected file in WinDirStat.",
            Importance: "medium",
            LikelyCreatedBy: creator,
            OpenedBy: "User or owning application",
            CurrentlyRequiredBy: "Check contents before removing",
            Evidence: evidence,
            Uncertainty: "Live selection synced from WinDirStat. Ask the AI agent to inspect or explain.",
            DeletionGuidance: ExplanationResponseHelper.BuildVerifiedGuidance(
                metadata,
                new DeletionGuidance(
                    DeletionLevel.NoDeletionRecommended,
                    DeletionConclusion.InsufficientEvidence,
                    DeletionTarget.None,
                    "Verify contents before deleting.",
                    "Ask the AI agent to inspect inside or clean safely.",
                    [],
                    [],
                    [])));
    }

    private static string BuildProviderSummary(AppSettings s)
    {
        string presetLabel = s.ProviderType switch
        {
            LlmProviderType.Ollama => "Ollama",
            LlmProviderType.Anthropic => "Anthropic",
            _ => ProviderPreset.InferPresetId(s) switch
            {
                "gemini" => "Gemini",
                "openai" => "OpenAI",
                "groq" => "Groq",
                "openrouter" => "OpenRouter",
                _ => "Custom API"
            }
        };
        return $"{presetLabel} · {s.Model}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes:N0} B" : $"{value:F1} {units[unit]}";
    }

    private void PublishEvent(string eventName, object payload)
    {
        try
        {
            EventPublished?.Invoke(eventName, payload);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;
        StopCurrentRun();
        lock (syncRoot)
        {
            runCts?.Dispose();
            runCts = null;
        }
    }
}
