using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class AgentHttpServerTests : IDisposable
{
    private readonly string tempDir;

    public AgentHttpServerTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"WDA_HttpTests_{Guid.NewGuid():N}");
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
    public void AppSettingsStore_persists_auto_run_agent_actions_flag()
    {
        string settingsPath = Path.Combine(tempDir, "settings.json");
        var store = new AppSettingsStore(settingsPath);

        store.Save(new AppSettings { AutoRunAgentActions = true });
        Assert.True(store.Load().AutoRunAgentActions);

        store.Save(new AppSettings { AutoRunAgentActions = false });
        Assert.False(store.Load().AutoRunAgentActions);
    }

    [Fact]
    public async Task Server_enforces_token_auth_on_html_and_api_endpoints()
    {
        const string token = "test-secret-token-1234";
        using var workspace = CreateWorkspace();
        await using var server = new AgentHttpServer(workspace, token);
        server.Start();

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        HttpResponseMessage noTokenHtml = await client.GetAsync("/");
        Assert.Equal(HttpStatusCode.Unauthorized, noTokenHtml.StatusCode);

        HttpResponseMessage wrongTokenState = await client.GetAsync("/api/state");
        Assert.Equal(HttpStatusCode.Unauthorized, wrongTokenState.StatusCode);

        HttpResponseMessage validHtml = await client.GetAsync($"/?token={token}");
        Assert.Equal(HttpStatusCode.OK, validHtml.StatusCode);
        string html = await validHtml.Content.ReadAsStringAsync();
        Assert.Contains("WinDirStat", html);

        using var apiReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        apiReq.Headers.Add("X-Wds-Token", token);
        HttpResponseMessage validState = await client.SendAsync(apiReq);
        Assert.Equal(HttpStatusCode.OK, validState.StatusCode);
        string stateJson = await validState.Content.ReadAsStringAsync();
        Assert.Contains("providerSummary", stateJson);
    }

    [Fact]
    public async Task Server_updates_scan_and_selection_context_and_exposes_verdict_in_state()
    {
        const string token = "ctx-token-5678";
        string sampleFolder = Path.Combine(tempDir, "CrashDumps");
        Directory.CreateDirectory(sampleFolder);

        using var workspace = CreateWorkspace();
        await using var server = new AgentHttpServer(workspace, token);
        server.Start();

        using var client = CreateAuthedClient(server.Port, token);

        var scanPayload = new
        {
            schemaVersion = 1,
            rootPath = @"C:\",
            rootName = "Windows (C:)",
            totalPhysicalSize = 100_000_000UL,
            totalLogicalSize = 110_000_000UL,
            totalFiles = 500UL,
            totalFolders = 50UL,
            topItems = new[]
            {
                new
                {
                    fullPath = sampleFolder,
                    name = "CrashDumps",
                    itemType = "directory",
                    physicalSize = 25_000_000UL,
                    logicalSize = 25_000_000UL,
                    fileCount = 3UL,
                    folderCount = 0UL,
                    absoluteFraction = 0.25
                }
            }
        };

        HttpResponseMessage scanRes = await client.PostAsJsonAsync("/api/context/scan", scanPayload);
        Assert.Equal(HttpStatusCode.OK, scanRes.StatusCode);

        var selectionPayload = new
        {
            schemaVersion = 1,
            fullPath = sampleFolder,
            name = "CrashDumps",
            extension = "",
            itemType = "directory",
            physicalSize = 25_000_000UL,
            logicalSize = 25_000_000UL,
            fileCount = 3UL,
            folderCount = 0UL,
            itemCount = 3UL,
            parentFraction = 0.25,
            absoluteFraction = 0.25,
            lastChangedUtc = DateTime.UtcNow,
            attributes = (uint?)null,
            scanComplete = true,
            immediateChildCount = 0,
            largestChildren = Array.Empty<object>()
        };

        HttpResponseMessage selRes = await client.PostAsJsonAsync("/api/context/selection", selectionPayload);
        Assert.Equal(HttpStatusCode.OK, selRes.StatusCode);

        using JsonDocument stateDoc = JsonDocument.Parse(await client.GetStringAsync("/api/state"));
        JsonElement root = stateDoc.RootElement;
        Assert.Equal(@"C:\", root.GetProperty("scan").GetProperty("rootPath").GetString());
        Assert.Equal(sampleFolder, root.GetProperty("selection").GetProperty("fullPath").GetString());
    }

    [Fact]
    public async Task Server_handles_approval_gated_agent_tool_flow_end_to_end()
    {
        const string token = "agent-approval-token";
        string createdFolder = Path.Combine(tempDir, "CreatedByAgent");

        var fakeProvider = new FakeHttpTestProvider(
        [
            new AgentModelResponse(null,
                [new AgentToolCall("call_mk", "create_directory", JsonSerializer.Serialize(new { path = createdFolder }))]),
            new AgentModelResponse("Folder created successfully.", [])
        ]);

        using var workspace = CreateWorkspace(_ => fakeProvider);
        await using var server = new AgentHttpServer(workspace, token);
        server.Start();

        using var client = CreateAuthedClient(server.Port, token);

        HttpResponseMessage sendRes = await client.PostAsJsonAsync("/api/chat/send", new { message = "Create test folder" });
        Assert.Equal(HttpStatusCode.Accepted, sendRes.StatusCode);

        // Wait until pendingApproval appears in /api/state
        string? callId = null;
        for (int i = 0; i < 60; i++)
        {
            using JsonDocument doc = JsonDocument.Parse(await client.GetStringAsync("/api/state"));
            if (doc.RootElement.TryGetProperty("pendingApproval", out JsonElement pa) &&
                pa.ValueKind == JsonValueKind.Object)
            {
                callId = pa.GetProperty("callId").GetString();
                break;
            }
            await Task.Delay(50);
        }

        Assert.Equal("call_mk", callId);
        Assert.False(Directory.Exists(createdFolder));

        HttpResponseMessage approveRes = await client.PostAsJsonAsync("/api/chat/approve", new { callId, approved = true });
        Assert.Equal(HttpStatusCode.OK, approveRes.StatusCode);

        // Wait for run completion
        bool finished = false;
        for (int i = 0; i < 60; i++)
        {
            using JsonDocument doc = JsonDocument.Parse(await client.GetStringAsync("/api/state"));
            if (!doc.RootElement.GetProperty("isRunning").GetBoolean())
            {
                string allJson = doc.RootElement.ToString();
                if (allJson.Contains("Folder created successfully."))
                {
                    finished = true;
                    break;
                }
            }
            await Task.Delay(50);
        }

        Assert.True(finished);
        Assert.True(Directory.Exists(createdFolder));
    }

    [Fact]
    public async Task Server_saves_encrypted_api_key_without_exposing_plaintext_in_state()
    {
        const string token = "settings-secret-token";
        const string secretKey = "sk-very-secret-key-99999";

        string settingsPath = Path.Combine(tempDir, "settings_key.json");
        var store = new AppSettingsStore(settingsPath);
        using var workspace = CreateWorkspace(settingsStore: store);
        await using var server = new AgentHttpServer(workspace, token);
        server.Start();

        using var client = CreateAuthedClient(server.Port, token);

        HttpResponseMessage saveRes = await client.PostAsJsonAsync("/api/settings", new
        {
            presetId = "openai",
            providerType = "openAiCompatible",
            endpoint = "https://api.openai.com/v1/",
            model = "gpt-4.1-mini",
            apiKey = secretKey,
            cloudConsentGiven = true,
            redactCloudMetadata = true,
            autoRunAgentActions = true
        });
        Assert.Equal(HttpStatusCode.OK, saveRes.StatusCode);

        string stateJson = await client.GetStringAsync("/api/state");
        Assert.DoesNotContain(secretKey, stateJson, StringComparison.Ordinal);

        using JsonDocument doc = JsonDocument.Parse(stateJson);
        JsonElement s = doc.RootElement.GetProperty("settings");
        Assert.True(s.GetProperty("hasApiKey").GetBoolean());
        Assert.True(s.GetProperty("cloudConsentGiven").GetBoolean());
        Assert.True(s.GetProperty("autoRunAgentActions").GetBoolean());

        AppSettings saved = store.Load();
        Assert.Equal(secretKey, DpapiSecretProtector.Unprotect(saved.EncryptedApiKey));
    }

    [Fact]
    public async Task Server_allows_cloud_provider_without_consent_flag_and_preserves_key_across_updates()
    {
        const string token = "preserve-key-token";
        const string secretKey = "sk-gemini-test-preserved-123";

        string settingsPath = Path.Combine(tempDir, "settings_preserve.json");
        var store = new AppSettingsStore(settingsPath);
        store.Save(new AppSettings
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            Endpoint = "https://generativelanguage.googleapis.com/v1beta/openai/",
            Model = "gemini-flash-latest",
            EncryptedApiKey = DpapiSecretProtector.Protect(secretKey),
            CloudConsentGiven = false,
            AutoRunAgentActions = false
        });

        var fakeProvider = new FakeHttpTestProvider([new AgentModelResponse("Cloud reply OK.", [])]);
        using var workspace = CreateWorkspace(_ => fakeProvider, store);
        await using var server = new AgentHttpServer(workspace, token);
        server.Start();

        using var client = CreateAuthedClient(server.Port, token);

        // Toggling AutoRun or changing model must preserve the saved DPAPI key
        HttpResponseMessage updateRes = await client.PostAsJsonAsync("/api/settings", new
        {
            model = "gemini-2.5-flash",
            autoRunAgentActions = true
        });
        Assert.Equal(HttpStatusCode.OK, updateRes.StatusCode);

        AppSettings reloaded = store.Load();
        Assert.Equal("gemini-2.5-flash", reloaded.Model);
        Assert.True(reloaded.AutoRunAgentActions);
        Assert.Equal(secretKey, DpapiSecretProtector.Unprotect(reloaded.EncryptedApiKey));

        // Cloud chat must NOT block when CloudConsentGiven is false
        HttpResponseMessage sendRes = await client.PostAsJsonAsync("/api/chat/send", new { message = "Hello Gemini" });
        Assert.Equal(HttpStatusCode.Accepted, sendRes.StatusCode);

        bool completed = false;
        for (int i = 0; i < 60; i++)
        {
            string json = await client.GetStringAsync("/api/state");
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.GetProperty("isRunning").GetBoolean() &&
                json.Contains("Cloud reply OK."))
            {
                completed = true;
                break;
            }
            await Task.Delay(50);
        }
        Assert.True(completed);
    }

    [Fact]
    public async Task Server_reports_friendly_error_when_cloud_api_key_is_missing()
    {
        const string token = "missing-key-token";
        string settingsPath = Path.Combine(tempDir, "settings_missing_key.json");
        var store = new AppSettingsStore(settingsPath);
        store.Save(new AppSettings
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            Endpoint = "https://api.openai.com/v1/",
            Model = "gpt-4.1-mini",
            EncryptedApiKey = null
        });

        string? prevOpenAi = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", null);
            using var workspace = CreateWorkspace(settingsStore: store);
            await using var server = new AgentHttpServer(workspace, token);
            server.Start();

            using var client = CreateAuthedClient(server.Port, token);
            HttpResponseMessage sendRes = await client.PostAsJsonAsync("/api/chat/send", new { message = "Hi" });
            Assert.Equal(HttpStatusCode.Accepted, sendRes.StatusCode);

            string? errorMsg = null;
            for (int i = 0; i < 60; i++)
            {
                string json = await client.GetStringAsync("/api/state");
                using JsonDocument doc = JsonDocument.Parse(json);
                if (!doc.RootElement.GetProperty("isRunning").GetBoolean())
                {
                    foreach (JsonElement item in doc.RootElement.GetProperty("timeline").EnumerateArray())
                    {
                        if (item.GetProperty("kind").GetString() == "error")
                        {
                            errorMsg = item.GetProperty("content").GetString();
                        }
                    }
                    if (!string.IsNullOrEmpty(errorMsg)) break;
                }
                await Task.Delay(50);
            }

            Assert.NotNull(errorMsg);
            Assert.Contains("No OpenAI API key is saved yet", errorMsg);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OPENAI_API_KEY", prevOpenAi);
        }
    }

    private AgentWorkspaceState CreateWorkspace(
        Func<AppSettings, ILlmProvider>? providerFactory = null,
        AppSettingsStore? settingsStore = null)
    {
        settingsStore ??= new AppSettingsStore(Path.Combine(tempDir, $"settings_{Guid.NewGuid():N}.json"));
        var historyStore = new ChatHistoryStore(Path.Combine(tempDir, $"history_{Guid.NewGuid():N}"));
        return new AgentWorkspaceState(settingsStore, historyStore, new AgentToolRegistry(), providerFactory);
    }

    private static HttpClient CreateAuthedClient(int port, string token)
    {
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        client.DefaultRequestHeaders.Add("X-Wds-Token", token);
        return client;
    }

    private sealed class FakeHttpTestProvider(IEnumerable<AgentModelResponse> responses) : ILlmProvider
    {
        private readonly Queue<AgentModelResponse> queue = new(responses);

        public Task<FileExplanation> ExplainAsync(FileSystemItemMetadata metadata, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> ChatAsync(ConversationRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult("ok");

        public Task<AgentModelResponse> RunAgentStepAsync(
            string systemPrompt,
            IReadOnlyList<AgentTurnMessage> messages,
            IReadOnlyList<AgentToolDefinition> tools,
            FileSystemItemMetadata? activeMetadata = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(queue.Count > 0 ? queue.Dequeue() : new AgentModelResponse("Done.", []));

        public Task ReleaseModelAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
