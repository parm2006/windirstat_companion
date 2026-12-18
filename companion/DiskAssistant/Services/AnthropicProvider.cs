using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class AnthropicProvider : ILlmProvider, IDisposable
{
    public const string AnthropicVersion = "2023-06-01";

    private readonly HttpClient httpClient;
    private readonly string model;
    private readonly string? apiKey;
    private readonly bool redactMetadata;
    private readonly MetadataRedactor redactor;

    public AnthropicProvider(
        HttpClient httpClient,
        string model,
        string? apiKey,
        bool redactMetadata = true,
        MetadataRedactor? redactor = null)
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.model = string.IsNullOrWhiteSpace(model)
            ? throw new ArgumentException("Model name cannot be empty.", nameof(model))
            : model.Trim();
        this.apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        this.redactMetadata = redactMetadata;
        this.redactor = redactor ?? new MetadataRedactor();
    }

    public string? LastRedactedPayloadJson { get; private set; }

    public async Task<FileExplanation> ExplainAsync(
        FileSystemItemMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        FileSystemItemMetadata outboundMetadata = redactMetadata
            ? redactor.Redact(metadata).RedactedMetadata
            : metadata;

        LastRedactedPayloadJson = CloudHttpHelper.SerializeMetadataSnapshot(outboundMetadata);

        string prompt = ExplanationPromptBuilder.Build(outboundMetadata);

        var body = new
        {
            model,
            max_tokens = 1024,
            temperature = 0,
            messages = new[]
            {
                new { role = "user", content = prompt }
            }
        };

        using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
            httpClient,
            () => CreatePostRequest("messages", body),
            "Anthropic",
            cancellationToken);

        AnthropicMessagesResponse? messageResponse;
        try
        {
            messageResponse = await response.Content.ReadFromJsonAsync<AnthropicMessagesResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                "Anthropic returned malformed response JSON.",
                exception);
        }

        string content = ExtractTextContent(messageResponse);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new LlmResponseException(
                "Anthropic returned an empty response.");
        }

        return ExplanationResponseHelper.ParseAndGuardExplanation(
            metadata,
            content,
            "Anthropic");
    }

    public async Task<string> ChatAsync(
        ConversationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        object body = BuildChatBody(request, stream: false);

        using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
            httpClient,
            () => CreatePostRequest("messages", body),
            "Anthropic",
            cancellationToken);

        AnthropicMessagesResponse? messageResponse;
        try
        {
            messageResponse = await response.Content.ReadFromJsonAsync<AnthropicMessagesResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                "Anthropic returned malformed chat JSON.",
                exception);
        }

        string content = ExtractTextContent(messageResponse);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new LlmResponseException(
                "Anthropic returned an empty chat response.");
        }

        return content.Trim();
    }

    public async Task<AgentModelResponse> RunAgentStepAsync(
        string systemPrompt,
        IReadOnlyList<AgentTurnMessage> messages,
        IReadOnlyList<AgentToolDefinition> tools,
        FileSystemItemMetadata? activeMetadata = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(tools);

        if (activeMetadata is not null)
        {
            FileSystemItemMetadata snapshot = redactMetadata
                ? redactor.Redact(activeMetadata).RedactedMetadata
                : activeMetadata;
            LastRedactedPayloadJson = CloudHttpHelper.SerializeMetadataSnapshot(snapshot);
        }

        string Scrub(string? value) =>
            value is null ? string.Empty : (redactMetadata ? redactor.RedactText(value) : value);

        var anthropicMessages = new List<object>();
        var pendingToolResults = new List<object>();

        void FlushToolResults()
        {
            if (pendingToolResults.Count == 0)
            {
                return;
            }

            anthropicMessages.Add(new
            {
                role = "user",
                content = pendingToolResults.ToArray()
            });
            pendingToolResults.Clear();
        }

        foreach (AgentTurnMessage msg in messages)
        {
            if (msg.Role == AgentTurnRole.Tool)
            {
                pendingToolResults.Add(new
                {
                    type = "tool_result",
                    tool_use_id = msg.ToolCallId ?? "toolu_0",
                    content = Scrub(msg.Content)
                });
                continue;
            }

            FlushToolResults();

            if (msg.Role == AgentTurnRole.User)
            {
                anthropicMessages.Add(new { role = "user", content = Scrub(msg.Content) });
            }
            else if (msg.Role == AgentTurnRole.Assistant)
            {
                if (msg.ToolCalls is { Count: > 0 })
                {
                    var blocks = new List<object>();
                    if (!string.IsNullOrWhiteSpace(msg.Content))
                    {
                        blocks.Add(new { type = "text", text = Scrub(msg.Content) });
                    }

                    foreach (AgentToolCall tc in msg.ToolCalls)
                    {
                        blocks.Add(new
                        {
                            type = "tool_use",
                            id = tc.Id,
                            name = tc.ToolName,
                            input = AgentToolParsingHelper.ParseSchemaElement(Scrub(tc.ArgumentsJson))
                        });
                    }

                    anthropicMessages.Add(new { role = "assistant", content = blocks });
                }
                else
                {
                    anthropicMessages.Add(new { role = "assistant", content = Scrub(msg.Content) });
                }
            }
        }

        FlushToolResults();

        var anthropicTools = tools.Select(t => new
        {
            name = t.Name,
            description = t.Description,
            input_schema = AgentToolParsingHelper.ParseSchemaElement(t.ParametersJsonSchema)
        }).ToArray();

        object body = anthropicTools.Length > 0
            ? new
            {
                model,
                max_tokens = 1600,
                temperature = 0.2,
                system = Scrub(systemPrompt),
                messages = anthropicMessages,
                tools = anthropicTools
            }
            : new
            {
                model,
                max_tokens = 1600,
                temperature = 0.2,
                system = Scrub(systemPrompt),
                messages = anthropicMessages
            };

        using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
            httpClient,
            () => CreatePostRequest("messages", body),
            "Anthropic",
            cancellationToken);

        AnthropicMessagesResponse? messageResponse;
        try
        {
            messageResponse = await response.Content.ReadFromJsonAsync<AnthropicMessagesResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                "Anthropic returned malformed agent JSON.",
                exception);
        }

        string text = ExtractTextContent(messageResponse);
        string? cleanedText = string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        var calls = new List<AgentToolCall>();
        if (messageResponse?.Content is not null)
        {
            foreach (AnthropicContentBlock block in messageResponse.Content)
            {
                if (string.Equals(block.Type, "tool_use", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(block.Name))
                {
                    string id = string.IsNullOrWhiteSpace(block.Id) ? $"toolu_{Guid.NewGuid():N}"[..16] : block.Id;
                    string argsJson = block.Input is { ValueKind: JsonValueKind.Object } inputEl
                        ? inputEl.GetRawText()
                        : "{}";
                    calls.Add(new AgentToolCall(id, block.Name.Trim(), argsJson));
                }
            }
        }

        if (calls.Count == 0 && !string.IsNullOrWhiteSpace(cleanedText))
        {
            IReadOnlyList<AgentToolCall> fenced = AgentToolParsingHelper.ExtractFencedToolCalls(cleanedText, out string? stripped);
            if (fenced.Count > 0)
            {
                calls.AddRange(fenced);
                cleanedText = stripped;
            }
        }

        if (calls.Count == 0 && string.IsNullOrWhiteSpace(cleanedText))
        {
            throw new LlmResponseException("Anthropic returned an empty agent response.");
        }

        return new AgentModelResponse(cleanedText, calls);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        ConversationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        object body = BuildChatBody(request, stream: true);

        using HttpResponseMessage response = await SendStreamingWithMappedErrorsAsync(
            () => CreatePostRequest("messages", body),
            cancellationToken);

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        bool hasNonWhitespace = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string payload = line["data:".Length..].Trim();
            if (string.IsNullOrEmpty(payload))
            {
                continue;
            }

            if (payload.Equals("[DONE]", StringComparison.Ordinal))
            {
                break;
            }

            (string? delta, bool stop) = ParseAnthropicStreamEvent(payload);
            if (!string.IsNullOrEmpty(delta))
            {
                if (!string.IsNullOrWhiteSpace(delta))
                {
                    hasNonWhitespace = true;
                }

                yield return delta;
            }

            if (stop)
            {
                break;
            }
        }

        if (!hasNonWhitespace)
        {
            throw new LlmResponseException(
                "Anthropic returned an empty chat response.");
        }
    }

    private object BuildChatBody(ConversationRequest request, bool stream)
    {
        ConversationRequest outboundRequest = redactMetadata
            ? redactor.RedactConversationRequest(request)
            : request;

        LastRedactedPayloadJson = CloudHttpHelper.SerializeMetadataSnapshot(outboundRequest.Metadata);

        var messages = outboundRequest.PreviousMessages
            .Select(message => (object)new
            {
                role = message.Role == ChatRole.User ? "user" : "assistant",
                content = message.Content
            })
            .ToList();

        messages.Add(new
        {
            role = "user",
            content = outboundRequest.UserMessage
        });

        return new
        {
            model,
            max_tokens = 600,
            temperature = 0.2,
            system = ExplanationResponseHelper.BuildChatSystemPrompt(outboundRequest),
            messages,
            stream
        };
    }

    private async Task<HttpResponseMessage> SendStreamingWithMappedErrorsAsync(
        Func<HttpRequestMessage> requestFactory,
        CancellationToken cancellationToken)
    {
        using HttpRequestMessage httpRequest = requestFactory();
        HttpResponseMessage response;

        try
        {
            response = await httpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (TaskCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmTimeoutException(
                "Anthropic took too long to respond. Try again shortly.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LlmConnectionException(
                "Could not connect to Anthropic. Check your internet connection and endpoint URL.",
                exception);
        }

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            throw CloudHttpHelper.CreateHttpStatusException("Anthropic", response.StatusCode, body);
        }

        return response;
    }

    private static (string? Delta, bool Stop) ParseAnthropicStreamEvent(string payload)
    {
        AnthropicStreamEvent? streamEvent;
        try
        {
            streamEvent = JsonSerializer.Deserialize<AnthropicStreamEvent>(
                payload,
                ExplanationResponseHelper.JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                "Anthropic returned malformed chat JSON.",
                exception);
        }

        if (string.Equals(streamEvent?.Type, "error", StringComparison.OrdinalIgnoreCase))
        {
            string message = streamEvent?.Error?.Message ?? "Anthropic returned a streaming error.";
            throw new LlmResponseException($"Anthropic returned an error: {message}");
        }

        if (string.Equals(streamEvent?.Type, "message_stop", StringComparison.OrdinalIgnoreCase))
        {
            return (null, true);
        }

        if (string.Equals(streamEvent?.Type, "content_block_delta", StringComparison.OrdinalIgnoreCase) &&
            streamEvent?.Delta is { Type: var deltaType, Text: var deltaText } &&
            string.Equals(deltaType, "text_delta", StringComparison.OrdinalIgnoreCase))
        {
            return (deltaText, false);
        }

        return (null, false);
    }

    public Task ReleaseModelAsync(CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public void Dispose()
    {
        httpClient.Dispose();
    }

    private HttpRequestMessage CreatePostRequest(string relativePath, object payload)
    {
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            CloudHttpHelper.ResolveRelativeUri(httpClient, relativePath))
        {
            Content = JsonContent.Create(payload)
        };

        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            request.Headers.Add("x-api-key", apiKey);
        }

        request.Headers.Add("anthropic-version", AnthropicVersion);
        return request;
    }

    private static string ExtractTextContent(AnthropicMessagesResponse? response)
    {
        if (response?.Content is null)
        {
            return string.Empty;
        }

        return string.Join(
            Environment.NewLine,
            response.Content
                .Where(block =>
                    string.Equals(block.Type, "text", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(block.Text))
                .Select(block => block.Text!));
    }

    private sealed record AnthropicMessagesResponse(
        [property: JsonPropertyName("content")] IReadOnlyList<AnthropicContentBlock>? Content);

    private sealed record AnthropicContentBlock(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("id")] string? Id = null,
        [property: JsonPropertyName("name")] string? Name = null,
        [property: JsonPropertyName("input")] JsonElement? Input = null);

    private sealed record AnthropicStreamEvent(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("delta")] AnthropicStreamDelta? Delta,
        [property: JsonPropertyName("error")] AnthropicStreamError? Error);

    private sealed record AnthropicStreamDelta(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text);

    private sealed record AnthropicStreamError(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("message")] string? Message);
}
