using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class FileSystemItemClassifier
{
    private static readonly HashSet<string> ImageExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".bmp", ".gif", ".heic", ".jpeg", ".jpg", ".png", ".svg", ".webp"
        };

    private static readonly HashSet<string> VideoExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".avi", ".m4v", ".mkv", ".mov", ".mp4", ".webm", ".wmv"
        };

    private static readonly HashSet<string> AudioExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".aac", ".flac", ".m4a", ".mp3", ".ogg", ".wav", ".wma"
        };

    private static readonly HashSet<string> DocumentExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".csv", ".doc", ".docx", ".md", ".odt", ".pdf", ".ppt", ".pptx",
            ".rtf", ".txt", ".xls", ".xlsx"
        };

    private static readonly HashSet<string> ExecutableExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".bat", ".cmd", ".com", ".dll", ".exe", ".msi", ".ps1", ".sys"
        };

    private static readonly HashSet<string> ArchiveExtensions =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ".7z", ".cab", ".gz", ".rar", ".tar", ".zip"
        };

    private static readonly HashSet<string> UserContentDirectories =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "Desktop", "Documents", "Downloads", "MyDocs", "MyDownloads",
            "Music", "Pictures", "Videos"
        };

    public static ItemClassification Classify(string path, bool isDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        if (isDirectory)
        {
            return new ItemClassification(FileContentKind.Unknown, false);
        }

        string fullPath = Path.GetFullPath(path);
        FileContentKind contentKind = ClassifyExtension(Path.GetExtension(fullPath));

        bool protectedLocation =
            IsInsideDirectory(fullPath,
                Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ||
            IsInsideDirectory(fullPath,
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)) ||
            IsInsideDirectory(fullPath,
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));

        bool userContentType = contentKind is
            FileContentKind.Image or
            FileContentKind.Video or
            FileContentKind.Audio or
            FileContentKind.Document;

        bool likelyUserContent =
            !protectedLocation &&
            userContentType &&
            ContainsUserContentDirectory(fullPath);

        return new ItemClassification(contentKind, likelyUserContent);
    }

    private static FileContentKind ClassifyExtension(string extension)
    {
        if (ImageExtensions.Contains(extension)) return FileContentKind.Image;
        if (VideoExtensions.Contains(extension)) return FileContentKind.Video;
        if (AudioExtensions.Contains(extension)) return FileContentKind.Audio;
        if (DocumentExtensions.Contains(extension)) return FileContentKind.Document;
        if (ExecutableExtensions.Contains(extension)) return FileContentKind.Executable;
        if (ArchiveExtensions.Contains(extension)) return FileContentKind.Archive;
        return string.IsNullOrEmpty(extension)
            ? FileContentKind.Unknown
            : FileContentKind.Other;
    }

    private static bool ContainsUserContentDirectory(string path)
    {
        string? directory = Path.GetDirectoryName(path);
        if (directory is null)
        {
            return false;
        }

        return directory
            .Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(UserContentDirectories.Contains);
    }

    private static bool IsInsideDirectory(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        string normalizedDirectory = Path.TrimEndingDirectorySeparator(
            Path.GetFullPath(directory));
        string directoryWithSeparator =
            normalizedDirectory + Path.DirectorySeparatorChar;

        return path.Equals(normalizedDirectory, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(directoryWithSeparator, StringComparison.OrdinalIgnoreCase);
    }
}
