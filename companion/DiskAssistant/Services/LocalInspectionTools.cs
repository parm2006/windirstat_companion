using System.Globalization;
using System.IO;
using System.Text;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class LocalInspectionTools
{
    private const int MaxScannedEntries = 5000;

    public static IReadOnlyList<ChildInspectionEntry> ListImmediateChildren(
        string directoryPath,
        int limit = 15)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return Array.Empty<ChildInspectionEntry>();
        }

        try
        {
            var directoryInfo = new DirectoryInfo(directoryPath);
            var options = new EnumerationOptions { IgnoreInaccessible = true };

            return directoryInfo
                .EnumerateFileSystemInfos("*", options)
                .Take(MaxScannedEntries)
                .Select(entry =>
                {
                    bool isDirectory = entry is DirectoryInfo;
                    long sizeBytes = isDirectory ? 0L : GetFileLengthSafe((FileInfo)entry);
                    return new ChildInspectionEntry(
                        Name: entry.Name,
                        FullPath: entry.FullName,
                        IsDirectory: isDirectory,
                        SizeBytes: sizeBytes,
                        LastModifiedUtc: GetLastWriteTimeUtcSafe(entry));
                })
                .OrderByDescending(item => item.SizeBytes)
                .ThenByDescending(item => item.LastModifiedUtc)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToList();
        }
        catch
        {
            return Array.Empty<ChildInspectionEntry>();
        }
    }

    public static IReadOnlyList<ChildInspectionEntry> FindStaleImmediateFiles(
        string directoryPath,
        int olderThanDays = 90,
        int limit = 15)
    {
        if (limit <= 0 || string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return Array.Empty<ChildInspectionEntry>();
        }

        DateTime cutoffUtc = DateTime.UtcNow.AddDays(-Math.Max(0, olderThanDays));

        try
        {
            var directoryInfo = new DirectoryInfo(directoryPath);
            var options = new EnumerationOptions { IgnoreInaccessible = true };

            return directoryInfo
                .EnumerateFiles("*", options)
                .Take(MaxScannedEntries)
                .Select(file => new ChildInspectionEntry(
                    Name: file.Name,
                    FullPath: file.FullName,
                    IsDirectory: false,
                    SizeBytes: GetFileLengthSafe(file),
                    LastModifiedUtc: GetLastWriteTimeUtcSafe(file)))
                .Where(item => item.LastModifiedUtc <= cutoffUtc)
                .OrderByDescending(item => item.SizeBytes)
                .ThenBy(item => item.LastModifiedUtc)
                .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToList();
        }
        catch
        {
            return Array.Empty<ChildInspectionEntry>();
        }
    }

    public static string FormatChildrenSummary(string directoryPath, int limit = 10)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return $"Directory does not exist: {directoryPath}";
        }

        IReadOnlyList<ChildInspectionEntry> children = ListImmediateChildren(directoryPath, limit);
        if (children.Count == 0)
        {
            return $"No immediate children found in \"{directoryPath}\".";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Immediate children in \"{directoryPath}\" (showing {children.Count}):");
        foreach (ChildInspectionEntry child in children)
        {
            string typeOrSize = child.IsDirectory ? "[DIR]" : FormatBytes(child.SizeBytes);
            sb.AppendLine($"- {child.Name} ({typeOrSize}, modified {child.LastModifiedUtc:yyyy-MM-dd} UTC)");
        }

        return sb.ToString().TrimEnd();
    }

    private static long GetFileLengthSafe(FileInfo file)
    {
        try
        {
            return Math.Max(0L, file.Length);
        }
        catch
        {
            return 0L;
        }
    }

    private static DateTime GetLastWriteTimeUtcSafe(FileSystemInfo entry)
    {
        try
        {
            return entry.LastWriteTimeUtc;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0L, bytes);
        int unitIndex = 0;

        while (value >= 1024.0 && unitIndex < units.Length - 1)
        {
            value /= 1024.0;
            unitIndex++;
        }

        return unitIndex == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:0} {1}", value, units[unitIndex])
            : string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", value, units[unitIndex]);
    }
}
