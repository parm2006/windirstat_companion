using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class AgentLoopCoordinatorTests : IDisposable
{
    private readonly string tempDir;

    public AgentLoopCoordinatorTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"WDA_LoopTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task RunAsync_executes_readonly_tool_loop_without_approval_and_returns_final_answer()
    {
        File.WriteAllText(Path.Combine(tempDir, "sample.txt"), "hello");
        var provider = new ScriptedAgentProvider(
        [
            new AgentModelResponse(null, [new AgentToolCall("call_1", "list_directory", JsonSerializer.Serialize(new { path = tempDir }))]),
            new AgentModelResponse("Found `sample.txt` inside the folder.", [])
        ]);

        var coordinator = CreateCoordinator(provider);
        bool approvalPrompted = false;

        AgentRunResult result = await coordinator.RunAsync(
            "What is in this folder?",
            autoRunEnabled: false,
            restoreRedactedToolArguments: false,
            requestApprovalAsync: (_, _) =>
            {
                approvalPrompted = true;
                return Task.FromResult(false);
            });

        Assert.False(approvalPrompted);
        Assert.Equal(1, result.ToolCallsExecuted);
        Assert.Contains("sample.txt", result.AssistantMessage);
        Assert.Equal(2, provider.RecordedCalls.Count);
        Assert.Contains("sample.txt", provider.RecordedCalls[1].Last(m => m.Role == AgentTurnRole.Tool).Content);
    }

    [Fact]
    public async Task RunAsync_gates_mutating_tool_behind_approval_and_handles_denial()
    {
        string targetDir = Path.Combine(tempDir, "sub");
        var provider = new ScriptedAgentProvider(
        [
            new AgentModelResponse(null, [new AgentToolCall("call_1", "create_directory", JsonSerializer.Serialize(new { path = targetDir }))]),
            new AgentModelResponse("Okay, I will not create the folder.", [])
        ]);

        var coordinator = CreateCoordinator(provider);
        string? requestedTitle = null;

        AgentRunResult result = await coordinator.RunAsync(
            "Create sub folder",
            autoRunEnabled: false,
            restoreRedactedToolArguments: false,
            requestApprovalAsync: (req, _) =>
            {
                requestedTitle = req.Title;
                return Task.FromResult(false);
            });

        Assert.Equal("Create folder?", requestedTitle);
        Assert.False(Directory.Exists(targetDir));
        Assert.Equal(0, result.ToolCallsExecuted);
        Assert.Contains("denied", provider.RecordedCalls[1].Last(m => m.Role == AgentTurnRole.Tool).Content, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_auto_run_executes_safe_mutating_tool_but_still_blocks_catastrophic_commands()
    {
        string targetDir = Path.Combine(tempDir, "auto_created");
        var provider = new ScriptedAgentProvider(
        [
            new AgentModelResponse(null, [new AgentToolCall("call_1", "create_directory", JsonSerializer.Serialize(new { path = targetDir }))]),
            new AgentModelResponse(null, [new AgentToolCall("call_2", "run_powershell", """{"command":"Format-Volume -DriveLetter C"}""")]),
            new AgentModelResponse("Created folder; format command was blocked.", [])
        ]);

        var coordinator = CreateCoordinator(provider);
        bool approvalPrompted = false;

        AgentRunResult result = await coordinator.RunAsync(
            "Create folder and test",
            autoRunEnabled: true,
            restoreRedactedToolArguments: false,
            requestApprovalAsync: (_, _) =>
            {
                approvalPrompted = true;
                return Task.FromResult(true);
            });

        Assert.False(approvalPrompted);
        Assert.True(Directory.Exists(targetDir));
        Assert.Equal(1, result.ToolCallsExecuted);
        string blockedToolOutput = provider.RecordedCalls[2].Last(m => m.Role == AgentTurnRole.Tool).Content!;
        Assert.Contains("blocked", blockedToolOutput, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_unredacts_username_in_tool_arguments_when_cloud_redaction_active()
    {
        var redactor = new MetadataRedactor(currentUserName: "alexdev", machineName: "DEVBOX");
        var provider = new ScriptedAgentProvider(
        [
            new AgentModelResponse(null, [new AgentToolCall("call_1", "list_directory", """{"path":"C:\\Users\\<USER>\\NonExistentTestFolder"}""")]),
            new AgentModelResponse("Checked path.", [])
        ]);

        var coordinator = CreateCoordinator(provider, redactor);
        var events = new List<AgentUiEvent>();

        await coordinator.RunAsync(
            "Check user folder",
            autoRunEnabled: false,
            restoreRedactedToolArguments: true,
            requestApprovalAsync: (_, _) => Task.FromResult(false),
            onEvent: e => events.Add(e));

        AgentUiEvent started = events.First(e => e.Kind == AgentUiEventKind.ToolStarted);
        Assert.Contains("alexdev", started.ToolCall!.ArgumentsJson);
        Assert.DoesNotContain("<USER>", started.ToolCall.ArgumentsJson);
    }

    [Fact]
    public async Task RunAsync_includes_live_scan_context_provider_summary_and_cleanup_mission_in_system_prompt()
    {
        var provider = new ScriptedAgentProvider(
        [
            new AgentModelResponse("Ready to help clean up C:.", [])
        ]);
        var coordinator = CreateCoordinator(provider);

        var auditContext = new WinDirStatAuditContext
        {
            SchemaVersion = 1,
            RootPath = @"C:\",
            RootName = "C:",
            TotalPhysicalSize = 200_000_000_000,
            TotalFiles = 1_000_000,
            TotalFolders = 100_000,
            TopItems =
            [
                new WinDirStatAuditItem
                {
                    FullPath = @"C:\Users\alexdev\AppData\Local\Temp",
                    Name = "Temp",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 12_000_000_000
                }
            ]
        };
        DriveAuditReport liveReport = DriveAuditAnalyzer.Analyze(auditContext);

        await coordinator.RunAsync(
            "What is eating my C drive?",
            autoRunEnabled: false,
            restoreRedactedToolArguments: false,
            requestApprovalAsync: (_, _) => Task.FromResult(false),
            activeAuditReport: liveReport,
            providerSummary: "Cloud API (Gemini · gemini-flash-latest)");

        string systemPrompt = Assert.Single(provider.RecordedSystemPrompts);
        Assert.Contains("Cloud API (Gemini · gemini-flash-latest)", systemPrompt);
        Assert.Contains("PC cleanup", systemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("file-explainer", systemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Users\alexdev\AppData\Local\Temp", systemPrompt);
        Assert.Contains("200,000,000,000", systemPrompt);
    }

    private AgentLoopCoordinator CreateCoordinator(ILlmProvider provider, MetadataRedactor? redactor = null)
    {
        var metadata = new FileSystemItemMetadata(
            tempDir,
            Path.GetFileName(tempDir),
            string.Empty,
            true,
            null,
            FileAttributes.Directory,
            DateTime.UtcNow,
            DateTime.UtcNow,
            CloudFileState.Local);

        var explanation = new FileExplanation(
            "Temp folder",
            "Test folder",
            "low",
            "Tests",
            "Tests",
            "None",
            [],
            "None",
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                "Test",
                "Test",
                [],
                [],
                []));

        var session = new ConversationSession(metadata, explanation);
        return new AgentLoopCoordinator(session, provider, new AgentToolRegistry(), redactor ?? new MetadataRedactor());
    }

    private sealed class ScriptedAgentProvider(IReadOnlyList<AgentModelResponse> responses) : ILlmProvider
    {
        private int index;
        public List<IReadOnlyList<AgentTurnMessage>> RecordedCalls { get; } = [];
        public List<string> RecordedSystemPrompts { get; } = [];

        public Task<FileExplanation> ExplainAsync(FileSystemItemMetadata metadata, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> ChatAsync(ConversationRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<AgentModelResponse> RunAgentStepAsync(
            string systemPrompt,
            IReadOnlyList<AgentTurnMessage> messages,
            IReadOnlyList<AgentToolDefinition> tools,
            FileSystemItemMetadata? activeMetadata = null,
            CancellationToken cancellationToken = default)
        {
            RecordedSystemPrompts.Add(systemPrompt);
            RecordedCalls.Add(messages.ToArray());
            AgentModelResponse next = responses[Math.Min(index, responses.Count - 1)];
            index++;
            return Task.FromResult(next);
        }

        public Task ReleaseModelAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
