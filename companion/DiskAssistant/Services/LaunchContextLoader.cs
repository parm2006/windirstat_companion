using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class LaunchContextLoader
{
    private readonly FileSystemMetadataCollector metadataCollector = new();

    public FileSystemItemMetadata Load(IReadOnlyList<string> arguments)
    {
        if (arguments.Count < 2)
        {
            throw new InvalidDataException(
                "No selected file or WinDirStat context was received.");
        }

        if (string.Equals(
                arguments[1],
                "--context",
                StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Count < 3 ||
                string.IsNullOrWhiteSpace(arguments[2]))
            {
                throw new InvalidDataException(
                    "The --context option requires a context-file path.");
            }

            WinDirStatSelectionContext context =
                SelectionContextReader.ReadAndDelete(arguments[2]);

            FileSystemItemMetadata metadata =
                metadataCollector.Collect(context.FullPath);

            return metadata with
            {
                WinDirStatContext = context
            };
        }

        return metadataCollector.Collect(arguments[1]);
    }
}
