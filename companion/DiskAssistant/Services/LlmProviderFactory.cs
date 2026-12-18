using System.Diagnostics;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed record ConnectionTestResult(
    bool Success,
    string Message,
    long ElapsedMs,
    IReadOnlyList<string>? AvailableModels = null);

public static class LlmProviderFactory
{
    public static string GetProviderDisplayName(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return settings.ProviderType switch
        {
            LlmProviderType.Ollama => "Ollama",
            LlmProviderType.Anthropic => "Anthropic",
            LlmProviderType.OpenAiCompatible => ProviderPreset.InferPresetId(settings) switch
            {
                "gemini" => "Gemini",
                "openai" => "OpenAI",
                "groq" => "Groq",
                "openrouter" => "OpenRouter",
                _ => "OpenAI-Compatible API"
            },
            _ => "LLM Provider"
        };
    }

    public static string? ResolveApiKey(AppSettings settings, string? apiKeyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (!string.IsNullOrWhiteSpace(apiKeyOverride))
        {
            return apiKeyOverride.Trim();
        }

        string? dpapiKey = DpapiSecretProtector.Unprotect(settings.EncryptedApiKey);
        if (!string.IsNullOrWhiteSpace(dpapiKey))
        {
            return dpapiKey.Trim();
        }

        return ResolveEnvironmentApiKey(settings);
    }

    public static bool HasResolvedApiKey(AppSettings settings) =>
        !string.IsNullOrWhiteSpace(ResolveApiKey(settings));

    private static string? ResolveEnvironmentApiKey(AppSettings settings)
    {
        string presetId = ProviderPreset.InferPresetId(settings);
        string[] candidates = presetId switch
        {
            "gemini" => ["GEMINI_API_KEY", "GOOGLE_API_KEY"],
            "openai" => ["OPENAI_API_KEY"],
            "anthropic" => ["ANTHROPIC_API_KEY"],
            "groq" => ["GROQ_API_KEY"],
            "openrouter" => ["OPENROUTER_API_KEY"],
            _ => []
        };

        foreach (string envName in candidates)
        {
            string? val = Environment.GetEnvironmentVariable(envName);
            if (!string.IsNullOrWhiteSpace(val))
            {
                return val.Trim();
            }
        }

        return null;
    }

    public static ILlmProvider Create(
        AppSettings settings,
        string? apiKeyOverride = null,
        HttpClient? httpClient = null)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string? resolvedApiKey = ResolveApiKey(settings, apiKeyOverride);

