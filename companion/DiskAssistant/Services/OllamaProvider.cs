using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class OllamaProvider : ILlmProvider, IDisposable
{
    private readonly HttpClient httpClient;
    private readonly string model;

    public OllamaProvider(HttpClient httpClient, string model)
    {
        this.httpClient = httpClient;
        this.model = model;
    }

    public async Task<FileExplanation> ExplainAsync(
        FileSystemItemMetadata metadata,
        CancellationToken cancellationToken = default)
    {
        string prompt = ExplanationPromptBuilder.Build(metadata);

        var request = new
        {
            model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = prompt
                }
            },
            stream = false,
            think = false,
            keep_alive = "10m",
            format = CreateResponseFormat(),
            options = new
            {
                temperature = 0,
                num_ctx = 2048,
                num_predict = 350
            }
        };

        HttpResponseMessage response;

        try
        {
            response = await httpClient.PostAsJsonAsync(
                "api/chat",
                request,
                cancellationToken);
        }
        catch (TaskCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmTimeoutException(
                "Ollama took too long to respond. Try again or use a smaller model.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LlmConnectionException(
                "Could not connect to Ollama at http://localhost:11434. " +
                "Confirm that Ollama is running.",
                exception);
        }

        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(
                cancellationToken);

            throw new LlmResponseException(
                $"Ollama returned {(int)response.StatusCode}: {error}");
        }

        OllamaChatResponse? ollamaResponse =
            await response.Content.ReadFromJsonAsync<OllamaChatResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);

        string? responseContent = ollamaResponse?.Message?.Content;

        if (string.IsNullOrWhiteSpace(responseContent))
        {
            throw new LlmResponseException(
                "Ollama returned an empty response.");
        }

        return ExplanationResponseHelper.ParseAndGuardExplanation(
            metadata,
            responseContent,
            "Ollama");
    }

    public async Task<string> ChatAsync(
        ConversationRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        object body = BuildChatRequestBody(request, stream: false);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.PostAsJsonAsync(
                "api/chat",
                body,
                cancellationToken);
        }
        catch (TaskCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmTimeoutException(
                "Ollama took too long to answer. Try again or use a smaller model.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LlmConnectionException(
                "Could not connect to Ollama. Confirm that Ollama is running.",
                exception);
        }

        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new LlmResponseException(
                $"Ollama returned {(int)response.StatusCode}: {error}");
        }

        OllamaChatResponse? ollamaResponse;
        try
        {
            ollamaResponse =
                await response.Content.ReadFromJsonAsync<OllamaChatResponse>(
                    ExplanationResponseHelper.JsonOptions,
                    cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                "Ollama returned malformed chat JSON.",
                exception);
        }

        string? content = ollamaResponse?.Message?.Content;
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new LlmResponseException(
                "Ollama returned an empty chat response.");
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

        var ollamaMessages = new List<object>
        {
            new { role = "system", content = systemPrompt }
        };

        foreach (AgentTurnMessage msg in messages)
        {
            switch (msg.Role)
            {
                case AgentTurnRole.User:
                    ollamaMessages.Add(new { role = "user", content = msg.Content ?? string.Empty });
                    break;
                case AgentTurnRole.Assistant:
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        var mapped = msg.ToolCalls.Select(tc => new
                        {
                            function = new
                            {
                                name = tc.ToolName,
                                arguments = AgentToolParsingHelper.ParseSchemaElement(tc.ArgumentsJson)
                            }
                        }).ToArray();

                        ollamaMessages.Add(new
                        {
                            role = "assistant",
                            content = msg.Content ?? string.Empty,
                            tool_calls = mapped
                        });
                    }
                    else
                    {
                        ollamaMessages.Add(new { role = "assistant", content = msg.Content ?? string.Empty });
                    }
                    break;
                case AgentTurnRole.Tool:
                    ollamaMessages.Add(new
                    {
                        role = "tool",
                        content = msg.Content ?? string.Empty
                    });
                    break;
            }
        }

        var ollamaTools = tools.Select(t => new
        {
            type = "function",
            function = new
            {
                name = t.Name,
                description = t.Description,
                parameters = AgentToolParsingHelper.ParseSchemaElement(t.ParametersJsonSchema)
            }
        }).ToArray();

        var body = new
        {
            model,
            messages = ollamaMessages,
            tools = ollamaTools,
            stream = false,
            think = false,
            keep_alive = "10m",
            options = new
            {
                temperature = 0.2,
                num_ctx = 8192,
                num_predict = 1200
            }
        };

        HttpResponseMessage response;
        try
        {
            response = await httpClient.PostAsJsonAsync("api/chat", body, cancellationToken);
        }
        catch (TaskCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmTimeoutException(
                "Ollama took too long to respond. Try again or use a smaller model.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LlmConnectionException(
                "Could not connect to Ollama. Confirm that Ollama is running.",
                exception);
        }

        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new LlmResponseException($"Ollama returned {(int)response.StatusCode}: {error}");
        }

        OllamaChatResponse? ollamaResponse;
        try
        {
            ollamaResponse = await response.Content.ReadFromJsonAsync<OllamaChatResponse>(
                ExplanationResponseHelper.JsonOptions,
                cancellationToken);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException("Ollama returned malformed agent JSON.", exception);
        }

        string? rawText = string.IsNullOrWhiteSpace(ollamaResponse?.Message?.Content)
            ? null
            : ollamaResponse.Message.Content.Trim();

        var calls = new List<AgentToolCall>();
        if (ollamaResponse?.Message?.ToolCalls is { Count: > 0 } nativeCalls)
        {
            foreach (OllamaToolCall tc in nativeCalls)
            {
                string? name = tc.Function?.Name;
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                string argsJson = "{}";
                if (tc.Function?.Arguments is JsonElement argsEl)
                {
                    argsJson = argsEl.ValueKind == JsonValueKind.String
                        ? argsEl.GetString() ?? "{}"
                        : argsEl.GetRawText();
                }

                calls.Add(new AgentToolCall(
                    $"call_{Guid.NewGuid():N}"[..16],
                    name.Trim(),
                    argsJson));
            }
        }

        if (calls.Count == 0 && !string.IsNullOrWhiteSpace(rawText))
        {
            IReadOnlyList<AgentToolCall> fenced = AgentToolParsingHelper.ExtractFencedToolCalls(rawText, out string? cleaned);
            if (fenced.Count > 0)
            {
                calls.AddRange(fenced);
                rawText = cleaned;
            }
        }

        if (calls.Count == 0 && string.IsNullOrWhiteSpace(rawText))
        {
            throw new LlmResponseException("Ollama returned an empty agent response.");
        }

        return new AgentModelResponse(rawText, calls);
    }

    public async IAsyncEnumerable<string> StreamChatAsync(
        ConversationRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        object body = BuildChatRequestBody(request, stream: true);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, "api/chat")
        {
            Content = JsonContent.Create(body)
        };

        using HttpResponseMessage response = await SendStreamingRequestAsync(
            httpRequest,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            string error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new LlmResponseException(
                $"Ollama returned {(int)response.StatusCode}: {error}");
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);

        bool hasNonWhitespace = false;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            (string? delta, bool done) = ParseOllamaStreamLine(line);
            if (!string.IsNullOrEmpty(delta))
            {
                if (!string.IsNullOrWhiteSpace(delta))
                {
                    hasNonWhitespace = true;
                }

                yield return delta;
            }

            if (done)
            {
                break;
            }
        }

        if (!hasNonWhitespace)
        {
            throw new LlmResponseException(
                "Ollama returned an empty chat response.");
        }
    }

    private object BuildChatRequestBody(ConversationRequest request, bool stream)
    {
        var messages = new List<object>
        {
            new
            {
                role = "system",
                content = ExplanationResponseHelper.BuildChatSystemPrompt(request)
            }
        };

        messages.AddRange(request.PreviousMessages.Select(message => (object)new
        {
            role = message.Role == ChatRole.User ? "user" : "assistant",
            content = message.Content
        }));

        messages.Add(new
        {
            role = "user",
            content = request.UserMessage
        });

        return new
        {
            model,
            messages,
            stream,
            think = false,
            keep_alive = "10m",
            options = new
            {
                temperature = 0.2,
                num_ctx = 2048,
                num_predict = 400
            }
        };
    }

    private async Task<HttpResponseMessage> SendStreamingRequestAsync(
        HttpRequestMessage httpRequest,
        CancellationToken cancellationToken)
    {
        try
        {
            return await httpClient.SendAsync(
                httpRequest,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
        }
        catch (TaskCanceledException exception)
            when (!cancellationToken.IsCancellationRequested)
        {
            throw new LlmTimeoutException(
                "Ollama took too long to answer. Try again or use a smaller model.",
                exception);
        }
        catch (HttpRequestException exception)
        {
            throw new LlmConnectionException(
                "Could not connect to Ollama. Confirm that Ollama is running.",
                exception);
        }
    }

    private static (string? Delta, bool Done) ParseOllamaStreamLine(string line)
    {
        OllamaStreamChunk? chunk;
        try
        {
            chunk = JsonSerializer.Deserialize<OllamaStreamChunk>(
                line,
                ExplanationResponseHelper.JsonOptions);
        }
        catch (JsonException exception)
        {
            throw new LlmResponseException(
                "Ollama returned malformed chat JSON.",
                exception);
        }

        if (chunk?.Error is { } error && !string.IsNullOrWhiteSpace(error))
        {
            throw new LlmResponseException($"Ollama returned an error: {error}");
        }

        return (chunk?.Message?.Content, chunk?.Done ?? false);
    }

    public async Task ReleaseModelAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await httpClient.PostAsJsonAsync(
                "api/generate",
                new
                {
                    model,
                    stream = false,
                    keep_alive = 0
                },
                cancellationToken);
        }
        catch
        {
            // Releasing local model memory is best effort during shutdown.
        }
    }

    public void Dispose()
    {
        httpClient.Dispose();
    }

    private static object CreateResponseFormat()
    {
        object stringProperty = new { type = "string" };
        object stringArrayProperty = new
        {
            type = "array",
            items = new { type = "string" }
        };

        return new
        {
            type = "object",
            properties = new
            {
                summary = stringProperty,
                purpose = stringProperty,
                importance = new
                {
                    type = "string",
                    @enum = new[] { "high", "medium", "low", "unknown" }
                },
                likelyCreatedBy = stringProperty,
                openedBy = stringProperty,
                currentlyRequiredBy = stringProperty,
                evidence = stringArrayProperty,
                uncertainty = stringProperty,
                deletionGuidance = new
                {
                    type = "object",
                    properties = new
                    {
                        level = new
                        {
                            type = "string",
                            @enum = new[]
                            {
                                "noDeletionRecommended",
                                "officialCleanupOnly",
                                "folderContentsMayBeCleared",
                                "selectedItemMayBeDeleted"
                            }
                        },
                        conclusion = new
                        {
                            type = "string",
                            @enum = new[]
                            {
                                "doNotDelete",
                                "insufficientEvidence",
                                "useOfficialCleanupMethod",
                                "canClearContents",
                                "canDeleteSelectedItem"
                            }
                        },
                        target = new
                        {
                            type = "string",
                            @enum = new[]
                            {
                                "none",
                                "selectedFile",
                                "selectedFolder",
                                "folderContentsOnly",
                                "officialCleanupTool"
                            }
                        },
                        explanation = stringProperty,
                        recommendedAction = stringProperty,
                        possibleEffects = stringArrayProperty,
                        evidence = stringArrayProperty,
                        sources = stringArrayProperty
                    },
                    required = new[]
                    {
                        "level", "conclusion", "target", "explanation",
                        "recommendedAction", "possibleEffects", "evidence", "sources"
                    },
                    additionalProperties = false
                }
            },
            required = new[]
            {
                "summary", "purpose", "importance", "likelyCreatedBy", "openedBy",
                "currentlyRequiredBy", "evidence", "uncertainty", "deletionGuidance"
            },
            additionalProperties = false
        };
    }

    private sealed record OllamaChatResponse(
        OllamaMessage Message);

    private sealed record OllamaStreamChunk(
        OllamaMessage? Message,
        bool Done,
        string? Error);

    private sealed record OllamaMessage(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("tool_calls")] IReadOnlyList<OllamaToolCall>? ToolCalls = null);

    private sealed record OllamaToolCall(
        [property: JsonPropertyName("function")] OllamaToolFunction? Function);

    private sealed record OllamaToolFunction(
        [property: JsonPropertyName("name")] string? Name,
        [property: JsonPropertyName("arguments")] JsonElement? Arguments);
}
