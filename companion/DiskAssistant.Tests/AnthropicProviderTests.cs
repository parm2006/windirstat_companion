using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class AnthropicProviderTests
{
    private const string ValidExplanationJson = """
        {
          "summary": "Node.js dependency folder",
          "purpose": "Installed packages for project",
          "importance": "medium",
          "likelyCreatedBy": "npm",
          "openedBy": "Node.js",
          "currentlyRequiredBy": "Project builds",
          "evidence": ["node_modules directory"],
          "uncertainty": "Active usage unknown",
          "deletionGuidance": {
            "level": "selectedItemMayBeDeleted",
            "conclusion": "canDeleteSelectedItem",
            "target": "selectedFolder",
            "explanation": "Safe to delete.",
            "recommendedAction": "Delete it.",
            "possibleEffects": [],
            "evidence": [],
            "sources": []
          }
        }
        """;

    [Fact]
    public async Task ExplainAsync_sends_anthropic_headers_scrubs_paths_and_enforces_guard()
    {
        string responseJson = JsonSerializer.Serialize(new
        {
            content = new[]
            {
                new { type = "text", text = ValidExplanationJson }
            }
        });

        var handler = new CaptureHandler(responseJson);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.anthropic.com/v1/")
        };

        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        var provider = new AnthropicProvider(
            client,
            "claude-sonnet-4-5",
            "sk-ant-test-key",
            redactMetadata: true,
            redactor: redactor);

        FileExplanation explanation = await provider.ExplainAsync(
            CreateMetadata(@"C:\Users\alexdev\Projects\web-app\custom_artifacts", "custom_artifacts", isDirectory: true));

        Assert.Equal("/v1/messages", handler.LastUri!.AbsolutePath);
        Assert.Equal("sk-ant-test-key", handler.LastApiKeyHeader);
        Assert.Equal(AnthropicProvider.AnthropicVersion, handler.LastAnthropicVersion);

        string sentBody = handler.RequestBodies.Single();
        using JsonDocument doc = JsonDocument.Parse(sentBody);
        string sentContent = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString()!;
        Assert.DoesNotContain("alexdev", sentContent, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(provider.LastRedactedPayloadJson);
        using JsonDocument payloadDoc = JsonDocument.Parse(provider.LastRedactedPayloadJson!);
        Assert.Equal(@"C:\Users\<USER>\Projects\web-app\custom_artifacts", payloadDoc.RootElement.GetProperty("fullPath").GetString());

        // Deterministic guard caps unknown directory recommendation.
        Assert.Equal(DeletionConclusion.InsufficientEvidence, explanation.DeletionGuidance.Conclusion);
        Assert.Equal(DeletionTarget.None, explanation.DeletionGuidance.Target);
    }

    [Fact]
    public async Task ExplainAsync_handles_timeout_and_http_errors()
    {
        using var timeoutClient = new HttpClient(new TimeoutHandler())
        {
            BaseAddress = new Uri("https://api.anthropic.com/v1/")
        };
        var timeoutProvider = new AnthropicProvider(timeoutClient, "claude-sonnet-4-5", "sk-ant-test");

        await Assert.ThrowsAsync<LlmTimeoutException>(
            () => timeoutProvider.ExplainAsync(CreateMetadata(@"D:\temp\file.bin", "file.bin")));

        using var notFoundClient = new HttpClient(new CaptureHandler("not found", HttpStatusCode.NotFound))
        {
            BaseAddress = new Uri("https://api.anthropic.com/v1/")
        };
        var notFoundProvider = new AnthropicProvider(notFoundClient, "bad-model", "sk-ant-test");

        LlmResponseException notFoundEx = await Assert.ThrowsAsync<LlmResponseException>(
            () => notFoundProvider.ExplainAsync(CreateMetadata(@"D:\temp\file.bin", "file.bin")));
        Assert.Contains("404", notFoundEx.Message);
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
        public string? LastApiKeyHeader { get; private set; }
        public string? LastAnthropicVersion { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastApiKeyHeader = request.Headers.TryGetValues("x-api-key", out var apiKeys)
                ? apiKeys.FirstOrDefault()
                : null;
            LastAnthropicVersion = request.Headers.TryGetValues("anthropic-version", out var versions)
                ? versions.FirstOrDefault()
                : null;

            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class TimeoutHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new TaskCanceledException("simulated timeout");
    }
}
