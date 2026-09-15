using System.Net;
using System.Text;
using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class OllamaChatTests
{
    [Fact]
    public async Task ChatAsync_sends_verified_context_prior_turns_and_pending_question()
    {
        var handler = new CaptureHandler(
            """{"message":{"role":"assistant","content":"A concise answer."}}""");
        using var client = CreateClient(handler);
        var provider = new OllamaProvider(client, "qwen3:0.6b");
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());
        ConversationRequest first = session.CreateRequest("What created it?");
        session.CompleteExchange(first, "Probably an image editor.");
        ConversationRequest request = session.CreateRequest("Can I delete it?");

        string answer = await provider.ChatAsync(request);

        Assert.Equal("A concise answer.", answer);
        using JsonDocument document = JsonDocument.Parse(handler.RequestBodies.Single());
        JsonElement root = document.RootElement;
        Assert.False(root.GetProperty("stream").GetBoolean());
        Assert.False(root.GetProperty("think").GetBoolean());
        Assert.Equal(0.2, root.GetProperty("options").GetProperty("temperature").GetDouble());
        Assert.Equal(400, root.GetProperty("options").GetProperty("num_predict").GetInt32());

        JsonElement.ArrayEnumerator messages = root.GetProperty("messages").EnumerateArray();
        JsonElement[] messageArray = messages.ToArray();
        Assert.Equal(4, messageArray.Length);
        Assert.Equal("system", messageArray[0].GetProperty("role").GetString());
        string systemPrompt = messageArray[0].GetProperty("content").GetString()!;
        Assert.Contains("\"fullPath\":\"D:", systemPrompt);
        Assert.Contains("image.png", systemPrompt);
        Assert.Contains("insufficientEvidence", systemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("none", systemPrompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2 to 5 short paragraphs", systemPrompt);
        Assert.Equal("What created it?", messageArray[1].GetProperty("content").GetString());
        Assert.Equal("Probably an image editor.", messageArray[2].GetProperty("content").GetString());
        Assert.Equal("Can I delete it?", messageArray[3].GetProperty("content").GetString());
        Assert.False(root.TryGetProperty("format", out _));
    }

    [Fact]
    public async Task ChatAsync_empty_response_throws_response_exception()
    {
        var handler = new CaptureHandler(
            """{"message":{"role":"assistant","content":"   "}}""");
        using var client = CreateClient(handler);
        var provider = new OllamaProvider(client, "qwen3:0.6b");
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());

        await Assert.ThrowsAsync<LlmResponseException>(
            () => provider.ChatAsync(session.CreateRequest("Explain this")));
    }

    [Fact]
    public async Task ChatAsync_malformed_response_throws_response_exception()
    {
        var handler = new CaptureHandler("not json");
        using var client = CreateClient(handler);
        var provider = new OllamaProvider(client, "qwen3:0.6b");
        var session = new ConversationSession(CreateMetadata(), CreateExplanation());

        await Assert.ThrowsAsync<LlmResponseException>(
            () => provider.ChatAsync(session.CreateRequest("Explain this")));
    }

    [Fact]
    public async Task ReleaseModelAsync_posts_keep_alive_zero_to_generate_endpoint()
    {
        var handler = new CaptureHandler("{}", HttpStatusCode.OK);
        using var client = CreateClient(handler);
        var provider = new OllamaProvider(client, "qwen3:0.6b");

        await provider.ReleaseModelAsync();

        Assert.Equal("/api/generate", handler.RequestUris.Single().AbsolutePath);
        using JsonDocument document = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.Equal("qwen3:0.6b", document.RootElement.GetProperty("model").GetString());
        Assert.Equal(0, document.RootElement.GetProperty("keep_alive").GetInt32());
        Assert.False(document.RootElement.GetProperty("stream").GetBoolean());
    }

    [Fact]
    public async Task ReleaseModelAsync_connection_failure_is_best_effort()
    {
        using var client = new HttpClient(new ThrowingHandler())
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var provider = new OllamaProvider(client, "qwen3:0.6b");

        Exception? exception = await Record.ExceptionAsync(
            () => provider.ReleaseModelAsync());

        Assert.Null(exception);
    }

    private static HttpClient CreateClient(HttpMessageHandler handler) => new(handler)
    {
        BaseAddress = new Uri("http://localhost:11434/")
    };

    private static FileSystemItemMetadata CreateMetadata() => new(
        @"D:\Downloads\image.png",
        "image.png",
        ".png",
        false,
        100,
        FileAttributes.Archive,
        DateTime.UnixEpoch,
        DateTime.UnixEpoch,
        CloudFileState.Local,
        FileContentKind.Image,
        true);

    private static FileExplanation CreateExplanation() => new(
        "An image file",
        "Stores an image",
        "low",
        "Unknown",
        "Image viewers",
        "No verified dependency",
        [],
        "Its origin is unknown",
        new DeletionGuidance(
            DeletionLevel.NoDeletionRecommended,
            DeletionConclusion.InsufficientEvidence,
            DeletionTarget.None,
            "Deletion safety is not established.",
            "Verify the item before deleting it.",
            [],
            [],
            []));

    private sealed class CaptureHandler(
        string responseBody,
        HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];
        public List<Uri> RequestUris { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri!);
            RequestBodies.Add(request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken));

            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class ThrowingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            throw new HttpRequestException("connection refused");
    }
}
