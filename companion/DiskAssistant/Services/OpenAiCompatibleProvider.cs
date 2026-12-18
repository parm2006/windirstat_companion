using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class OpenAiCompatibleProvider : ILlmProvider, IDisposable
{
    private readonly HttpClient httpClient;
    private readonly string model;
    private readonly string? apiKey;
    private readonly bool redactMetadata;
    private readonly MetadataRedactor redactor;
    private readonly string providerDisplayName;

    public OpenAiCompatibleProvider(
        HttpClient httpClient,
        string model,
        string? apiKey,
        bool redactMetadata = true,
        MetadataRedactor? redactor = null,
        string providerDisplayName = "OpenAI-Compatible API")
    {
        this.httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        this.model = string.IsNullOrWhiteSpace(model)
            ? throw new ArgumentException("Model name cannot be empty.", nameof(model))
            : model.Trim();
        this.apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
        this.redactMetadata = redactMetadata;
        this.redactor = redactor ?? new MetadataRedactor();
        this.providerDisplayName = providerDisplayName;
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
            messages = new[]
            {
                new { role = "user", content = prompt }
            },
            temperature = 0,
            response_format = new { type = "json_object" }
        };

        using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
            httpClient,
            () => CreatePostRequest("chat/completions", body),
            providerDisplayName,
            cancellationToken);

        OpenAiChatCompletionResponse? completion;
        try
        {
            completion = await response.Content.ReadFromJsonAsync<OpenAiChatCompletionResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned malformed response JSON.",
                exception);
        }

        string? content = completion?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned an empty response.");
        }

        // Always enforce deterministic safety ceiling against original unredacted metadata.
        return ExplanationResponseHelper.ParseAndGuardExplanation(
            metadata,
            content,
            providerDisplayName);
    }

    public async Task<string> ChatAsync(
        ConversationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        object body = BuildChatBody(request, stream: false);

        using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
            httpClient,
            () => CreatePostRequest("chat/completions", body),
            providerDisplayName,
            cancellationToken);

        OpenAiChatCompletionResponse? completion;
        try
        {
            completion = await response.Content.ReadFromJsonAsync<OpenAiChatCompletionResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned malformed chat JSON.",
                exception);
        }

        string? content = completion?.Choices?.FirstOrDefault()?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned an empty chat response.");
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

        var openAiMessages = new List<object>
        {
            new { role = "system", content = Scrub(systemPrompt) }
        };

        foreach (AgentTurnMessage msg in messages)
        {
            switch (msg.Role)
            {
                case AgentTurnRole.User:
                    openAiMessages.Add(new { role = "user", content = Scrub(msg.Content) });
                    break;
                case AgentTurnRole.Assistant:
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        var mappedCalls = msg.ToolCalls.Select(tc =>
                        {
                            var callDict = new Dictionary<string, object?>
                            {
                                ["id"] = tc.Id,
                                ["type"] = "function",
                                ["function"] = new
                                {
                                    name = tc.ToolName,
                                    arguments = Scrub(tc.ArgumentsJson)
                                }
                            };

                            if (!string.IsNullOrWhiteSpace(tc.ExtraContentJson))
                            {
                                try
                                {
                                    callDict["extra_content"] = JsonSerializer.Deserialize<JsonElement>(tc.ExtraContentJson);
                                }
                                catch (JsonException)
                                {
                                }
                            }

                            return callDict;
                        }).ToArray();

                        openAiMessages.Add(new
                        {
                            role = "assistant",
                            content = string.IsNullOrWhiteSpace(msg.Content) ? null : Scrub(msg.Content),
                            tool_calls = mappedCalls
                        });
                    }
                    else
                    {
                        openAiMessages.Add(new { role = "assistant", content = Scrub(msg.Content) });
                    }
                    break;
                case AgentTurnRole.Tool:
                    openAiMessages.Add(new
                    {
                        role = "tool",
                        tool_call_id = msg.ToolCallId ?? "call_0",
                        content = Scrub(msg.Content)
                    });
                    break;
            }
        }

        var openAiTools = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = AgentToolParsingHelper.ParseSchemaElement(t.ParametersJsonSchema)
            }
        }).ToArray();

        object body = openAiTools.Length > 0
            ? new
            {
                model,
                messages = openAiMessages,
                tools = openAiTools,
                tool_choice = "auto",
                temperature = 0.2,
                max_tokens = 4096
            }
            : new
            {
                model,
                messages = openAiMessages,
                temperature = 0.2,
                max_tokens = 4096
            };

        using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
            httpClient,
            () => CreatePostRequest("chat/completions", body),
            providerDisplayName,
            cancellationToken);

        OpenAiChatCompletionResponse? completion;
        try
        {
            completion = await response.Content.ReadFromJsonAsync<OpenAiChatCompletionResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned malformed agent JSON.",
                exception);
        }

        OpenAiMessage? message = completion?.Choices?.FirstOrDefault()?.Message;
        string? rawText = string.IsNullOrWhiteSpace(message?.Content) ? null : message.Content.Trim();

        var parsedCalls = new List<AgentToolCall>();
        if (message?.ToolCalls is { Count: > 0 })
        {
            foreach (OpenAiToolCall tc in message.ToolCalls)
            {
                string? name = tc.Function?.Name;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                string args = string.IsNullOrWhiteSpace(tc.Function?.Arguments) ? "{}" : tc.Function.Arguments;
                string id = string.IsNullOrWhiteSpace(tc.Id) ? $"call_{Guid.NewGuid():N}"[..16] : tc.Id;
                string? extraJson = tc.ExtraContent is { ValueKind: JsonValueKind.Object } elem
                    ? elem.GetRawText()
                    : null;
                parsedCalls.Add(new AgentToolCall(id, name.Trim(), args, extraJson));
            }
        }

        if (parsedCalls.Count == 0 && !string.IsNullOrWhiteSpace(rawText))
        {
            IReadOnlyList<AgentToolCall> fenced = AgentToolParsingHelper.ExtractFencedToolCalls(rawText, out string? cleaned);
            if (fenced.Count > 0)
            {
                parsedCalls.AddRange(fenced);
                rawText = cleaned;
            }
        }

        if (parsedCalls.Count == 0 && string.IsNullOrWhiteSpace(rawText))
        {
            throw new LlmResponseException($"{providerDisplayName} returned an empty agent response.");
        }

        return new AgentModelResponse(rawText, parsedCalls);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        ConversationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        object body = BuildChatBody(request, stream: true);

        using HttpResponseMessage response = await SendStreamingWithMappedErrorsAsync(
            () => CreatePostRequest("chat/completions", body),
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

            string? delta = ParseOpenAiStreamDelta(payload);
            if (!string.IsNullOrEmpty(delta))
            {
                if (!string.IsNullOrWhiteSpace(delta))
                {
                    hasNonWhitespace = true;
                }

                yield return delta;
            }
        }

        if (!hasNonWhitespace)
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned an empty chat response.");
        }
    }

    private object BuildChatBody(ConversationRequest request, bool stream)
    {
        ConversationRequest outboundRequest = redactMetadata
            ? redactor.RedactConversationRequest(request)
            : request;

        LastRedactedPayloadJson = CloudHttpHelper.SerializeMetadataSnapshot(outboundRequest.Metadata);

        var messages = new List<object>
        {
            new
            {
                role = "system",
                content = ExplanationResponseHelper.BuildChatSystemPrompt(outboundRequest)
            }
        };

        messages.AddRange(outboundRequest.PreviousMessages.Select(message => (object)new
        {
            role = message.Role == ChatRole.User ? "user" : "assistant",
            content = message.Content
        }));

        messages.Add(new
        {
            role = "user",
            content = outboundRequest.UserMessage
        });

        return new
        {
            model,
            messages,
            temperature = 0.2,
            max_tokens = 500,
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
                $"{providerDisplayName} took too long to respond. Try again shortly.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LlmConnectionException(
                $"Could not connect to {providerDisplayName}. Check your internet connection and endpoint URL.",
                exception);
        }

        if (!response.IsSuccessStatusCode)
        {
            string body = await response.Content.ReadAsStringAsync(cancellationToken);
            response.Dispose();
            throw CloudHttpHelper.CreateHttpStatusException(providerDisplayName, response.StatusCode, body);
        }

        return response;
    }

    private string? ParseOpenAiStreamDelta(string payload)
    {
        OpenAiChatStreamChunk? chunk;
        try
        {
            chunk = JsonSerializer.Deserialize<OpenAiChatStreamChunk>(
                payload,
                ExplanationResponseHelper.JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                $"{providerDisplayName} returned malformed chat JSON.",
                exception);
        }

        return chunk?.Choices?.FirstOrDefault()?.Delta?.Content;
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
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        }

        return request;
    }

    private sealed record OpenAiChatCompletionResponse(
        [property: JsonPropertyName("choices")] IReadOnlyList<OpenAiChoice>? Choices);

    private sealed record OpenAiChoice(
        [property: JsonPropertyName("message")] OpenAiMessage? Message);

    private sealed record OpenAiMessage(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] IReadOnlyList<OpenAiToolCall>? ToolCalls = null);

    private sealed record OpenAiToolCall(
        [property: JsonPropertyName("id")] string? Id,
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("function")] OpenAiToolFunction? Function,
        [property: JsonPropertyName("extra_content")] JsonElement? ExtraContent = null);

    private sealed record OpenAiToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] string? Arguments);

    private sealed record OpenAiChatStreamChunk(
        [property: JsonPropertyName("choices")] IReadOnlyList<OpenAiStreamChoice>? Choices);

    private sealed record OpenAiStreamChoice(
        [property: JsonPropertyName("delta")] OpenAiMessage? Delta);
}
