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
    int? CursorPhysicalY,
    long? OwnerHwnd = null,
    bool IsStandaloneGeneralMode = false);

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
            string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            return new LaunchOptions(
                LaunchMode.SingleItem,
                metadataCollector.Collect(systemRoot),
                null,
                null,
                null,
                null,
                IsStandaloneGeneralMode: true);
        }

        string? contextFile = null;
        string? auditFile = null;
        string? positionalPath = null;
        int? cursorX = null;
        int? cursorY = null;
        long? ownerHwnd = null;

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

            if (string.Equals(arg, "--owner-hwnd", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < arguments.Count &&
                    long.TryParse(arguments[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long hwndValue) &&
                    hwndValue > 0)
                {
                    ownerHwnd = hwndValue;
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
                cursorY,
                ownerHwnd);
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
                cursorY,
                ownerHwnd);
        }

        if (string.IsNullOrWhiteSpace(positionalPath))
        {
            string systemRoot = Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\";
            return new LaunchOptions(
                LaunchMode.SingleItem,
                metadataCollector.Collect(systemRoot),
                null,
                cursorX,
                cursorY,
                ownerHwnd,
                IsStandaloneGeneralMode: true);
        }

        return new LaunchOptions(
            LaunchMode.SingleItem,
            metadataCollector.Collect(positionalPath),
            null,
            cursorX,
            cursorY,
            ownerHwnd);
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
