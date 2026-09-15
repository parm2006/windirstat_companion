namespace DiskAssistant.Models;

public sealed record WinDirStatChildContext
{
    public required string FullPath { get; init; }
    public required string Name { get; init; }
    public required WinDirStatItemType ItemType { get; init; }

    public ulong PhysicalSize { get; init; }
    public ulong LogicalSize { get; init; }

    public ulong FileCount { get; init; }
    public ulong FolderCount { get; init; }
    public ulong ItemCount { get; init; }

    public double ParentFraction { get; init; }
    public double AbsoluteFraction { get; init; }
}