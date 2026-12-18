using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static partial class AgentToolParsingHelper
{
    public static JsonElement ParseSchemaElement(string schemaJson)
    {
        if (string.IsNullOrWhiteSpace(schemaJson))
        {
            using JsonDocument emptyDoc = JsonDocument.Parse("{\"type\":\"object\",\"properties\":{}}");
            return emptyDoc.RootElement.Clone();
        }

        using JsonDocument doc = JsonDocument.Parse(schemaJson);
        return doc.RootElement.Clone();
    }

    public static IReadOnlyList<AgentToolCall> ExtractFencedToolCalls(
        string? content,
        out string? remainingText)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            remainingText = content;
            return Array.Empty<AgentToolCall>();
        }

        var calls = new List<AgentToolCall>();
        string cleaned = ToolCallFenceRegex().Replace(content, match =>
        {
            string json = match.Groups[1].Value.Trim();
            if (TryParseToolCallObject(json, out AgentToolCall? call) && call is not null)
            {
                calls.Add(call);
                return string.Empty;
            }

            return match.Value;
        });

        remainingText = string.IsNullOrWhiteSpace(cleaned) ? null : cleaned.Trim();
        return calls;
    }

    public static bool TryParseToolCallObject(string json, out AgentToolCall? call)
    {
        call = null;
        if (string.IsNullOrWhiteSpace(json))
        {
            return false;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            string? name = null;
            if (root.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String)
            {
                name = nameEl.GetString();
            }
            else if (root.TryGetProperty("tool", out JsonElement toolEl) && toolEl.ValueKind == JsonValueKind.String)
            {
                name = toolEl.GetString();
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            string argsJson = "{}";
            if (root.TryGetProperty("arguments", out JsonElement argsEl))
            {
                argsJson = argsEl.ValueKind == JsonValueKind.String
                    ? argsEl.GetString() ?? "{}"
                    : argsEl.GetRawText();
            }
            else if (root.TryGetProperty("input", out JsonElement inputEl))
            {
                argsJson = inputEl.ValueKind == JsonValueKind.String
                    ? inputEl.GetString() ?? "{}"
                    : inputEl.GetRawText();
            }

            call = new AgentToolCall(
                Id: $"call_{Guid.NewGuid():N}"[..16],
                ToolName: name.Trim(),
                ArgumentsJson: string.IsNullOrWhiteSpace(argsJson) ? "{}" : argsJson);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public static string BuildToolInstructionsSuffix(IReadOnlyList<AgentToolDefinition> tools)
    {
        if (tools.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.AppendLine();
        sb.AppendLine("If your model backend does not support native tool calling, you may invoke a tool by outputting ONLY a fenced block:");
        sb.AppendLine("```tool_call");
        sb.AppendLine("{\"name\":\"tool_name\",\"arguments\":{}}");
        sb.AppendLine("```");
        sb.AppendLine("Available tools:");
        foreach (AgentToolDefinition tool in tools)
        {
            sb.AppendLine($"- {tool.Name}: {tool.Description} Schema: {tool.ParametersJsonSchema}");
        }

        return sb.ToString();
    }

    public static string SerializeFallbackTranscript(
        string systemPrompt,
        IReadOnlyList<AgentTurnMessage> messages,
        IReadOnlyList<AgentToolDefinition> tools)
    {
        var sb = new StringBuilder();
        sb.AppendLine("SYSTEM INSTRUCTIONS:");
        sb.AppendLine(systemPrompt);
        sb.AppendLine(BuildToolInstructionsSuffix(tools));
        sb.AppendLine();
        sb.AppendLine("CONVERSATION:");

        foreach (AgentTurnMessage msg in messages)
        {
            switch (msg.Role)
            {
                case AgentTurnRole.User:
                    sb.AppendLine($"USER: {msg.Content}");
                    break;
                case AgentTurnRole.Assistant:
                    if (!string.IsNullOrWhiteSpace(msg.Content))
                    {
                        sb.AppendLine($"ASSISTANT: {msg.Content}");
                    }
                    if (msg.ToolCalls is { Count: > 0 })
                    {
                        foreach (AgentToolCall tc in msg.ToolCalls)
                        {
                            sb.AppendLine($"ASSISTANT_TOOL_CALL {tc.ToolName}({tc.ArgumentsJson})");
                        }
                    }
                    break;
                case AgentTurnRole.Tool:
                    sb.AppendLine($"TOOL_RESULT [{msg.ToolName ?? "tool"}]: {msg.Content}");
                    break;
            }
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"```(?:tool_call|json)\s*(\{[\s\S]*?\})\s*```", RegexOptions.IgnoreCase)]
    private static partial Regex ToolCallFenceRegex();
}
