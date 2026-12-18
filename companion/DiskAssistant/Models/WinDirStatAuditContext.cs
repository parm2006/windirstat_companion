namespace DiskAssistant.Models;

public sealed record WinDirStatAuditContext
{
    public const int CurrentSchemaVersion = 1;
    public const int MaximumTopItems = 40;

    public required int SchemaVersion { get; init; }
    public required string RootPath { get; init; }
    public required string RootName { get; init; }
    public ulong TotalPhysicalSize { get; init; }
    public ulong TotalLogicalSize { get; init; }
    public ulong TotalFiles { get; init; }
    public ulong TotalFolders { get; init; }
    public IReadOnlyList<WinDirStatAuditItem> TopItems { get; init; } = [];
}

public sealed record WinDirStatAuditItem
{
    public required string FullPath { get; init; }
    public required string Name { get; init; }
    public required WinDirStatItemType ItemType { get; init; }
    public ulong PhysicalSize { get; init; }
    public ulong LogicalSize { get; init; }
    public ulong FileCount { get; init; }
    public ulong FolderCount { get; init; }
    public double AbsoluteFraction { get; init; }
}
