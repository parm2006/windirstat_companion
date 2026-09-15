using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class FileSystemMetadataCollector
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;
    private const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    public FileSystemItemMetadata Collect(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        bool isFile = File.Exists(path);
        bool isDirectory = Directory.Exists(path);
        if (!isFile && !isDirectory)
        {
            throw new FileNotFoundException(
                "The selected file or folder no longer exists.", path);
        }

        FileSystemInfo item = isDirectory
            ? new DirectoryInfo(path)
            : new FileInfo(path);
        item.Refresh();

        FileAttributes attributes = item.Attributes;
        ItemClassification classification =
            FileSystemItemClassifier.Classify(item.FullName, isDirectory);

        return new FileSystemItemMetadata(
            item.FullName,
            item.Name,
            isFile ? item.Extension : string.Empty,
            isDirectory,
            isFile ? ((FileInfo)item).Length : null,
            attributes,
            item.CreationTimeUtc,
            item.LastWriteTimeUtc,
            DetermineCloudState(attributes),
            classification.ContentKind,
            classification.IsLikelyUserContent);
    }

    private static CloudFileState DetermineCloudState(FileAttributes attributes)
    {
        if (attributes.HasFlag(RecallOnDataAccess))
            return CloudFileState.RecallOnDataAccess;
        if (attributes.HasFlag(RecallOnOpen))
            return CloudFileState.RecallOnOpen;
        if (attributes.HasFlag(FileAttributes.Offline))
            return CloudFileState.Offline;
        return CloudFileState.Local;
    }
}
