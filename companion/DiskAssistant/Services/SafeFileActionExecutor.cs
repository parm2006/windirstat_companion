using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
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
    private static readonly TimeSpan CliCommandTimeout = TimeSpan.FromSeconds(120);

    private static readonly HashSet<string> RootProtectedFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "hiberfil.sys",
        "pagefile.sys",
        "swapfile.sys"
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
        if (string.IsNullOrWhiteSpace(path))
        {
            return true;
        }

        string full;
        try
        {
            full = Path.GetFullPath(path.Trim());
        }
        catch
        {
            return true;
        }

        string? root = Path.GetPathRoot(full);
        if (string.IsNullOrWhiteSpace(root))
        {
            return true;
        }

        string normalized = TrimTrailingSeparators(full);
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

    private static string? CombineAndCapOutput(string stdout, string stderr)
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

        if (combined.Length <= MaxCommandOutputChars)
        {
            return combined;
        }

        const string suffix = "\n... (output truncated)";
        int keepLength = Math.Max(0, MaxCommandOutputChars - suffix.Length);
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
