using System.IO;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class StreamingProviderTests
{
    [Fact]
    public async Task ILlmProvider_default_StreamChatAsync_yields_ChatAsync_result()
    {
        ILlmProvider provider = new ChatOnlyFakeProvider("Single buffered reply");
        var session = CreateSession();
        var chunks = new List<string>();

        await foreach (string chunk in provider.StreamChatAsync(session.CreateRequest("What is this?")))
        {
            chunks.Add(chunk);
        }

        Assert.Equal(["Single buffered reply"], chunks);
    }

    [Fact]
    public async Task OllamaProvider_StreamChatAsync_reads_ndjson_deltas_and_stops_on_done()
    {
        string ndjson = string.Join("\n",
        [
            """{"model":"qwen3:0.6b","message":{"role":"assistant","content":"Hello"},"done":false}""",
            """{"model":"qwen3:0.6b","message":{"role":"assistant","content":" "},"done":false}""",
            """{"model":"qwen3:0.6b","message":{"role":"assistant","content":"world!"},"done":false}""",
            """{"model":"qwen3:0.6b","message":{"role":"assistant","content":""},"done":true}"""
        ]) + "\n";

        var handler = new StreamingCaptureHandler(ndjson, "application/x-ndjson");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var provider = new OllamaProvider(client, "qwen3:0.6b");
        var session = CreateSession();

        var deltas = new List<string>();
        await foreach (string delta in provider.StreamChatAsync(session.CreateRequest("Explain this")))
        {
            deltas.Add(delta);
        }

        Assert.Equal(["Hello", " ", "world!"], deltas);
        using JsonDocument doc = JsonDocument.Parse(handler.RequestBodies.Single());
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.Equal("/api/chat", handler.LastUri!.AbsolutePath);
    }

    [Fact]
    public async Task OllamaProvider_StreamChatAsync_throws_on_malformed_ndjson_or_empty_stream()
    {
        var malformedHandler = new StreamingCaptureHandler(
            """{"message":{"role":"assistant","content":"Hi"},"done":false}""" + "\nnot-json\n",
            "application/x-ndjson");
        using var malformedClient = new HttpClient(malformedHandler)
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var malformedProvider = new OllamaProvider(malformedClient, "qwen3:0.6b");
        var session = CreateSession();

        await Assert.ThrowsAsync<LlmResponseException>(async () =>
        {
            await foreach (string _ in malformedProvider.StreamChatAsync(session.CreateRequest("Hi")))
            {
            }
        });

        var emptyHandler = new StreamingCaptureHandler(
            """{"message":{"role":"assistant","content":""},"done":true}""" + "\n",
            "application/x-ndjson");
        using var emptyClient = new HttpClient(emptyHandler)
        {
            BaseAddress = new Uri("http://localhost:11434/")
        };
        var emptyProvider = new OllamaProvider(emptyClient, "qwen3:0.6b");

        await Assert.ThrowsAsync<LlmResponseException>(async () =>
        {
            await foreach (string _ in emptyProvider.StreamChatAsync(session.CreateRequest("Hi")))
            {
            }
        });
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_StreamChatAsync_reads_sse_deltas_until_done_and_redacts()
    {
        string sse = string.Join("\n",
        [
            ": keep-alive",
            """data: {"choices":[{"index":0,"delta":{"role":"assistant"}}]}""",
            "",
            """data: {"choices":[{"index":0,"delta":{"content":"Clear "}}]}""",
            """data: {"choices":[]}""",
            """data: {"choices":[{"index":0,"delta":{"content":"contents"}}]}""",
            """data: {"choices":[{"index":0,"delta":{"content":" safely."}}]}""",
            "data: [DONE]",
            """data: {"choices":[{"index":0,"delta":{"content":"ignored after DONE"}}]}"""
        ]) + "\n";

        var handler = new StreamingCaptureHandler(sse, "text/event-stream");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        var provider = new OpenAiCompatibleProvider(
            client,
            "gpt-4.1-mini",
            "sk-test-stream",
            redactMetadata: true,
            redactor: redactor,
            providerDisplayName: "OpenAI");
        var session = CreateSession(@"C:\Users\alexdev\AppData\Local\Temp\scratch.tmp");

        var deltas = new List<string>();
        await foreach (string delta in provider.StreamChatAsync(
            session.CreateRequest("Can alexdev remove this?")))
        {
            deltas.Add(delta);
        }

        Assert.Equal(["Clear ", "contents", " safely."], deltas);
        Assert.Equal("Bearer", handler.LastAuthScheme);
        Assert.Equal("sk-test-stream", handler.LastAuthParameter);
        Assert.Equal("/v1/chat/completions", handler.LastUri!.AbsolutePath);

        string sentBody = handler.RequestBodies.Single();
        using JsonDocument doc = JsonDocument.Parse(sentBody);
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.DoesNotContain("alexdev", sentBody, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(provider.LastRedactedPayloadJson);
        Assert.DoesNotContain("alexdev", provider.LastRedactedPayloadJson!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task OpenAiCompatibleProvider_StreamChatAsync_maps_http_errors_and_malformed_sse()
    {
        var unauthHandler = new StreamingCaptureHandler(
            "unauthorized",
            "application/json",
            HttpStatusCode.Unauthorized);
        using var unauthClient = new HttpClient(unauthHandler)
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };
        var unauthProvider = new OpenAiCompatibleProvider(
            unauthClient,
            "gpt-4.1-mini",
            "bad-key",
            providerDisplayName: "OpenAI");
        var session = CreateSession();

        LlmResponseException authEx = await Assert.ThrowsAsync<LlmResponseException>(async () =>
        {
            await foreach (string _ in unauthProvider.StreamChatAsync(session.CreateRequest("Hi")))
            {
            }
        });
        Assert.Contains("rejected the API key", authEx.Message);

        var malformedHandler = new StreamingCaptureHandler(
            "data: {not-valid-json}\n",
            "text/event-stream");
        using var malformedClient = new HttpClient(malformedHandler)
        {
            BaseAddress = new Uri("https://api.openai.com/v1/")
        };
        var malformedProvider = new OpenAiCompatibleProvider(
            malformedClient,
            "gpt-4.1-mini",
            "sk-key",
            providerDisplayName: "OpenAI");

        await Assert.ThrowsAsync<LlmResponseException>(async () =>
        {
            await foreach (string _ in malformedProvider.StreamChatAsync(session.CreateRequest("Hi")))
            {
            }
        });
    }

    [Fact]
    public async Task AnthropicProvider_StreamChatAsync_reads_text_deltas_and_sends_headers()
    {
        string sse = string.Join("\n",
        [
            "event: message_start",
            """data: {"type":"message_start","message":{"id":"msg_1"}}""",
            "",
            "event: content_block_start",
            """data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}""",
            "",
            "event: ping",
            """data: {"type":"ping"}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Keep "}}""",
            "",
            "event: content_block_delta",
            """data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"this file."}}""",
            "",
            "event: message_delta",
            """data: {"type":"message_delta","delta":{"stop_reason":"end_turn"}}""",
            "",
            "event: message_stop",
            """data: {"type":"message_stop"}"""
        ]) + "\n";

        var handler = new StreamingCaptureHandler(sse, "text/event-stream");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.anthropic.com/v1/")
        };
        var redactor = new MetadataRedactor("alexdev", "DEVBOX-01");
        var provider = new AnthropicProvider(
            client,
            "claude-sonnet-4-5",
            "sk-ant-stream",
            redactMetadata: true,
            redactor: redactor);
        var session = CreateSession(@"C:\Users\alexdev\Documents\notes.txt");

        var deltas = new List<string>();
        await foreach (string delta in provider.StreamChatAsync(
            session.CreateRequest("What is alexdev's file?")))
        {
            deltas.Add(delta);
        }

        Assert.Equal(["Keep ", "this file."], deltas);
        Assert.Equal("/v1/messages", handler.LastUri!.AbsolutePath);
        Assert.Equal("sk-ant-stream", handler.LastApiKeyHeader);
        Assert.Equal(AnthropicProvider.AnthropicVersion, handler.LastAnthropicVersion);

        string sentBody = handler.RequestBodies.Single();
        using JsonDocument doc = JsonDocument.Parse(sentBody);
        Assert.True(doc.RootElement.GetProperty("stream").GetBoolean());
        Assert.DoesNotContain("alexdev", sentBody, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnthropicProvider_StreamChatAsync_throws_on_sse_error_event()
    {
        string sse = string.Join("\n",
        [
            "event: error",
            """data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}"""
        ]) + "\n";

        var handler = new StreamingCaptureHandler(sse, "text/event-stream");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://api.anthropic.com/v1/")
        };
        var provider = new AnthropicProvider(client, "claude-sonnet-4-5", "sk-ant-key");
        var session = CreateSession();

        LlmResponseException ex = await Assert.ThrowsAsync<LlmResponseException>(async () =>
        {
            await foreach (string _ in provider.StreamChatAsync(session.CreateRequest("Hi")))
            {
            }
        });

        Assert.Contains("Overloaded", ex.Message);
    }

    [Fact]
    public async Task ChatCoordinator_SendStreamingAsync_accumulates_commits_and_checks_safety_reminder()
    {
        var provider = new StreamingFakeProvider((_, _) =>
            YieldChunksAsync(["You can ", "remove ", "unused cache files."]));
        ConversationSession session = CreateSession();
        var coordinator = new ChatCoordinator(session, provider);
        var observed = new List<string>();

        ChatTurnResult result = await coordinator.SendStreamingAsync(
            "What should I do?",
            delta => observed.Add(delta));

        Assert.Equal(["You can ", "remove ", "unused cache files."], observed);
        Assert.Equal("What should I do?", result.UserMessage);
        Assert.Equal("You can remove unused cache files.", result.AssistantMessage);
        Assert.True(result.ShowDeletionSafetyReminder);
        Assert.Equal(2, session.CreateRequest("next").PreviousMessages.Count);
        Assert.False(coordinator.IsSending);
    }

    [Fact]
    public async Task ChatCoordinator_SendStreamingAsync_rejects_concurrent_send_and_recovers_after_failure()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int attempt = 0;

        var provider = new StreamingFakeProvider(async (_, ct) =>
        {
            attempt++;
            if (attempt == 1)
            {
                await gate.Task.WaitAsync(ct);
                throw new LlmConnectionException("offline", new HttpRequestException("offline"));
            }

            return new[] { "Recovered ", "stream" };
        });

        ConversationSession session = CreateSession();
        var coordinator = new ChatCoordinator(session, provider);

        var firstObserved = new List<string>();
        Task<ChatTurnResult> firstTask = coordinator.SendStreamingAsync(
            "First question",
            delta => firstObserved.Add(delta));

        await provider.StreamStarted.Task;
        Assert.True(coordinator.IsSending);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => coordinator.SendStreamingAsync("Second question", _ => { }));

        gate.SetResult();
        await Assert.ThrowsAsync<LlmConnectionException>(() => firstTask);

        Assert.False(coordinator.IsSending);
        Assert.Empty(session.Messages);

        var retryObserved = new List<string>();
        ChatTurnResult retry = await coordinator.SendStreamingAsync(
            "Retry question",
            delta => retryObserved.Add(delta));

        Assert.Equal(["Recovered ", "stream"], retryObserved);
        Assert.Equal("Recovered stream", retry.AssistantMessage);
        Assert.Equal(2, session.Messages.Count);
    }

    private static ConversationSession CreateSession(string path = @"D:\Downloads\image.png") => new(
        new FileSystemItemMetadata(
            path,
            Path.GetFileName(path),
            Path.GetExtension(path),
            false,
            100,
            FileAttributes.Archive,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local,
            FileContentKind.Image,
            true),
        new FileExplanation(
            "An image",
            "Stores an image",
            "low",
            "Unknown",
            "Image viewer",
            "No verified dependency",
            [],
            "Unknown origin",
            new DeletionGuidance(
                DeletionLevel.NoDeletionRecommended,
                DeletionConclusion.InsufficientEvidence,
                DeletionTarget.None,
                "Deletion safety is not established.",
                "Verify before deleting.",
                [],
                [],
                [])));

    private static async IAsyncEnumerable<string> YieldChunksAsync(IEnumerable<string> chunks)
    {
        foreach (string chunk in chunks)
        {
            await Task.Yield();
            yield return chunk;
        }
    }

    private sealed class ChatOnlyFakeProvider(string reply) : ILlmProvider
    {
        public Task<FileExplanation> ExplainAsync(
            FileSystemItemMetadata metadata,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> ChatAsync(
            ConversationRequest request,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(reply);

        public Task ReleaseModelAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StreamingFakeProvider(
        Func<ConversationRequest, CancellationToken, IAsyncEnumerable<string>>? streamFactory = null) : ILlmProvider
    {
        private readonly Func<ConversationRequest, CancellationToken, Task<IEnumerable<string>>>? asyncBatchFactory;

        public StreamingFakeProvider(
            Func<ConversationRequest, CancellationToken, Task<IEnumerable<string>>> asyncBatchFactory)
            : this((Func<ConversationRequest, CancellationToken, IAsyncEnumerable<string>>?)null)
        {
            this.asyncBatchFactory = asyncBatchFactory;
        }

        public TaskCompletionSource StreamStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<FileExplanation> ExplainAsync(
            FileSystemItemMetadata metadata,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<string> ChatAsync(
            ConversationRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async IAsyncEnumerable<string> StreamChatAsync(
            ConversationRequest request,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            StreamStarted.TrySetResult();

            if (streamFactory is not null)
            {
                await foreach (string chunk in streamFactory(request, cancellationToken).WithCancellation(cancellationToken))
                {
                    yield return chunk;
                }

                yield break;
            }

            if (asyncBatchFactory is not null)
            {
                foreach (string chunk in await asyncBatchFactory(request, cancellationToken))
                {
                    yield return chunk;
                }
            }
        }

        public Task ReleaseModelAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class StreamingCaptureHandler(
        string responseBody,
        string mediaType,
        HttpStatusCode statusCode = HttpStatusCode.OK) : HttpMessageHandler
    {
        public List<string> RequestBodies { get; } = [];
        public Uri? LastUri { get; private set; }
        public string? LastAuthScheme { get; private set; }
        public string? LastAuthParameter { get; private set; }
        public string? LastApiKeyHeader { get; private set; }
        public string? LastAnthropicVersion { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastAuthScheme = request.Headers.Authorization?.Scheme;
            LastAuthParameter = request.Headers.Authorization?.Parameter;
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
                Content = new StringContent(responseBody, Encoding.UTF8, mediaType)
            };
        }
    }
}
