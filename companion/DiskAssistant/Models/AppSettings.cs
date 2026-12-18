using System.Text.Json.Serialization;

namespace DiskAssistant.Models;

public sealed record AppSettings
{
    public const string DefaultEndpoint = "http://localhost:11434/";
    public const string DefaultModel = "qwen3:1.7b";

    public const string RecommendedModelSmall = "qwen3:0.6b";
    public const string RecommendedModelBalanced = "qwen3:1.7b";
    public const string RecommendedModelInstruct = "qwen3:4b-instruct";

    [JsonPropertyName("providerType")]
    public LlmProviderType ProviderType { get; init; } = LlmProviderType.Ollama;

    [JsonPropertyName("endpoint")]
    public string Endpoint { get; init; } = DefaultEndpoint;

    [JsonPropertyName("model")]
    public string Model { get; init; } = DefaultModel;

    [JsonPropertyName("encryptedApiKey")]
    public string? EncryptedApiKey { get; init; }

    [JsonPropertyName("cloudConsentGiven")]
    public bool CloudConsentGiven { get; init; }

    [JsonPropertyName("redactCloudMetadata")]
    public bool RedactCloudMetadata { get; init; } = true;

    [JsonPropertyName("autoRunAgentActions")]
    public bool AutoRunAgentActions { get; init; } = false;

    [JsonIgnore]
    public bool IsCloudProvider => ProviderType != LlmProviderType.Ollama;
}
