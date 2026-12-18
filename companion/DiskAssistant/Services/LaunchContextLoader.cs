using System.Globalization;
using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public enum LaunchMode
{
    SingleItem,
    DriveAudit,
    SidePanel,
    ScanSync,
    SelectSync
}

public sealed record LaunchOptions(
    LaunchMode Mode,
    FileSystemItemMetadata? ItemMetadata,
    WinDirStatAuditContext? AuditContext,
    int? CursorPhysicalX,
    int? CursorPhysicalY,
    long? OwnerHwnd = null,
    bool IsStandaloneGeneralMode = false,
    bool FocusWindow = true);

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
                IsStandaloneGeneralMode: true,
                FocusWindow: true);
        }

        string? contextFile = null;
        string? auditFile = null;
        string? scanSyncFile = null;
        string? selectSyncFile = null;
        string? positionalPath = null;
        int? cursorX = null;
        int? cursorY = null;
        long? ownerHwnd = null;
        bool isSidePanel = false;
        bool explicitFocus = false;

        for (int i = 1; i < arguments.Count; i++)
        {
            string arg = arguments[i];

            if (string.Equals(arg, "--sidepanel", StringComparison.OrdinalIgnoreCase))
            {
                isSidePanel = true;
                continue;
            }

            if (string.Equals(arg, "--focus", StringComparison.OrdinalIgnoreCase))
            {
                explicitFocus = true;
                continue;
            }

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

            if (string.Equals(arg, "--scan-sync", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= arguments.Count || string.IsNullOrWhiteSpace(arguments[i + 1]))
                {
                    throw new InvalidDataException(
                        "The --scan-sync option requires an audit-file path.");
                }

                scanSyncFile = arguments[++i];
                continue;
            }

            if (string.Equals(arg, "--select-sync", StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= arguments.Count || string.IsNullOrWhiteSpace(arguments[i + 1]))
                {
                    throw new InvalidDataException(
                        "The --select-sync option requires a context-file path.");
                }

                selectSyncFile = arguments[++i];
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

        if (!string.IsNullOrWhiteSpace(scanSyncFile))
        {
            WinDirStatAuditContext scanContext = AuditContextReader.ReadAndDelete(scanSyncFile);
            return new LaunchOptions(
                LaunchMode.ScanSync,
                null,
                scanContext,
                cursorX,
                cursorY,
                ownerHwnd,
                FocusWindow: false);
        }

        if (!string.IsNullOrWhiteSpace(selectSyncFile))
        {
            WinDirStatSelectionContext selectContext = SelectionContextReader.ReadAndDelete(selectSyncFile);
            FileSystemItemMetadata metadata = metadataCollector.Collect(selectContext.FullPath) with
            {
                WinDirStatContext = selectContext
            };

            return new LaunchOptions(
                LaunchMode.SelectSync,
                metadata,
                null,
                cursorX,
                cursorY,
                ownerHwnd,
                FocusWindow: false);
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
                ownerHwnd,
                FocusWindow: true);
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
                ownerHwnd,
                FocusWindow: true);
        }

        if (isSidePanel || string.IsNullOrWhiteSpace(positionalPath))
        {
            string targetPath = !string.IsNullOrWhiteSpace(positionalPath)
                ? positionalPath
                : (Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\");
            return new LaunchOptions(
                isSidePanel ? LaunchMode.SidePanel : LaunchMode.SingleItem,
                metadataCollector.Collect(targetPath),
                null,
                cursorX,
                cursorY,
                ownerHwnd,
                IsStandaloneGeneralMode: true,
                FocusWindow: !isSidePanel || explicitFocus);
        }

        return new LaunchOptions(
            LaunchMode.SingleItem,
            metadataCollector.Collect(positionalPath),
            null,
            cursorX,
            cursorY,
            ownerHwnd,
            FocusWindow: true);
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
