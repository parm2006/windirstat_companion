using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class OpenAiCompatibleProviderTests
{
    private const string ValidPermissiveExplanationJson = """
        {
          "summary": "Shader cache folder",
          "purpose": "Stores compiled shader files",
          "importance": "low",
          "likelyCreatedBy": "NVIDIA Driver",
          "openedBy": "DirectX applications",
          "currentlyRequiredBy": "No evidence",
          "evidence": ["DXCache directory"],
          "uncertainty": "Lock state unknown",
          "deletionGuidance": {
            "level": "selectedItemMayBeDeleted",
            "conclusion": "canDeleteSelectedItem",
            "target": "selectedFolder",
            "explanation": "Model thinks it is safe to delete.",
            "recommendedAction": "Delete it now.",
            "possibleEffects": [],
            "evidence": [],
            "sources": []
          }
        }
        """;

    [Fact]
    public async Task ExplainAsync_sends_bearer_token_and_scrubbed_metadata()
    {
        string wrappedResponse = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new
                    {
                        content = "```json\n" + ValidPermissiveExplanationJson + "\n```"
                    }
                }
            }
        });

        var handler = new CaptureHandler(wrappedResponse);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };

        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        var provider = new OpenAiCompatibleProvider(
            client,
            "gpt-4.1-mini",
            "sk-test-1234",
            redactMetadata: true,
            redactor: redactor,
            providerDisplayName: "OpenAI");

        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache",
            "DXCache",
            isDirectory: true);

        FileExplanation explanation = await provider.ExplainAsync(metadata);

        Assert.Equal("Bearer", handler.LastAuthScheme);
        Assert.Equal("sk-test-1234", handler.LastAuthParameter);
        Assert.Equal("/v1/chat/completions", handler.LastUri!.AbsolutePath);

        string sentBody = handler.RequestBodies.Single();
        using JsonDocument doc = JsonDocument.Parse(sentBody);
        string sentContent = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.DoesNotContain("alexdev", sentContent, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"FullPath\":", sentContent);
        Assert.NotNull(provider.LastRedactedPayloadJson);
        using JsonDocument payloadDoc = JsonDocument.Parse(provider.LastRedactedPayloadJson!);
        Assert.Equal(@"C:\Users\<USER>\AppData\Local\NVIDIA\DXCache", payloadDoc.RootElement.GetProperty("fullPath").GetString());
        Assert.DoesNotContain("alexdev", provider.LastRedactedPayloadJson!, StringComparison.OrdinalIgnoreCase);

        // Deterministic guard still runs on original unredacted metadata (DXCache -> ContentsOnly, never SelectedFolder).
        Assert.Equal(DeletionConclusion.CanClearContents, explanation.DeletionGuidance.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, explanation.DeletionGuidance.Target);
    }

    [Fact]
    public async Task ExplainAsync_enforces_windows_guard_using_original_metadata()
    {
        string wrappedResponse = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content = ValidPermissiveExplanationJson }
                }
            }
        });

        var handler = new CaptureHandler(wrappedResponse);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/openai/")
        };

        var provider = new OpenAiCompatibleProvider(
            client,
            "gemini-2.5-flash",
            "AIzaFakeKey123456789012345",
            redactMetadata: true,
            providerDisplayName: "Gemini");

        string windowsWinSxS = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "WinSxS");

        FileExplanation explanation = await provider.ExplainAsync(
            CreateMetadata(windowsWinSxS, "WinSxS", isDirectory: true));

        Assert.Equal(DeletionLevel.NoDeletionRecommended, explanation.DeletionGuidance.Level);
        Assert.Equal(DeletionConclusion.DoNotDelete, explanation.DeletionGuidance.Conclusion);
        Assert.Equal(DeletionTarget.None, explanation.DeletionGuidance.Target);
    }

    [Fact]
    public async Task ExplainAsync_maps_401_and_429_errors_cleanly()
    {
        using var unauthorizedClient = new HttpClient(new CaptureHandler("unauthorized", HttpStatusCode.Unauthorized))
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };
        var unauthorizedProvider = new OpenAiCompatibleProvider(unauthorizedClient, "gpt-4.1-mini", "bad-key", providerDisplayName: "OpenAI");

        LlmResponseException authEx = await Assert.ThrowsAsync<LlmResponseException>(
            () => unauthorizedProvider.ExplainAsync(CreateMetadata(@"D:\temp\a.bin", "a.bin")));
        Assert.Contains("rejected the API key", authEx.Message);

        using var rateLimitClient = new HttpClient(new CaptureHandler("rate limit", HttpStatusCode.TooManyRequests))
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };
        var rateLimitProvider = new OpenAiCompatibleProvider(rateLimitClient, "gpt-4.1-mini", "key", providerDisplayName: "OpenAI");

        LlmResponseException rateEx = await Assert.ThrowsAsync<LlmResponseException>(
            () => rateLimitProvider.ExplainAsync(CreateMetadata(@"D:\temp\a.bin", "a.bin")));
        Assert.Contains("rate limit", rateEx.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ChatAsync_scrubs_prior_turns_and_question_before_sending()
    {
        string chatResponse = JsonSerializer.Serialize(new
        {
            choices = new[]
            {
                new
                {
                    message = new { content = "You can clear the shader cache contents." }
                }
            }
        });

        var handler = new CaptureHandler(chatResponse);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };

        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        var provider = new OpenAiCompatibleProvider(client, "gpt-4.1-mini", "sk-test", true, redactor, "OpenAI");

        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache",
            "DXCache",
            isDirectory: true);

        var explanation = new FileExplanation(
            "Shader cache",
            "Stores shaders",
            "low",
            "NVIDIA",
            "Games",
            "No evidence",
            [],
            "Unknown",
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                "Verify first.",
                "Inspect before deleting.",
                [],
                [],
                []));

        var session = new ConversationSession(metadata, explanation);
        string reply = await provider.ChatAsync(session.CreateRequest("Can alexdev clear DXCache?"));

        Assert.Equal("You can clear the shader cache contents.", reply);
        string body = handler.RequestBodies.Single();
        using JsonDocument doc = JsonDocument.Parse(body);
        string lastUserMessage = doc.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString()!;
        Assert.DoesNotContain("alexdev", body, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Can <USER> clear DXCache?", lastUserMessage);
    }

    [Fact]
    public async Task TestConnectionAsync_validates_key_and_discovers_normalized_models()
    {
        var handler = new CaptureHandler(
            """{"data":[{"id":"models/gemini-flash-latest"},{"id":"gpt-4.1-mini"}]}""");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };

        var settings = new AppSettings
        {
            ProviderType = LlmProviderType.OpenAiCompatible,
            Endpoint = "https://api.openai.com/v1/",
            Model = "gpt-4.1-mini"
        };

        ConnectionTestResult result = await LlmProviderFactory.TestConnectionAsync(
            settings,
            "sk-valid",
            client);

        Assert.True(result.Success);
        Assert.StartsWith("OK", result.Message);
        Assert.Equal("/v1/models", handler.LastUri!.AbsolutePath);
        Assert.NotNull(result.AvailableModels);
        Assert.Contains("gemini-flash-latest", result.AvailableModels!);
        Assert.Contains("gpt-4.1-mini", result.AvailableModels!);

        ConnectionTestResult missingKey = await LlmProviderFactory.TestConnectionAsync(
            settings,
            string.Empty);

        Assert.False(missingKey.Success);
        Assert.Contains("API key is required", missingKey.Message);
    }

    [Fact]
    public async Task ExplainAsync_404_includes_server_error_details()
    {
        using var client = new HttpClient(new CaptureHandler(
            """{"error":{"message":"Model models/missing-model not found"}}""",
            HttpStatusCode.NotFound))
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };
        var provider = new OpenAiCompatibleProvider(client, "missing-model", "sk-test", providerDisplayName: "Gemini");

        LlmResponseException ex = await Assert.ThrowsAsync<LlmResponseException>(
            () => provider.ExplainAsync(CreateMetadata(@"D:\temp\a.bin", "a.bin")));

        Assert.Contains("404", ex.Message);
        Assert.Contains("missing-model", ex.Message);
    }

    [Fact]
    public async Task RunAgentStepAsync_preserves_and_echoes_gemini_extra_content_thought_signature()
    {
        const string step1Response = """
            {
              "choices": [{
                "message": {
                  "content": null,
                  "tool_calls": [{
                    "id": "call_sig_1",
                    "type": "function",
                    "function": { "name": "get_system_storage", "arguments": "{}" },
                    "extra_content": { "google": { "thought_signature": "sig-abc-123" } }
                  }]
                }
              }]
            }
            """;

        var handler = new CaptureHandler(step1Response);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://generativelanguage.googleapis.com/v1beta/openai/")
        };
        var provider = new OpenAiCompatibleProvider(client, "gemini-3-flash-preview", "sk-test", providerDisplayName: "Gemini");

        AgentModelResponse step1 = await provider.RunAgentStepAsync(
            "system",
            [new AgentTurnMessage(AgentTurnRole.User, "Check storage")],
            [new AgentToolDefinition("get_system_storage", "Get storage", """{"type":"object","properties":{}}""", false, "Read-only")]);

        Assert.Single(step1.ToolCalls);
        Assert.NotNull(step1.ToolCalls[0].ExtraContentJson);
        Assert.Contains("sig-abc-123", step1.ToolCalls[0].ExtraContentJson);

        // Echo step 1 assistant message + tool result into step 2 and verify extra_content is preserved
        await provider.RunAgentStepAsync(
            "system",
            [
                new AgentTurnMessage(AgentTurnRole.User, "Check storage"),
                new AgentTurnMessage(AgentTurnRole.Assistant, null, step1.ToolCalls),
                new AgentTurnMessage(AgentTurnRole.Tool, "C:\\ 35 GiB free", ToolCallId: "call_sig_1", ToolName: "get_system_storage")
            ],
            [new AgentToolDefinition("get_system_storage", "Get storage", """{"type":"object","properties":{}}""", false, "Read-only")]);

        Assert.Equal(2, handler.RequestBodies.Count);
        Assert.Contains("extra_content", handler.RequestBodies[1]);
        Assert.Contains("thought_signature", handler.RequestBodies[1]);
        Assert.Contains("sig-abc-123", handler.RequestBodies[1]);
    }

    private static FileSystemItemMetadata CreateMetadata(
        string fullPath,
        string name,
        bool isDirectory = false) =>
        new(
            fullPath,
            name,
            isDirectory ? string.Empty : Path.GetExtension(name),
            isDirectory,
            isDirectory ? null : 1024,
            isDirectory ? FileAttributes.Directory : FileAttributes.Archive,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local);

    private sealed class CaptureHandler(
        string responseBody,
        HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];
        public Uri? LastUri { get; private set; }
        public string? LastAuthScheme { get; private set; }
        public string? LastAuthParameter { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastAuthScheme = request.Headers.Authorization?.Scheme;
            LastAuthParameter = request.Headers.Authorization?.Parameter;
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }
}
