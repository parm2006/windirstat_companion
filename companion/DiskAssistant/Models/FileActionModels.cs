namespace DiskAssistant.Models;

public enum FileActionKind
{
    MoveToRecycleBin,
    ClearFolderContents,
    RunVerifiedCommand,
    OpenInExplorer,
    OpenInstalledApps
}

public sealed record VerifiedCleanupCommand(
    string Id,
    string DisplayName,
    string FileName,
    string Arguments,
    string DisplayCommand,
    bool RequiresElevation);

public sealed record ProposedFileAction(
    string Id,
    FileActionKind Kind,
    string Title,
    string Description,
    string TargetPathOrCommandId,
    ulong? EstimatedBytes,
    bool IsUndoableViaRecycleBin);

public sealed record FileActionExecutionResult(
    bool Success,
    string Summary,
    ulong FreedBytes,
    int ItemsProcessed,
    int ItemsSkipped,
    string? CommandOutput = null);

public sealed record ChildInspectionEntry(
    string Name,
    string FullPath,
    bool IsDirectory,
    long SizeBytes,
    DateTime LastModifiedUtc);
