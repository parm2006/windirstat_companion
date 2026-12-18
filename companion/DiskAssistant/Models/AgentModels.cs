namespace DiskAssistant.Models;

public enum AgentTurnRole
{
    System,
    User,
    Assistant,
    Tool
}

public sealed record AgentToolDefinition(
    string Name,
    string Description,
    string ParametersJsonSchema,
    bool RequiresApproval,
    string RiskLabel);

public sealed record AgentToolCall(
    string Id,
    string ToolName,
    string ArgumentsJson,
    string? ExtraContentJson = null);

public sealed record AgentToolResult(
    string CallId,
    string ToolName,
    bool Success,
    string Output,
    ulong FreedBytes = 0,
    bool WasDenied = false);

public sealed record AgentTurnMessage(
    AgentTurnRole Role,
    string? Content,
    IReadOnlyList<AgentToolCall>? ToolCalls = null,
    string? ToolCallId = null,
    string? ToolName = null);

public sealed record AgentModelResponse(
    string? TextContent,
    IReadOnlyList<AgentToolCall> ToolCalls);

public sealed record AgentToolApprovalRequest(
    string CallId,
    string ToolName,
    string Title,
    string Summary,
    string CommandOrTarget,
    string RiskLabel);

public enum AgentUiEventKind
{
    StepStatus,
    ToolStarted,
    ToolCompleted,
    AssistantText
}

public sealed record AgentUiEvent(
    AgentUiEventKind Kind,
    string Message,
    AgentToolCall? ToolCall = null,
    AgentToolResult? ToolResult = null,
    long DurationMs = 0);
