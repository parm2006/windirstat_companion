using System.Diagnostics;
using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class WindowsMetadataEnricher
{
    private static readonly HashSet<string> PeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe",
        ".dll",
        ".msi",
        ".sys"
    };

    public static WindowsEnrichedFacts? TryCollect(FileSystemItemMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);

        if (metadata.IsDirectory || !PeExtensions.Contains(metadata.Extension))
        {
            return null;
        }

        try
        {
            if (!File.Exists(metadata.FullPath))
            {
                return null;
            }

            FileVersionInfo info = FileVersionInfo.GetVersionInfo(metadata.FullPath);
            string? publisher = NullIfWhiteSpace(info.CompanyName);
            string? product = NullIfWhiteSpace(info.ProductName);
            string? description = NullIfWhiteSpace(info.FileDescription);
            string? version = NullIfWhiteSpace(info.FileVersion);

            if (publisher is null && product is null && description is null && version is null)
            {
                return null;
            }

            return new WindowsEnrichedFacts(publisher, product, description, version);
        }
        catch
        {
            return null;
        }
    }

    private static string? NullIfWhiteSpace(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
