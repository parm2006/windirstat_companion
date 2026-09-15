namespace DiskAssistant.Models;

public sealed record WinDirStatSelectionContext
{
    public const int CurrentSchemaVersion = 1;
    public const int MaximumChildren = 20;

    public required int SchemaVersion { get; init; }

    public required string FullPath { get; init; }
    public required string Name { get; init; }
    public required string Extension { get; init; }
    public required WinDirStatItemType ItemType { get; init; }

    public ulong PhysicalSize { get; init; }
    public ulong LogicalSize { get; init; }

    public ulong FileCount { get; init; }
    public ulong FolderCount { get; init; }
    public ulong ItemCount { get; init; }

    public double ParentFraction { get; init; }
    public double AbsoluteFraction { get; init; }

    public DateTime? LastChangedUtc { get; init; }
    public uint? Attributes { get; init; }
    public bool ScanComplete { get; init; }

    public int ImmediateChildCount { get; init; }

    public IReadOnlyList<WinDirStatChildContext> LargestChildren { get; init; } =
        [];
}
