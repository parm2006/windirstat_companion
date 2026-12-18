using System.Globalization;
using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public enum LaunchMode
{
    SingleItem,
    DriveAudit
}

public sealed record LaunchOptions(
    LaunchMode Mode,
    FileSystemItemMetadata? ItemMetadata,
    WinDirStatAuditContext? AuditContext,
    int? CursorPhysicalX,
    int? CursorPhysicalY);

public sealed class LaunchContextLoader
{
    private readonly FileSystemMetadataCollector metadataCollector = new();

    public FileSystemItemMetadata Load(IReadOnlyList<string> arguments)
    {
        LaunchOptions options = LoadLaunchOptions(arguments);
        if (options.ItemMetadata is null)
        {
            throw new InvalidDataException("Expected a single-item selection, not a drive audit.");
        }

        return options.ItemMetadata;
    }

    public LaunchOptions LoadLaunchOptions(IReadOnlyList<string> arguments)
    {
        if (arguments.Count < 2)
        {
            throw new InvalidDataException(
                "No selected file or WinDirStat context was received.");
        }

        string? contextFile = null;
        string? auditFile = null;
        string? positionalPath = null;
        int? cursorX = null;
        int? cursorY = null;

        for (int i = 1; i < arguments.Count; i++)
        {
            string arg = arguments[i];

            if (string.Equals(arg, "--context", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= arguments.Count || string.IsNullOrWhiteSpace(arguments[i + 1]))
                {
                    throw new InvalidDataException(
                        "The --context option requires a context-file path.");
                }

                contextFile = arguments[++i];
                continue;
            }

            if (string.Equals(arg, "--audit", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= arguments.Count || string.IsNullOrWhiteSpace(arguments[i + 1]))
                {
                    throw new InvalidDataException(
                        "The --audit option requires an audit-file path.");
                }

                auditFile = arguments[++i];
                continue;
            }

            if (string.Equals(arg, "--cursor", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < arguments.Count && TryParseCursor(arguments[i + 1], out int x, out int y))
                {
                    cursorX = x;
                    cursorY = y;
                    i++;
                }

                continue;
            }

            positionalPath ??= arg;
        }

        if (!string.IsNullOrWhiteSpace(auditFile))
        {
            WinDirStatAuditContext auditContext = AuditContextReader.ReadAndDelete(auditFile);
            return new LaunchOptions(
                LaunchMode.DriveAudit,
                null,
                auditContext,
                cursorX,
                cursorY);
        }

        if (!string.IsNullOrWhiteSpace(contextFile))
        {
            WinDirStatSelectionContext context = SelectionContextReader.ReadAndDelete(contextFile);
            FileSystemItemMetadata metadata = metadataCollector.Collect(context.FullPath) with
            {
                WinDirStatContext = context
            };

            return new LaunchOptions(
                LaunchMode.SingleItem,
                metadata,
                null,
                cursorX,
                cursorY);
        }

        if (string.IsNullOrWhiteSpace(positionalPath))
        {
            throw new InvalidDataException(
                "No selected file or WinDirStat context was received.");
        }

        return new LaunchOptions(
            LaunchMode.SingleItem,
            metadataCollector.Collect(positionalPath),
            null,
            cursorX,
            cursorY);
    }

    private static bool TryParseCursor(string value, out int x, out int y)
    {
        x = 0;
        y = 0;
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        string[] parts = value.Split(',', StringSplitOptions.TrimEntries);
        return parts.Length == 2 &&
               int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x) &&
               int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out y);
    }
}