        switch (settings.ProviderType)
        {
            case LlmProviderType.Ollama:
            {
                string normalized = OllamaSetupStatusService.NormalizeEndpoint(settings.Endpoint);
                HttpClient client = httpClient ?? new HttpClient
                {
                    BaseAddress = new Uri(normalized),
                    Timeout = TimeSpan.FromMinutes(5)
                };
                return new OllamaProvider(client, settings.Model);
            }

            case LlmProviderType.OpenAiCompatible:
            {
                Uri baseUri = CloudHttpHelper.NormalizeBaseUri(settings.Endpoint);
                HttpClient client = httpClient ?? new HttpClient
                {
                    BaseAddress = baseUri,
                    Timeout = TimeSpan.FromSeconds(60)
                };
                string displayName = GetProviderDisplayName(settings);
                return new OpenAiCompatibleProvider(
                    client,
                    settings.Model,
                    resolvedApiKey,
                    redactMetadata: settings.RedactCloudMetadata,
                    providerDisplayName: displayName);
            }

            case LlmProviderType.Anthropic:
            {
                Uri baseUri = CloudHttpHelper.NormalizeBaseUri(settings.Endpoint);
                HttpClient client = httpClient ?? new HttpClient
                {
                    BaseAddress = baseUri,
                    Timeout = TimeSpan.FromSeconds(60)
                };
                return new AnthropicProvider(
                    client,
                    settings.Model,
                    resolvedApiKey,
                    redactMetadata: settings.RedactCloudMetadata);
            }

            default:
                throw new ArgumentOutOfRangeException(
                    nameof(settings),
                    settings.ProviderType,
                    "Unsupported LLM provider type.");
        }
    }

    public static async Task<ConnectionTestResult> TestConnectionAsync(
        AppSettings settings,
        string? plaintextApiKey = null,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        var stopwatch = Stopwatch.StartNew();

        if (settings.ProviderType == LlmProviderType.Ollama)
        {
            using var statusService = httpClient is not null
                ? new OllamaSetupStatusService(httpClient, settings.Endpoint)
                : new OllamaSetupStatusService(settings.Endpoint);

            OllamaReadinessStatus status = await statusService.CheckReadinessAsync(
                settings.Model,
                settings.Endpoint,
                cancellationToken);

            stopwatch.Stop();

            if (status.IsServerReachable && status.IsModelInstalled)
            {
                return new ConnectionTestResult(
                    true,
                    $"OK · {stopwatch.ElapsedMilliseconds}ms",
                    stopwatch.ElapsedMilliseconds,
                    status.InstalledModels);
            }

            return new ConnectionTestResult(
                false,
                status.ErrorMessage ?? "Ollama is not ready.",
                stopwatch.ElapsedMilliseconds,
                status.InstalledModels);
        }

        string? resolvedApiKey = ResolveApiKey(settings, plaintextApiKey);

        Uri baseUri;
        try
        {
            baseUri = CloudHttpHelper.NormalizeBaseUri(settings.Endpoint);
        }
        catch (ArgumentException exception)
        {
            stopwatch.Stop();
            return new ConnectionTestResult(false, exception.Message, stopwatch.ElapsedMilliseconds);
        }

        if (string.IsNullOrWhiteSpace(resolvedApiKey) && !baseUri.IsLoopback)
        {
            stopwatch.Stop();
            return new ConnectionTestResult(false, "API key is required.", stopwatch.ElapsedMilliseconds);
        }

        HttpClient client = httpClient ?? new HttpClient
        {
            BaseAddress = baseUri,
            Timeout = TimeSpan.FromSeconds(15)
        };
        bool ownsClient = httpClient is null;

        try
        {
            using HttpResponseMessage response = await CloudHttpHelper.SendWithMappedErrorsAsync(
                client,
                () =>
                {
                    var request = new HttpRequestMessage(
                        HttpMethod.Get,
                        CloudHttpHelper.ResolveRelativeUri(client, "models"));

                    if (settings.ProviderType == LlmProviderType.Anthropic)
                    {
                        if (!string.IsNullOrWhiteSpace(resolvedApiKey))
                        {
                            request.Headers.Add("x-api-key", resolvedApiKey);
                        }
                        request.Headers.Add("anthropic-version", AnthropicProvider.AnthropicVersion);
                    }
                    else if (!string.IsNullOrWhiteSpace(resolvedApiKey))
                    {
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", resolvedApiKey);
                    }

                    return request;
                },
                settings.ProviderType == LlmProviderType.Anthropic ? "Anthropic" : "Provider",
                cancellationToken);

            stopwatch.Stop();
            string payload = await response.Content.ReadAsStringAsync(cancellationToken);
            IReadOnlyList<string> discoveredModels = ParseModelIds(payload);
            string summary = discoveredModels.Count > 0
                ? $"OK · {stopwatch.ElapsedMilliseconds}ms ({discoveredModels.Count} models)"
                : $"OK · {stopwatch.ElapsedMilliseconds}ms";
            return new ConnectionTestResult(true, summary, stopwatch.ElapsedMilliseconds, discoveredModels);
        }
        catch (Exception exception) when (exception is LlmConnectionException or LlmTimeoutException or LlmResponseException)
        {
            stopwatch.Stop();
            return new ConnectionTestResult(false, exception.Message, stopwatch.ElapsedMilliseconds);
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }
    }

    private static IReadOnlyList<string> ParseModelIds(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out JsonElement dataElement) ||
                dataElement.ValueKind != JsonValueKind.Array)
            {
                return [];
            }

            var models = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (JsonElement item in dataElement.EnumerateArray())
            {
                if (item.TryGetProperty("id", out JsonElement idElement) &&
                    idElement.ValueKind == JsonValueKind.String)
                {
                    string? rawId = idElement.GetString();
                    if (string.IsNullOrWhiteSpace(rawId))
                    {
                        continue;
                    }

                    string normalized = rawId.Trim();
                    if (normalized.StartsWith("models/", StringComparison.OrdinalIgnoreCase))
                    {
                        normalized = normalized["models/".Length..];
                    }

                    if (!string.IsNullOrWhiteSpace(normalized))
                    {
                        models.Add(normalized);
                    }
                }
            }

            return models.OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch
        {
            return [];
        }
    }
}
