namespace DiskAssistant.Models;

public sealed record ProviderPreset(
    string Id,
    string DisplayName,
    LlmProviderType ProviderType,
    string DefaultBaseUrl,
    string DefaultModel,
    bool RequiresApiKey)
{
    public static IReadOnlyList<ProviderPreset> All { get; } =
    [
        new(
            "ollama",
            "Ollama (Local · Free & Offline)",
            LlmProviderType.Ollama,
            AppSettings.DefaultEndpoint,
            AppSettings.DefaultModel,
            RequiresApiKey: false),
        new(
            "gemini",
            "Google Gemini (OpenAI-Compatible)",
            LlmProviderType.OpenAiCompatible,
            "https://generativelanguage.googleapis.com/v1beta/openai/",
            "gemini-3-flash-preview",
            RequiresApiKey: true),
        new(
            "openai",
            "OpenAI (ChatGPT API)",
            LlmProviderType.OpenAiCompatible,
            "https://api.openai.com/v1/",
            "gpt-4.1-mini",
            RequiresApiKey: true),
        new(
            "anthropic",
            "Anthropic (Claude Messages API)",
            LlmProviderType.Anthropic,
            "https://api.anthropic.com/v1/",
            "claude-sonnet-4-5",
            RequiresApiKey: true),
        new(
            "groq",
            "Groq (OpenAI-Compatible)",
            LlmProviderType.OpenAiCompatible,
            "https://api.groq.com/openai/v1/",
            "llama-3.3-70b-versatile",
            RequiresApiKey: true),
        new(
            "openrouter",
            "OpenRouter (OpenAI-Compatible)",
            LlmProviderType.OpenAiCompatible,
            "https://openrouter.ai/api/v1/",
            "google/gemini-2.5-flash",
            RequiresApiKey: true),
        new(
            "custom",
            "Custom OpenAI-Compatible Endpoint",
            LlmProviderType.OpenAiCompatible,
            "https://api.example.com/v1/",
            "custom-model",
            RequiresApiKey: true)
    ];

    public static ProviderPreset? FindById(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return All.FirstOrDefault(p =>
            p.Id.Equals(id.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static string InferPresetId(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.ProviderType == LlmProviderType.Ollama)
        {
            return "ollama";
        }

        if (settings.ProviderType == LlmProviderType.Anthropic)
        {
            return "anthropic";
        }

        string endpoint = (settings.Endpoint ?? string.Empty).Trim().ToLowerInvariant();
        if (endpoint.Contains("generativelanguage.googleapis.com", StringComparison.Ordinal))
        {
            return "gemini";
        }

        if (endpoint.Contains("api.openai.com", StringComparison.Ordinal))
        {
            return "openai";
        }

        if (endpoint.Contains("api.groq.com", StringComparison.Ordinal))
        {
            return "groq";
        }

        if (endpoint.Contains("openrouter.ai", StringComparison.Ordinal))
        {
            return "openrouter";
        }

        return "custom";
    }
}
