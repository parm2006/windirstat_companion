using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class SafeFileActionExecutor
{
    private const uint FO_DELETE = 0x0003;
    private const ushort FOF_SILENT = 0x0004;
    private const ushort FOF_NOCONFIRMATION = 0x0010;
    private const ushort FOF_ALLOWUNDO = 0x0040;
    private const ushort FOF_NOERRORUI = 0x0400;

    private const int MaxByteEstimateFiles = 5000;
    private const int MaxCommandOutputChars = 4096;
    private const int MaxPowerShellOutputChars = 12288;
    private const int MaxReparseDepth = 16;
    private static readonly TimeSpan CliCommandTimeout = TimeSpan.FromSeconds(120);

    private static readonly Regex[] CatastrophicCommandPatterns =
    [
        new(@"\b(?:Format-Volume|Clear-Disk|Initialize-Disk|Remove-Partition|diskpart)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bbcdedit\b[^\r\n]*\/delete", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bcipher\s+\/w\s*:\s*[A-Za-z]:\\", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\b(?:Remove-Item|ri|rm|rmdir|rd|del|erase)\b[^\r\n]*?[""']?[A-Za-z]:[\\/](?:(?:Windows|Program Files(?: \(x86\))?|System32)(?:[\\/""'\s*;)]|$)|Users[\\/]?(?:[""'\s*;)]|$)|[""'\s*;)]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bformat\s+[A-Za-z]:", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new(@"\bvssadmin\s+delete\s+shadows\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)
    ];

    private static readonly HashSet<string> RootProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "hiberfil.sys",
        "pagefile.sys",
        "swapfile.sys",
        "bootmgr",
        "bootnxt",
        "bootsect.bak",
        "ntldr",
        "ntdetect.com",
        "boot.ini",
        "dumpstack.log.tmp"
    };

    private static readonly HashSet<string> DriveTopLevelProtectedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows",
        "Program Files",
        "Program Files (x86)",
        "Boot",
        "EFI",
        "Recovery",
        "System Volume Information"
    };

    private static readonly HashSet<string> SharedUserProfileFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Default",
        "Default User",
        "All Users",
        "Public"
    };

    private static readonly HashSet<string> ProtectedAppDataRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "Local",
        "Roaming",
        "LocalLow"
    };

    private static readonly HashSet<string> UserRootProtectedHiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ntuser.dat",
        "ntuser.dat.log1",
        "ntuser.dat.log2"
    };

    private static readonly HashSet<string> UserClassHiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "usrclass.dat",
        "usrclass.dat.log1",
        "usrclass.dat.log2"
    };

    private static readonly HashSet<string> RoamingProtectedMicrosoftStores = new(StringComparer.OrdinalIgnoreCase)
    {
        "Protect",
        "Credentials",
        "SystemCertificates"
    };

    private static readonly HashSet<string> LocalProtectedMicrosoftStores = new(StringComparer.OrdinalIgnoreCase)
    {
        "Credentials",
        "Vault"
    };

    public static IReadOnlyDictionary<string, VerifiedCleanupCommand> VerifiedCommands { get; } =
        new Dictionary<string, VerifiedCleanupCommand>(StringComparer.OrdinalIgnoreCase)
        {
            ["dism-component-cleanup"] = new VerifiedCleanupCommand(
                Id: "dism-component-cleanup",
                DisplayName: "Windows Component Store Cleanup (DISM)",
                FileName: "Dism.exe",
                Arguments: "/Online /Cleanup-Image /StartComponentCleanup",
                DisplayCommand: "Dism.exe /Online /Cleanup-Image /StartComponentCleanup",
                RequiresElevation: true),
            ["docker-system-prune"] = new VerifiedCleanupCommand(
                Id: "docker-system-prune",
                DisplayName: "Docker System Prune",
                FileName: "docker",
                Arguments: "system prune -f",
                DisplayCommand: "docker system prune -f",
                RequiresElevation: false),
            ["npm-cache-clean"] = new VerifiedCleanupCommand(
                Id: "npm-cache-clean",
                DisplayName: "npm Cache Clean",
                FileName: "cmd.exe",
                Arguments: "/c npm cache clean --force",
                DisplayCommand: "npm cache clean --force",
                RequiresElevation: false),
            ["nuget-locals-clear"] = new VerifiedCleanupCommand(
                Id: "nuget-locals-clear",
                DisplayName: "NuGet Local Cache Clear",
                FileName: "dotnet",
                Arguments: "nuget locals all --clear",
                DisplayCommand: "dotnet nuget locals all --clear",
                RequiresElevation: false),
            ["pip-cache-purge"] = new VerifiedCleanupCommand(
                Id: "pip-cache-purge",
                DisplayName: "pip Cache Purge",
                FileName: "cmd.exe",
                Arguments: "/c pip cache purge",
                DisplayCommand: "pip cache purge",
                RequiresElevation: false),
            ["uv-cache-clean"] = new VerifiedCleanupCommand(
                Id: "uv-cache-clean",
                DisplayName: "uv Cache Clean",
                FileName: "uv",
                Arguments: "cache clean",
                DisplayCommand: "uv cache clean",
                RequiresElevation: false),
            ["disk-cleanup"] = new VerifiedCleanupCommand(
                Id: "disk-cleanup",
                DisplayName: "Windows Disk Cleanup",
                FileName: "cleanmgr.exe",
                Arguments: string.Empty,
                DisplayCommand: "cleanmgr.exe",
                RequiresElevation: false)
        };

    public static bool IsProtectedPath(string? path)
    {
        if (IsLexicallyProtectedPath(path, out string normalized))
        {
            return true;
        }

        return ResolvesToProtectedPath(normalized);
    }

    private static bool IsLexicallyProtectedPath(string? path, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string trimmed = path.Trim();
        // Reject relative/drive-relative/root-relative paths whose target depends on process CWD.
        if (!Path.IsPathFullyQualified(trimmed))
        {
            return true;
        }

        if (trimmed.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith(@"//?/UNC/", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            trimmed.Length >= 7 &&
            char.IsAsciiLetter(trimmed[4]) &&
            trimmed[5] == ':' &&
            trimmed[6] == '\\')
        {
            trimmed = trimmed[4..];
        }

        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
            trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch
        {
            return true;
        }

        if (full.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return true;
        }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root))
        {
            return true;
        }

        normalized = TrimTrailingSeparators(full);
        string normalizedRoot = TrimTrailingSeparators(root);

        if (string.Equals(full, root, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(normalized, normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string[] segments = normalized.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment => string.Equals(segment, "$Recycle.Bin", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (segments.Length >= 2)
        {
            string topLevel = segments[1];
            if (topLevel.StartsWith('$') || DriveTopLevelProtectedDirectories.Contains(topLevel))
            {
                return true;
            }

            if (string.Equals(topLevel, "ProgramData", StringComparison.OrdinalIgnoreCase) &&
                IsProtectedProgramDataPath(segments))
            {
                return true;
            }

            if (string.Equals(topLevel, "Users", StringComparison.OrdinalIgnoreCase) &&
                IsProtectedUserPath(segments))
            {
                return true;
            }
        }

        string? parent = Path.GetDirectoryName(normalized);
        if (parent is not null &&
            string.Equals(TrimTrailingSeparators(parent), normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            string fileName = Path.GetFileName(normalized);
            if (RootProtectedFileNames.Contains(fileName))
            {
                return true;
            }
        }

        foreach (string protectedRoot in GetProtectedSystemDirectories())
        {
            if (IsEqualOrSubPath(normalized, protectedRoot))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ResolvesToProtectedPath(string normalized)
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { normalized };
        string current = normalized;

        for (int depth = 0; depth < MaxReparseDepth; depth++)
        {
            string? redirected = TryResolveFirstReparseSegment(current, out bool failedClosed);
            if (failedClosed)
            {
                return true;
            }

            if (redirected is null)
            {
                return false;
            }

            if (IsLexicallyProtectedPath(redirected, out string nextNormalized))
            {
                return true;
            }

            if (!visited.Add(nextNormalized))
            {
                return true;
            }

            current = nextNormalized;
        }

        return true;
    }

    private static string? TryResolveFirstReparseSegment(string normalized, out bool failedClosed)
    {
        failedClosed = false;

        string? root = Path.GetPathRoot(normalized);
        if (string.IsNullOrWhiteSpace(root))
        {
            failedClosed = true;
            return null;
        }

        string[] segments = normalized.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        string prefix = root;
        for (int i = 1; i < segments.Length; i++)
        {
            prefix = Path.Combine(prefix, segments[i]);

            FileAttributes attrs;
            try
            {
                attrs = new FileInfo(prefix).Attributes;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }
            catch
            {
                failedClosed = true;
                return null;
            }

            if (attrs == (FileAttributes)(-1))
            {
                return null;
            }

            if (!attrs.HasFlag(FileAttributes.ReparsePoint))
            {
                continue;
            }

            FileSystemInfo? target;
            try
            {
                FileSystemInfo entry = attrs.HasFlag(FileAttributes.Directory)
                    ? new DirectoryInfo(prefix)
                    : new FileInfo(prefix);
                target = entry.ResolveLinkTarget(returnFinalTarget: false);
            }
            catch
            {
                failedClosed = true;
                return null;
            }

            if (target is null)
            {
                // Ignore non-redirecting reparse points such as cloud placeholders.
                continue;
            }

            string targetPath = target.FullName;
            if (i == segments.Length - 1)
            {
                return targetPath;
            }

            string[] remaining = new string[segments.Length - i];
            remaining[0] = targetPath;
            Array.Copy(segments, i + 1, remaining, 1, segments.Length - i - 1);
            return Path.Combine(remaining);
        }

        return null;
    }

    private static bool IsProtectedProgramDataPath(string[] segments) =>
        segments.Length == 2 ||
        string.Equals(segments[2], "Microsoft", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(segments[2], "Package Cache", StringComparison.OrdinalIgnoreCase);

    private static bool IsProtectedUserPath(string[] segments)
    {
        // X:\Users or X:\Users\<profile>
        if (segments.Length <= 3)
        {
            return true;
        }

        if (SharedUserProfileFolders.Contains(segments[2]))
        {
            return true;
        }

        string child = segments[3];
        if (segments.Length == 4 && UserRootProtectedHiveNames.Contains(child))
        {
            return true;
        }

        if (string.Equals(child, ".ssh", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!string.Equals(child, "AppData", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Protect exact AppData and Local/Roaming/LocalLow roots without blocking caches underneath them.
        if (segments.Length == 4)
        {
            return true;
        }

        string scope = segments[4];
        if (segments.Length == 5)
        {
            return ProtectedAppDataRoots.Contains(scope);
        }

        if (segments.Length < 7 || !string.Equals(segments[5], "Microsoft", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string microsoftChild = segments[6];
        if (string.Equals(scope, "Roaming", StringComparison.OrdinalIgnoreCase))
        {
            return RoamingProtectedMicrosoftStores.Contains(microsoftChild);
        }

        if (string.Equals(scope, "Local", StringComparison.OrdinalIgnoreCase))
        {
            if (LocalProtectedMicrosoftStores.Contains(microsoftChild))
            {
                return true;
            }

            return segments.Length == 8 &&
                string.Equals(microsoftChild, "Windows", StringComparison.OrdinalIgnoreCase) &&
                UserClassHiveNames.Contains(segments[7]);
        }

        return false;
    }

    public static bool IsCatastrophicCommand(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return true;
        }

        string trimmed = command.Trim();
        foreach (Regex pattern in CatastrophicCommandPatterns)
        {
            if (pattern.IsMatch(trimmed))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task<FileActionExecutionResult> MoveOrRenameAsync(
        string sourcePath,
        string destinationPath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (IsProtectedPath(sourcePath))
        {
            return new FileActionExecutionResult(false, $"Refused to move protected path: {sourcePath}", 0, 0, 1);
        }

        if (string.IsNullOrWhiteSpace(destinationPath) || IsProtectedPath(destinationPath))
        {
            return new FileActionExecutionResult(false, $"Refused protected or empty destination path: {destinationPath}", 0, 0, 1);
        }

        string fullSource;
        string fullDest;
        try
        {
            fullSource = TrimTrailingSeparators(Path.GetFullPath(sourcePath.Trim()));
            fullDest = TrimTrailingSeparators(Path.GetFullPath(destinationPath.Trim()));
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Invalid path: {ex.Message}", 0, 0, 1);
        }

        if (string.Equals(fullSource, fullDest, StringComparison.OrdinalIgnoreCase))
        {
            return new FileActionExecutionResult(false, "Source and destination paths are identical.", 0, 0, 1);
        }

        if (!File.Exists(fullSource) && !Directory.Exists(fullSource))
        {
            return new FileActionExecutionResult(false, $"Source does not exist: {fullSource}", 0, 0, 1);
        }

        if (File.Exists(fullDest) || Directory.Exists(fullDest))
        {
            return new FileActionExecutionResult(false, $"Destination already exists: {fullDest}", 0, 0, 1);
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string? destParent = Path.GetDirectoryName(fullDest);
                if (!string.IsNullOrWhiteSpace(destParent) && !Directory.Exists(destParent))
                {
                    Directory.CreateDirectory(destParent);
                }

                if (File.Exists(fullSource))
                {
                    File.Move(fullSource, fullDest);
                }
                else
                {
                    try
                    {
                        Directory.Move(fullSource, fullDest);
                    }
                    catch (IOException)
                    {
                        // Cross-volume directory move fallback: copy then recycle original.
                        CopyDirectoryRecursive(fullSource, fullDest, ct);
                        (bool recycled, int err, _) = TryMoveSingleToRecycleBin(fullSource);
                        if (!recycled)
                        {
                            return new FileActionExecutionResult(
                                true,
                                $"Copied \"{fullSource}\" to \"{fullDest}\" across volumes, but failed to move original to Recycle Bin (error 0x{err:X}).",
                                0,
                                1,
                                0);
                        }
                    }
                }

                return new FileActionExecutionResult(true, $"Moved \"{fullSource}\" to \"{fullDest}\".", 0, 1, 0);
            }
            catch (Exception ex)
            {
                return new FileActionExecutionResult(false, $"Move failed: {ex.Message}", 0, 0, 1);
            }
        }, ct).ConfigureAwait(false);
    }

    public static async Task<FileActionExecutionResult> CompressToZipAsync(
        string sourcePath,
        string? zipPath,
        bool recycleOriginal = false,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (IsProtectedPath(sourcePath))
        {
            return new FileActionExecutionResult(false, $"Refused to compress protected path: {sourcePath}", 0, 0, 1);
        }

        string fullSource;
        string fullZip;
        try
        {
            fullSource = TrimTrailingSeparators(Path.GetFullPath(sourcePath.Trim()));
            fullZip = string.IsNullOrWhiteSpace(zipPath)
                ? fullSource + ".zip"
                : Path.GetFullPath(zipPath.Trim());
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Invalid path: {ex.Message}", 0, 0, 1);
        }

        if (IsProtectedPath(fullZip))
        {
            return new FileActionExecutionResult(false, $"Refused protected zip destination: {fullZip}", 0, 0, 1);
        }

        bool isFile = File.Exists(fullSource);
        bool isDir = Directory.Exists(fullSource);
        if (!isFile && !isDir)
        {
            return new FileActionExecutionResult(false, $"Source does not exist: {fullSource}", 0, 0, 1);
        }

        if (File.Exists(fullZip))
        {
            return new FileActionExecutionResult(false, $"Archive already exists: {fullZip}", 0, 0, 1);
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string? zipParent = Path.GetDirectoryName(fullZip);
                if (!string.IsNullOrWhiteSpace(zipParent) && !Directory.Exists(zipParent))
                {
                    Directory.CreateDirectory(zipParent);
                }

                ulong sourceBytes = EstimatePathBytes(fullSource, MaxByteEstimateFiles, ct);
                if (isDir)
                {
                    ZipFile.CreateFromDirectory(fullSource, fullZip, CompressionLevel.Optimal, includeBaseDirectory: false);
                }
                else
                {
                    using ZipArchive archive = ZipFile.Open(fullZip, ZipArchiveMode.Create);
                    archive.CreateEntryFromFile(fullSource, Path.GetFileName(fullSource), CompressionLevel.Optimal);
                }

                var zipInfo = new FileInfo(fullZip);
                if (!zipInfo.Exists || zipInfo.Length <= 0)
                {
                    return new FileActionExecutionResult(false, "Archive creation did not produce a valid non-empty zip file.", 0, 0, 1);
                }

                ulong freedBytes = 0;
                string suffix = string.Empty;
                if (recycleOriginal)
                {
                    (bool recycled, int err, _) = TryMoveSingleToRecycleBin(fullSource);
                    if (recycled)
                    {
                        freedBytes = sourceBytes > (ulong)zipInfo.Length ? sourceBytes - (ulong)zipInfo.Length : 0;
                        suffix = " Original moved to Recycle Bin.";
                    }
                    else
                    {
                        suffix = $" Warning: original could not be moved to Recycle Bin (error 0x{err:X}).";
                    }
                }

                return new FileActionExecutionResult(
                    true,
                    $"Created archive \"{fullZip}\" ({zipInfo.Length:N0} bytes).{suffix}",
                    freedBytes,
                    1,
                    0);
            }
            catch (Exception ex)
            {
                return new FileActionExecutionResult(false, $"Compression failed: {ex.Message}", 0, 0, 1);
            }
        }, ct).ConfigureAwait(false);
    }

    public static FileActionExecutionResult CreateDirectorySafe(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || IsProtectedPath(path))
        {
            return new FileActionExecutionResult(false, $"Refused to create protected or empty directory: {path}", 0, 0, 1);
        }

        try
        {
            string fullPath = Path.GetFullPath(path.Trim());
            if (Directory.Exists(fullPath))
            {
                return new FileActionExecutionResult(true, $"Directory already exists: {fullPath}", 0, 0, 0);
            }

            Directory.CreateDirectory(fullPath);
            return new FileActionExecutionResult(true, $"Created directory \"{fullPath}\".", 0, 1, 0);
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Create directory failed: {ex.Message}", 0, 0, 1);
        }
    }

    public static async Task<FileActionExecutionResult> RunPowerShellAsync(
        string command,
        string? workingDirectory = null,
        bool elevated = false,
        int timeoutSeconds = 120,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(command))
        {
            return new FileActionExecutionResult(false, "PowerShell command cannot be empty.", 0, 0, 1);
        }

        if (IsCatastrophicCommand(command))
        {
            return new FileActionExecutionResult(
                false,
                "Blocked catastrophic command (destructive OS/disk wipe patterns are never permitted).",
                0,
                0,
                1);
        }

        int clampedTimeout = Math.Clamp(timeoutSeconds, 5, 300);
        string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
        string args = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}";

        string? validWorkingDir = !string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory)
            ? Path.GetFullPath(workingDirectory)
            : null;

        if (elevated)
        {
            try
            {
                var elevatedInfo = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = args,
                    UseShellExecute = true,
                    Verb = "runas",
                    WorkingDirectory = validWorkingDir ?? Environment.SystemDirectory
                };
                using Process? elevatedProc = Process.Start(elevatedInfo);
                if (elevatedProc is null)
                {
                    return new FileActionExecutionResult(false, "Failed to start elevated PowerShell.", 0, 0, 1);
                }

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedTimeout));
                await elevatedProc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                bool ok = elevatedProc.ExitCode == 0;
                return new FileActionExecutionResult(
                    ok,
                    ok ? "Elevated PowerShell command completed (exit 0)." : $"Elevated PowerShell exited with code {elevatedProc.ExitCode}.",
                    0,
                    ok ? 1 : 0,
                    0);
            }
            catch (Win32Exception ex)
            {
                return new FileActionExecutionResult(false, $"Elevated PowerShell canceled or failed: {ex.Message}", 0, 0, 1);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new FileActionExecutionResult(false, $"Elevated PowerShell timed out after {clampedTimeout}s.", 0, 0, 1);
            }
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        if (validWorkingDir is not null)
        {
            startInfo.WorkingDirectory = validWorkingDir;
        }

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Could not start PowerShell: {ex.Message}", 0, 0, 1);
        }

        if (process is null)
        {
            return new FileActionExecutionResult(false, "Failed to start PowerShell.", 0, 0, 1);
        }

        using (process)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(clampedTimeout));

            Task<string> stdoutTask = ReadCappedStreamAsync(process.StandardOutput, MaxPowerShellOutputChars, timeoutCts.Token);
            Task<string> stderrTask = ReadCappedStreamAsync(process.StandardError, MaxPowerShellOutputChars, timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKillProcessTree(process);
                string? partial = CombineAndCapOutput(
                    stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty,
                    stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty,
                    MaxPowerShellOutputChars);
                return new FileActionExecutionResult(
                    false,
                    $"PowerShell command timed out after {clampedTimeout} seconds.",
                    0,
                    0,
                    1,
                    partial);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }

            string? combined = CombineAndCapOutput(stdoutTask.Result, stderrTask.Result, MaxPowerShellOutputChars);
            bool success = process.ExitCode == 0;
            return new FileActionExecutionResult(
                success,
                success ? "PowerShell command succeeded (exit 0)." : $"PowerShell exited with code {process.ExitCode}.",
                0,
                success ? 1 : 0,
                success ? 0 : 1,
                combined);
        }
    }

    public static (ulong SizeBytes, ulong ItemCount) QueryRecycleBin(string? rootPath = null)
    {
        var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
        int hr = SHQueryRecycleBin(rootPath, ref info);
        if (hr != 0)
        {
            return (0, 0);
        }

        return ((ulong)Math.Max(0L, info.i64Size), (ulong)Math.Max(0L, info.i64NumItems));
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir, CancellationToken ct)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: false);
        }

        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            ct.ThrowIfCancellationRequested();
            var dirInfo = new DirectoryInfo(subDir);
            if (!dirInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                CopyDirectoryRecursive(subDir, Path.Combine(destDir, dirInfo.Name), ct);
            }
        }
    }

    public static Task<FileActionExecutionResult> ExecuteAsync(
        ProposedFileAction action,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        ct.ThrowIfCancellationRequested();

        return action.Kind switch
        {
            FileActionKind.OpenInExplorer => Task.FromResult(OpenInExplorer(action.TargetPathOrCommandId)),
            FileActionKind.OpenInstalledApps => Task.FromResult(OpenInstalledApps(action.TargetPathOrCommandId)),
            FileActionKind.MoveToRecycleBin => MoveToRecycleBinAsync(action.TargetPathOrCommandId, ct),
            FileActionKind.ClearFolderContents => ClearFolderContentsAsync(action.TargetPathOrCommandId, ct),
            FileActionKind.RunVerifiedCommand => RunVerifiedCommandAsync(action.TargetPathOrCommandId, ct),
            _ => Task.FromResult(new FileActionExecutionResult(
                Success: false,
                Summary: $"Unsupported file action kind: {action.Kind}.",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0))
        };
    }

    public static async Task<FileActionExecutionResult> MoveToRecycleBinAsync(
        string path,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (IsProtectedPath(path))
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Refused to move protected path to the Recycle Bin: {path}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 1);
        }

        string fullPath = TrimTrailingSeparators(Path.GetFullPath(path.Trim()));
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Item no longer exists: {fullPath}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 1);
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            ulong estimatedBytes = EstimatePathBytes(fullPath, MaxByteEstimateFiles, ct);
            (bool ok, int errorCode, bool aborted) = TryMoveSingleToRecycleBin(fullPath);
            if (!ok)
            {
                return new FileActionExecutionResult(
                    Success: false,
                    Summary: $"Could not move \"{fullPath}\" to the Recycle Bin (error 0x{errorCode:X}, aborted={aborted}).",
                    FreedBytes: 0,
                    ItemsProcessed: 0,
                    ItemsSkipped: 1);
            }

            return new FileActionExecutionResult(
                Success: true,
                Summary: $"Moved \"{Path.GetFileName(fullPath)}\" to the Recycle Bin.",
                FreedBytes: estimatedBytes,
                ItemsProcessed: 1,
                ItemsSkipped: 0);
        }, ct).ConfigureAwait(false);
    }

    public static async Task<FileActionExecutionResult> ClearFolderContentsAsync(
        string folderPath,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (IsProtectedPath(folderPath))
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Refused to clear contents of protected path: {folderPath}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }

        string fullFolder = TrimTrailingSeparators(Path.GetFullPath(folderPath.Trim()));
        if (!Directory.Exists(fullFolder))
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Folder does not exist: {fullFolder}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();

            List<string> entries;
            try
            {
                entries = Directory.EnumerateFileSystemEntries(fullFolder).ToList();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                return new FileActionExecutionResult(
                    Success: false,
                    Summary: $"Unable to enumerate folder \"{fullFolder}\": {ex.Message}",
                    FreedBytes: 0,
                    ItemsProcessed: 0,
                    ItemsSkipped: 0);
            }

            if (entries.Count == 0)
            {
                return new FileActionExecutionResult(
                    Success: true,
                    Summary: $"Folder \"{fullFolder}\" is already empty.",
                    FreedBytes: 0,
                    ItemsProcessed: 0,
                    ItemsSkipped: 0);
            }

            ulong freedBytes = 0;
            int processed = 0;
            int skipped = 0;

            foreach (string entry in entries)
            {
                ct.ThrowIfCancellationRequested();

                if (IsProtectedPath(entry))
                {
                    skipped++;
                    continue;
                }

                ulong entryBytes = EstimatePathBytes(entry, MaxByteEstimateFiles, ct);
                (bool ok, _, _) = TryMoveSingleToRecycleBin(entry);
                if (ok)
                {
                    processed++;
                    freedBytes += entryBytes;
                }
                else
                {
                    skipped++;
                }
            }

            bool success = processed > 0;
            string summary = success
                ? skipped == 0
                    ? $"Cleared {processed} item(s) from \"{fullFolder}\" to the Recycle Bin."
                    : $"Cleared {processed} item(s) from \"{fullFolder}\" to the Recycle Bin ({skipped} item(s) skipped)."
                : $"Could not move any items from \"{fullFolder}\" to the Recycle Bin ({skipped} item(s) skipped).";

            return new FileActionExecutionResult(
                Success: success,
                Summary: summary,
                FreedBytes: freedBytes,
                ItemsProcessed: processed,
                ItemsSkipped: skipped);
        }, ct).ConfigureAwait(false);
    }

    public static async Task<FileActionExecutionResult> RunVerifiedCommandAsync(
        string commandId,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();

        if (string.IsNullOrWhiteSpace(commandId) ||
            !VerifiedCommands.TryGetValue(commandId.Trim(), out VerifiedCleanupCommand? command))
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Command \"{commandId}\" is not in the verified cleanup allowlist.",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }

        bool useShellExecute = command.RequiresElevation ||
            string.Equals(command.FileName, "cleanmgr.exe", StringComparison.OrdinalIgnoreCase);

        if (useShellExecute)
        {
            return LaunchShellCommand(command);
        }

        return await RunCliCommandAsync(command, ct).ConfigureAwait(false);
    }

    private static FileActionExecutionResult LaunchShellCommand(VerifiedCleanupCommand command)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = command.FileName,
                Arguments = command.Arguments,
                UseShellExecute = true
            };

            if (command.RequiresElevation)
            {
                startInfo.Verb = "runas";
            }

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return new FileActionExecutionResult(
                    Success: false,
                    Summary: $"Failed to start {command.DisplayName}.",
                    FreedBytes: 0,
                    ItemsProcessed: 0,
                    ItemsSkipped: 0);
            }

            return new FileActionExecutionResult(
                Success: true,
                Summary: command.RequiresElevation
                    ? $"Launched elevated tool: {command.DisplayName}."
                    : $"Launched {command.DisplayName}.",
                FreedBytes: 0,
                ItemsProcessed: 1,
                ItemsSkipped: 0);
        }
        catch (Win32Exception ex)
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Could not launch {command.DisplayName}: {ex.Message}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Error launching {command.DisplayName}: {ex.Message}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }
    }

    private static async Task<FileActionExecutionResult> RunCliCommandAsync(
        VerifiedCleanupCommand command,
        CancellationToken ct)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = command.FileName,
            Arguments = command.Arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Process? process;
        try
        {
            process = Process.Start(startInfo);
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Could not run {command.DisplayName}: {ex.Message}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }

        if (process is null)
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Failed to start {command.DisplayName}.",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }

        using (process)
        using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timeoutCts.CancelAfter(CliCommandTimeout);

            Task<string> stdoutTask = ReadCappedStreamAsync(process.StandardOutput, MaxCommandOutputChars, timeoutCts.Token);
            Task<string> stderrTask = ReadCappedStreamAsync(process.StandardError, MaxCommandOutputChars, timeoutCts.Token);

            try
            {
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                TryKillProcessTree(process);
                string? partialOutput = CombineAndCapOutput(
                    stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty,
                    stderrTask.IsCompletedSuccessfully ? stderrTask.Result : string.Empty);
                return new FileActionExecutionResult(
                    Success: false,
                    Summary: $"{command.DisplayName} timed out after {(int)CliCommandTimeout.TotalSeconds} seconds.",
                    FreedBytes: 0,
                    ItemsProcessed: 0,
                    ItemsSkipped: 0,
                    CommandOutput: partialOutput);
            }
            catch (OperationCanceledException)
            {
                TryKillProcessTree(process);
                throw;
            }

            string? combinedOutput = CombineAndCapOutput(stdoutTask.Result, stderrTask.Result);
            bool success = process.ExitCode == 0;
            string summary = success
                ? $"{command.DisplayName} completed successfully."
                : $"{command.DisplayName} exited with code {process.ExitCode}.";

            return new FileActionExecutionResult(
                Success: success,
                Summary: summary,
                FreedBytes: 0,
                ItemsProcessed: success ? 1 : 0,
                ItemsSkipped: 0,
                CommandOutput: combinedOutput);
        }
    }

    private static FileActionExecutionResult OpenInExplorer(string targetPath)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            return new FileActionExecutionResult(false, "No path provided to open in File Explorer.", 0, 0, 0);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(targetPath.Trim());
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Invalid path: {ex.Message}", 0, 0, 0);
        }

        try
        {
            if (File.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"")
                {
                    UseShellExecute = true
                });
                return new FileActionExecutionResult(true, $"Selected \"{Path.GetFileName(fullPath)}\" in File Explorer.", 0, 1, 0);
            }

            if (Directory.Exists(fullPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"")
                {
                    UseShellExecute = true
                });
                return new FileActionExecutionResult(true, $"Opened \"{fullPath}\" in File Explorer.", 0, 1, 0);
            }

            return new FileActionExecutionResult(false, $"Path does not exist: {fullPath}", 0, 0, 0);
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Failed to open File Explorer: {ex.Message}", 0, 0, 0);
        }
    }

    private static FileActionExecutionResult OpenInstalledApps(string targetUri)
    {
        string settingsUri = string.IsNullOrWhiteSpace(targetUri)
            ? "ms-settings:appsfeatures"
            : targetUri.Trim();

        if (!settingsUri.StartsWith("ms-settings:", StringComparison.OrdinalIgnoreCase))
        {
            return new FileActionExecutionResult(
                Success: false,
                Summary: $"Rejected non-settings URI for OpenInstalledApps: {settingsUri}",
                FreedBytes: 0,
                ItemsProcessed: 0,
                ItemsSkipped: 0);
        }

        try
        {
            Process.Start(new ProcessStartInfo(settingsUri)
            {
                UseShellExecute = true
            });
            return new FileActionExecutionResult(true, "Opened Windows Installed Apps settings.", 0, 1, 0);
        }
        catch (Exception ex)
        {
            return new FileActionExecutionResult(false, $"Failed to open Windows Settings: {ex.Message}", 0, 0, 0);
        }
    }

    private static (bool Success, int ErrorCode, bool Aborted) TryMoveSingleToRecycleBin(string fullPath)
    {
        IntPtr pFrom = Marshal.StringToHGlobalUni(fullPath + "\0");
        try
        {
            var fileOp = new SHFILEOPSTRUCT
            {
                hwnd = IntPtr.Zero,
                wFunc = FO_DELETE,
                pFrom = pFrom,
                pTo = IntPtr.Zero,
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT,
                fAnyOperationsAborted = 0,
                hNameMappings = IntPtr.Zero,
                lpszProgressTitle = IntPtr.Zero
            };

            int result = SHFileOperation(ref fileOp);
            bool aborted = fileOp.fAnyOperationsAborted != 0;
            return (result == 0 && !aborted, result, aborted);
        }
        finally
        {
            Marshal.FreeHGlobal(pFrom);
        }
    }

    private static ulong EstimatePathBytes(string fullPath, int maxFiles, CancellationToken ct)
    {
        try
        {
            if (File.Exists(fullPath))
            {
                return (ulong)Math.Max(0L, new FileInfo(fullPath).Length);
            }

            if (!Directory.Exists(fullPath))
            {
                return 0;
            }

            ulong totalBytes = 0;
            int fileCount = 0;
            var pendingDirs = new Stack<string>();
            pendingDirs.Push(fullPath);

            while (pendingDirs.Count > 0 && fileCount < maxFiles)
            {
                ct.ThrowIfCancellationRequested();
                string currentDir = pendingDirs.Pop();

                IEnumerable<FileSystemInfo> entries;
                try
                {
                    entries = new DirectoryInfo(currentDir).EnumerateFileSystemInfos(
                        "*",
                        new EnumerationOptions { IgnoreInaccessible = true });
                }
                catch
                {
                    continue;
                }

                foreach (FileSystemInfo entry in entries)
                {
                    ct.ThrowIfCancellationRequested();

                    if (entry is DirectoryInfo subDir)
                    {
                        if (!subDir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                        {
                            pendingDirs.Push(subDir.FullName);
                        }
                    }
                    else if (entry is FileInfo file)
                    {
                        try
                        {
                            totalBytes += (ulong)Math.Max(0L, file.Length);
                        }
                        catch
                        {
                            // Ignore unreadable file lengths during size estimation.
                        }

                        fileCount++;
                        if (fileCount >= maxFiles)
                        {
                            break;
                        }
                    }
                }
            }

            return totalBytes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return 0;
        }
    }

    private static async Task<string> ReadCappedStreamAsync(
        StreamReader reader,
        int maxChars,
        CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[1024];

        while (true)
        {
            int read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            if (sb.Length < maxChars)
            {
                int remaining = maxChars - sb.Length;
                sb.Append(buffer, 0, Math.Min(read, remaining));
            }
        }

        return sb.ToString();
    }

    private static string? CombineAndCapOutput(string stdout, string stderr, int maxChars = MaxCommandOutputChars)
    {
        string combined = string.IsNullOrWhiteSpace(stderr)
            ? stdout.Trim()
            : string.IsNullOrWhiteSpace(stdout)
                ? stderr.Trim()
                : $"{stdout.Trim()}{Environment.NewLine}{stderr.Trim()}";

        if (string.IsNullOrEmpty(combined))
        {
            return null;
        }

        if (combined.Length <= maxChars)
        {
            return combined;
        }

        const string suffix = "\n... (output truncated)";
        int keepLength = Math.Max(0, maxChars - suffix.Length);
        return string.Concat(combined.AsSpan(0, keepLength), suffix);
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Best-effort process cleanup on timeout/cancellation.
        }
    }

    private static IEnumerable<string> GetProtectedSystemDirectories()
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        if (!string.IsNullOrWhiteSpace(windows))
        {
            yield return windows;
        }

        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(programFiles))
        {
            yield return programFiles;
        }

        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        if (!string.IsNullOrWhiteSpace(programFilesX86))
        {
            yield return programFilesX86;
        }

        string? programW6432 = Environment.GetEnvironmentVariable("ProgramW6432");
        if (!string.IsNullOrWhiteSpace(programW6432))
        {
            yield return programW6432;
        }

        string commonAppData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (!string.IsNullOrWhiteSpace(commonAppData))
        {
            yield return Path.Combine(commonAppData, "Microsoft");
        }
    }

    private static bool IsEqualOrSubPath(string normalizedCandidate, string protectedDirectory)
    {
        string normalizedProtected = TrimTrailingSeparators(Path.GetFullPath(protectedDirectory));
        if (string.Equals(normalizedCandidate, normalizedProtected, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return normalizedCandidate.StartsWith(
            normalizedProtected + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimTrailingSeparators(string path)
    {
        return path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHFileOperationW")]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, EntryPoint = "SHQueryRecycleBinW")]
    private static extern int SHQueryRecycleBin(string? pszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
    }
}
