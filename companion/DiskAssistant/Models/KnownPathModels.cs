namespace DiskAssistant.Models;

public enum SafeActionKind
{
    None,
    OpenInExplorer,
    OpenInstalledApps,
    CopyCommand
}

public sealed record SafeActionDescriptor(
    SafeActionKind Kind,
    string Label,
    string TargetOrCommand);

public sealed record KnownPathMatch(
    string Id,
    string DisplayName,
    string Category,
    string SourceLabel,
    string Summary,
    string Purpose,
    string Importance,
    DeletionLevel Level,
    DeletionConclusion Conclusion,
    DeletionTarget Target,
    string GuidanceExplanation,
    string RecommendedAction,
    SafeActionDescriptor SafeAction,
    bool BypassLlm = true);

public sealed record WindowsEnrichedFacts(
    string? Publisher,
    string? ProductName,
    string? FileDescription,
    string? FileVersion);
