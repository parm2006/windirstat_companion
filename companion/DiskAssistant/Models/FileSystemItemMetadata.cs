using System.IO;

namespace DiskAssistant.Models;

public sealed record FileSystemItemMetadata(
    string FullPath,
    string Name,
    string Extension,
    bool IsDirectory,
    long? LogicalSize,
    FileAttributes Attributes,
    DateTime CreatedUtc,
    DateTime LastModifiedUtc,
    CloudFileState CloudState,
    FileContentKind ContentKind = FileContentKind.Unknown,
    bool IsLikelyUserContent = false,
    WinDirStatSelectionContext? WinDirStatContext = null);
