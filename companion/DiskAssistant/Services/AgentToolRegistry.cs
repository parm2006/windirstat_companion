using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DiskAssistant.Models;
using Microsoft.Win32;

namespace DiskAssistant.Services;

public sealed class AgentToolRegistry
{
    private const int MaxSearchScannedEntries = 25_000;
    private const int MaxDuplicateScannedFiles = 20_000;
    private const int MaxPreviewBytes = 16_384;

    private static readonly IReadOnlyList<AgentToolDefinition> Definitions =
    [
        new(
            Name: "list_directory",
            Description: "List immediate files and folders in a directory, sorted by size, name, or modified date.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string","description":"Directory path to list"},"sortBy":{"type":"string","enum":["size","name","modified"],"description":"Sort field (default: size)"},"limit":{"type":"integer","description":"Max items to return (1-100, default 25)"}},"required":["path"]}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "search_files",
            Description: "Search recursively under a root folder for files matching name pattern, minimum size in MB, age in days, or extension (bounded scan).",
            ParametersJsonSchema: """
            {"type":"object","properties":{"rootPath":{"type":"string"},"pattern":{"type":"string","description":"Wildcard pattern like *.log or *cache*"},"minSizeMb":{"type":"number"},"olderThanDays":{"type":"integer"},"extension":{"type":"string","description":"Extension like .iso or .log"},"maxResults":{"type":"integer","description":"Max results (1-100, default 30)"}},"required":["rootPath"]}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "disk_usage_breakdown",
            Description: "Aggregate folder sizes, top file extensions, and file age buckets (<30d, 30-90d, 90-365d, >1y) under a directory.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"},"topFolders":{"type":"integer"},"topExtensions":{"type":"integer"}},"required":["path"]}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "find_duplicates",
            Description: "Find duplicate files under a directory using size grouping, 4KB partial hash, and full SHA-256 verification.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"},"minSizeMb":{"type":"number","description":"Minimum file size in MB (default 1)"},"maxGroups":{"type":"integer","description":"Maximum duplicate groups (default 10)"}},"required":["path"]}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "inspect_file_info",
            Description: "Inspect detailed metadata, PE publisher/version info, symlink target, and local knowledge base match for a file or folder.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "read_text_preview",
            Description: "Read a bounded text preview (up to 16KB) of a non-binary, non-secret file (logs, configs, scripts, READMEs).",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"},"maxLines":{"type":"integer","description":"Max lines to read (default 80)"}},"required":["path"]}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "get_system_storage",
            Description: "Get free/total space across all local drives and current Windows Recycle Bin size and item count.",
            ParametersJsonSchema: """
            {"type":"object","properties":{}}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "check_running_processes",
            Description: "List running Windows processes (PID, name, memory MB, executable path) optionally filtered by name.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"nameFilter":{"type":"string"}}}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "list_installed_apps",
            Description: "List installed Windows applications from Uninstall registry keys with version, estimated size, install path, and uninstall command.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"nameFilter":{"type":"string"}}}
            """,
            RequiresApproval: false,
            RiskLabel: "Read-only"),
        new(
            Name: "open_in_explorer",
            Description: "Open a folder or select a file in Windows File Explorer.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}
            """,
            RequiresApproval: false,
            RiskLabel: "UI action"),
        new(
            Name: "move_to_recycle_bin",
            Description: "Safely move one or more files or folders to the Windows Recycle Bin (undoable; blocks OS-protected paths).",
            ParametersJsonSchema: """
            {"type":"object","properties":{"paths":{"type":"array","items":{"type":"string"}}},"required":["paths"]}
            """,
            RequiresApproval: true,
            RiskLabel: "Recycle Bin"),
        new(
            Name: "clear_folder_contents",
            Description: "Move all immediate children inside a folder to the Windows Recycle Bin while keeping the parent folder itself.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}
            """,
            RequiresApproval: true,
            RiskLabel: "Recycle Bin"),
        new(
            Name: "move_or_rename",
            Description: "Move or rename a file or folder (creates destination parent folder if needed; blocks protected paths).",
            ParametersJsonSchema: """
            {"type":"object","properties":{"sourcePath":{"type":"string"},"destinationPath":{"type":"string"}},"required":["sourcePath","destinationPath"]}
            """,
            RequiresApproval: true,
            RiskLabel: "File move"),
        new(
            Name: "compress_to_zip",
            Description: "Compress a file or folder into a .zip archive and optionally move the original to the Recycle Bin.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"sourcePath":{"type":"string"},"zipPath":{"type":"string"},"recycleOriginal":{"type":"boolean"}},"required":["sourcePath"]}
            """,
            RequiresApproval: true,
            RiskLabel: "Archive"),
        new(
            Name: "create_directory",
            Description: "Create a new directory at a non-protected path.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"path":{"type":"string"}},"required":["path"]}
            """,
            RequiresApproval: true,
            RiskLabel: "Filesystem"),
        new(
            Name: "run_powershell",
            Description: "Run a PowerShell command for general system/file operations (DISM, winget, docker, git, scripts, bulk automation). Catastrophic OS wipes are always blocked.",
            ParametersJsonSchema: """
            {"type":"object","properties":{"command":{"type":"string"},"workingDirectory":{"type":"string"},"elevated":{"type":"boolean"},"timeoutSeconds":{"type":"integer"}},"required":["command"]}
            """,
            RequiresApproval: true,
            RiskLabel: "PowerShell")
    ];

    private static readonly Dictionary<string, AgentToolDefinition> DefinitionMap =
        Definitions.ToDictionary(d => d.Name, StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<AgentToolDefinition> GetToolDefinitions() => Definitions;

    public bool TryGetDefinition(string toolName, out AgentToolDefinition? definition) =>
        DefinitionMap.TryGetValue(toolName, out definition);

    public bool IsHardBlocked(AgentToolCall call, out string reason)
    {
        ArgumentNullException.ThrowIfNull(call);

        using JsonDocument doc = ParseArgs(call.ArgumentsJson);
        JsonElement root = doc.RootElement;

        switch (call.ToolName.ToLowerInvariant())
        {
            case "move_to_recycle_bin":
                IReadOnlyList<string> paths = GetStringArray(root, "paths");
                foreach (string p in paths)
                {
                    if (SafeFileActionExecutor.IsProtectedPath(p))
                    {
                        reason = $"Protected path blocked: {p}";
                        return true;
                    }
                }
                break;

            case "clear_folder_contents":
            case "create_directory":
                string? dirPath = GetString(root, "path");
                if (SafeFileActionExecutor.IsProtectedPath(dirPath))
                {
                    reason = $"Protected path blocked: {dirPath}";
                    return true;
                }
                break;

            case "move_or_rename":
                string? src = GetString(root, "sourcePath");
                string? dst = GetString(root, "destinationPath");
                if (SafeFileActionExecutor.IsProtectedPath(src) || SafeFileActionExecutor.IsProtectedPath(dst))
                {
                    reason = $"Protected path blocked in move_or_rename ({src} -> {dst}).";
                    return true;
                }
                break;

            case "compress_to_zip":
                string? zipSrc = GetString(root, "sourcePath");
                string? zipDst = GetString(root, "zipPath");
                if (SafeFileActionExecutor.IsProtectedPath(zipSrc) ||
                    (!string.IsNullOrWhiteSpace(zipDst) && SafeFileActionExecutor.IsProtectedPath(zipDst)))
                {
                    reason = "Protected path blocked in compress_to_zip.";
                    return true;
                }
                break;

            case "run_powershell":
                string? command = GetString(root, "command");
                if (SafeFileActionExecutor.IsCatastrophicCommand(command))
                {
                    reason = "Catastrophic OS/disk destruction command blocked.";
                    return true;
                }
                break;
        }

        reason = string.Empty;
        return false;
    }

    public AgentToolApprovalRequest BuildApprovalRequest(AgentToolCall call)
    {
        ArgumentNullException.ThrowIfNull(call);

        using JsonDocument doc = ParseArgs(call.ArgumentsJson);
        JsonElement root = doc.RootElement;
        string risk = TryGetDefinition(call.ToolName, out AgentToolDefinition? def) && def is not null
            ? def.RiskLabel
            : "Action";

        return call.ToolName.ToLowerInvariant() switch
        {
            "move_to_recycle_bin" => BuildRecycleRequest(call, root, risk),
            "clear_folder_contents" => new AgentToolApprovalRequest(
                call.Id,
                call.ToolName,
                "Clear folder contents to Recycle Bin?",
                "Moves all immediate items inside this folder to the Windows Recycle Bin.",
                GetString(root, "path") ?? string.Empty,
                risk),
            "move_or_rename" => new AgentToolApprovalRequest(
                call.Id,
                call.ToolName,
                "Move or rename item?",
                "Moves or renames the specified path on disk.",
                $"{GetString(root, "sourcePath")} -> {GetString(root, "destinationPath")}",
                risk),
            "compress_to_zip" => new AgentToolApprovalRequest(
                call.Id,
                call.ToolName,
                GetBool(root, "recycleOriginal") ? "Compress to ZIP and recycle original?" : "Compress to ZIP archive?",
                "Creates a .zip archive at the target location.",
                $"{GetString(root, "sourcePath")} -> {GetString(root, "zipPath") ?? "(auto .zip)"}",
                risk),
            "create_directory" => new AgentToolApprovalRequest(
                call.Id,
                call.ToolName,
                "Create folder?",
                "Creates a new directory.",
                GetString(root, "path") ?? string.Empty,
                risk),
            "run_powershell" => new AgentToolApprovalRequest(
                call.Id,
                call.ToolName,
                GetBool(root, "elevated") ? "Run elevated PowerShell command? (UAC)" : "Run PowerShell command?",
                string.IsNullOrWhiteSpace(GetString(root, "workingDirectory"))
                    ? "Executes PowerShell with stdout/stderr capture."
                    : $"Working directory: {GetString(root, "workingDirectory")}",
                GetString(root, "command") ?? string.Empty,
                GetBool(root, "elevated") ? "Elevated PowerShell" : risk),
            _ => new AgentToolApprovalRequest(
                call.Id,
                call.ToolName,
                $"Approve {call.ToolName}?",
                "Executes requested tool action.",
                call.ArgumentsJson,
                risk)
        };
    }

    public async Task<AgentToolResult> ExecuteToolAsync(AgentToolCall call, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(call);
        ct.ThrowIfCancellationRequested();

        if (IsHardBlocked(call, out string blockReason))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, blockReason);
        }

        using JsonDocument doc = ParseArgs(call.ArgumentsJson);
        JsonElement root = doc.RootElement;

        try
        {
            return call.ToolName.ToLowerInvariant() switch
            {
                "list_directory" => ExecuteListDirectory(call, root),
                "search_files" => await Task.Run(() => ExecuteSearchFiles(call, root, ct), ct).ConfigureAwait(false),
                "disk_usage_breakdown" => await Task.Run(() => ExecuteDiskUsageBreakdown(call, root, ct), ct).ConfigureAwait(false),
                "find_duplicates" => await Task.Run(() => ExecuteFindDuplicates(call, root, ct), ct).ConfigureAwait(false),
                "inspect_file_info" => ExecuteInspectFileInfo(call, root),
                "read_text_preview" => ExecuteReadTextPreview(call, root),
                "get_system_storage" => ExecuteGetSystemStorage(call),
                "check_running_processes" => ExecuteCheckRunningProcesses(call, root),
                "list_installed_apps" => ExecuteListInstalledApps(call, root),
                "open_in_explorer" => await ExecuteOpenInExplorerAsync(call, root, ct).ConfigureAwait(false),
                "move_to_recycle_bin" => await ExecuteMoveToRecycleBinAsync(call, root, ct).ConfigureAwait(false),
                "clear_folder_contents" => await ExecuteClearFolderContentsAsync(call, root, ct).ConfigureAwait(false),
                "move_or_rename" => await ExecuteMoveOrRenameAsync(call, root, ct).ConfigureAwait(false),
                "compress_to_zip" => await ExecuteCompressToZipAsync(call, root, ct).ConfigureAwait(false),
                "create_directory" => ExecuteCreateDirectory(call, root),
                "run_powershell" => await ExecuteRunPowerShellAsync(call, root, ct).ConfigureAwait(false),
                _ => new AgentToolResult(call.Id, call.ToolName, false, $"Unknown tool: {call.ToolName}")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Tool error: {ex.Message}");
        }
    }

    private static AgentToolApprovalRequest BuildRecycleRequest(AgentToolCall call, JsonElement root, string risk)
    {
        IReadOnlyList<string> paths = GetStringArray(root, "paths");
        string summary = paths.Count == 1
            ? "Moves this item to the Windows Recycle Bin (undoable)."
            : $"Moves {paths.Count} items to the Windows Recycle Bin (undoable).";
        return new AgentToolApprovalRequest(
            call.Id,
            call.ToolName,
            paths.Count == 1 ? "Move item to Recycle Bin?" : $"Move {paths.Count} items to Recycle Bin?",
            summary,
            string.Join(Environment.NewLine, paths),
            risk);
    }

    private static AgentToolResult ExecuteListDirectory(AgentToolCall call, JsonElement root)
    {
        string path = GetString(root, "path") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Directory does not exist: {path}");
        }

        string sortBy = (GetString(root, "sortBy") ?? "size").ToLowerInvariant();
        int limit = Math.Clamp(GetInt(root, "limit", 25), 1, 100);

        var dirInfo = new DirectoryInfo(path);
        var entries = dirInfo
            .EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true })
            .Take(5000)
            .Select(info =>
            {
                bool isDir = info is DirectoryInfo;
                long size = isDir ? 0L : SafeFileLength((FileInfo)info);
                return new
                {
                    info.Name,
                    info.FullName,
                    IsDir = isDir,
                    SizeBytes = size,
                    ModifiedUtc = SafeLastWriteUtc(info)
                };
            });

        entries = sortBy switch
        {
            "name" => entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            "modified" => entries.OrderByDescending(e => e.ModifiedUtc).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase),
            _ => entries.OrderByDescending(e => e.SizeBytes).ThenByDescending(e => e.IsDir).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
        };

        var list = entries.Take(limit).ToList();
        if (list.Count == 0)
        {
            return new AgentToolResult(call.Id, call.ToolName, true, $"Directory \"{path}\" is empty.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Contents of \"{path}\" (showing {list.Count}, sorted by {sortBy}):");
        foreach (var item in list)
        {
            string kind = item.IsDir ? "[DIR]" : FormatBytes(item.SizeBytes);
            sb.AppendLine($"- {item.Name} | {kind} | {item.ModifiedUtc:yyyy-MM-dd} | {item.FullName}");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteSearchFiles(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string rootPath = GetString(root, "rootPath") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Root directory does not exist: {rootPath}");
        }

        string? pattern = GetString(root, "pattern");
        double minSizeMb = GetDouble(root, "minSizeMb", 0);
        long minBytes = minSizeMb > 0 ? (long)(minSizeMb * 1024 * 1024) : 0;
        int? olderThanDays = root.TryGetProperty("olderThanDays", out JsonElement daysEl) && daysEl.TryGetInt32(out int d) ? d : null;
        DateTime? cutoffUtc = olderThanDays.HasValue ? DateTime.UtcNow.AddDays(-Math.Max(0, olderThanDays.Value)) : null;
        string? extFilter = GetString(root, "extension");
        if (!string.IsNullOrWhiteSpace(extFilter) && !extFilter.StartsWith('.'))
        {
            extFilter = "." + extFilter;
        }
        int maxResults = Math.Clamp(GetInt(root, "maxResults", 30), 1, 100);

        Regex? wildcard = !string.IsNullOrWhiteSpace(pattern)
            ? WildcardToRegex(pattern.Trim())
            : null;

        var matches = new List<(string Path, long Size, DateTime ModifiedUtc)>();
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(rootPath));
        int scanned = 0;

        while (pending.Count > 0 && scanned < MaxSearchScannedEntries)
        {
            ct.ThrowIfCancellationRequested();
            string current = pending.Pop();
            IEnumerable<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(current).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true });
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in items)
            {
                ct.ThrowIfCancellationRequested();
                scanned++;
                if (scanned >= MaxSearchScannedEntries)
                {
                    break;
                }

                if (entry is DirectoryInfo subDir)
                {
                    if (!subDir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        pending.Push(subDir.FullName);
                    }
                    continue;
                }

                if (entry is not FileInfo file)
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(extFilter) &&
                    !string.Equals(file.Extension, extFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (wildcard is not null && !wildcard.IsMatch(file.Name))
                {
                    continue;
                }

                long len = SafeFileLength(file);
                if (len < minBytes)
                {
                    continue;
                }

                DateTime mod = SafeLastWriteUtc(file);
                if (cutoffUtc.HasValue && mod > cutoffUtc.Value)
                {
                    continue;
                }

                matches.Add((file.FullName, len, mod));
            }
        }

        var top = matches.OrderByDescending(m => m.Size).Take(maxResults).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Found {matches.Count} matching file(s) (scanned {scanned:N0} entries, showing top {top.Count}):");
        foreach (var m in top)
        {
            sb.AppendLine($"- {FormatBytes(m.Size)} | {m.ModifiedUtc:yyyy-MM-dd} | {m.Path}");
        }

        if (scanned >= MaxSearchScannedEntries)
        {
            sb.AppendLine($"(Scan capped at {MaxSearchScannedEntries:N0} entries.)");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteDiskUsageBreakdown(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string path = GetString(root, "path") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Directory does not exist: {path}");
        }

        int topFolders = Math.Clamp(GetInt(root, "topFolders", 10), 1, 30);
        int topExtensions = Math.Clamp(GetInt(root, "topExtensions", 10), 1, 30);

        string fullRoot = Path.GetFullPath(path);
        var folderBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var extBytes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long bucketLt30 = 0, bucket30To90 = 0, bucket90To365 = 0, bucketGt365 = 0;
        long totalBytes = 0;
        int scannedFiles = 0;
        DateTime now = DateTime.UtcNow;

        var pending = new Stack<(string Dir, string TopBucket)>();
        pending.Push((fullRoot, "(root files)"));

        try
        {
            foreach (FileSystemInfo child in new DirectoryInfo(fullRoot).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true }))
            {
                ct.ThrowIfCancellationRequested();
                if (child is DirectoryInfo sub && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    pending.Push((sub.FullName, sub.Name));
                }
                else if (child is FileInfo f)
                {
                    RecordFile(f, "(root files)");
                }
            }
        }
        catch (Exception ex)
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Unable to read \"{fullRoot}\": {ex.Message}");
        }

        // Remove root entry if we already enumerated immediate files above.
        var dirStack = new Stack<(string Dir, string TopBucket)>();
        foreach (var item in pending)
        {
            if (!string.Equals(item.Dir, fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                dirStack.Push(item);
            }
        }

        while (dirStack.Count > 0 && scannedFiles < MaxSearchScannedEntries)
        {
            ct.ThrowIfCancellationRequested();
            (string dir, string bucket) = dirStack.Pop();
            IEnumerable<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true });
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in items)
            {
                ct.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo sub && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    dirStack.Push((sub.FullName, bucket));
                }
                else if (entry is FileInfo f)
                {
                    RecordFile(f, bucket);
                    if (scannedFiles >= MaxSearchScannedEntries)
                    {
                        break;
                    }
                }
            }
        }

        void RecordFile(FileInfo f, string bucket)
        {
            scannedFiles++;
            long len = SafeFileLength(f);
            totalBytes += len;
            folderBytes[bucket] = folderBytes.GetValueOrDefault(bucket) + len;
            string ext = string.IsNullOrEmpty(f.Extension) ? "(no ext)" : f.Extension.ToLowerInvariant();
            extBytes[ext] = extBytes.GetValueOrDefault(ext) + len;

            double ageDays = (now - SafeLastWriteUtc(f)).TotalDays;
            if (ageDays < 30) bucketLt30 += len;
            else if (ageDays < 90) bucket30To90 += len;
            else if (ageDays < 365) bucket90To365 += len;
            else bucketGt365 += len;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Breakdown of \"{fullRoot}\" ({FormatBytes(totalBytes)} across {scannedFiles:N0} scanned files):");
        sb.AppendLine("Top folders:");
        foreach (var kv in folderBytes.OrderByDescending(k => k.Value).Take(topFolders))
        {
            sb.AppendLine($"- {kv.Key}: {FormatBytes(kv.Value)}");
        }
        sb.AppendLine("Top extensions:");
        foreach (var kv in extBytes.OrderByDescending(k => k.Value).Take(topExtensions))
        {
            sb.AppendLine($"- {kv.Key}: {FormatBytes(kv.Value)}");
        }
        sb.AppendLine("Age distribution:");
        sb.AppendLine($"- <30 days: {FormatBytes(bucketLt30)}");
        sb.AppendLine($"- 30-90 days: {FormatBytes(bucket30To90)}");
        sb.AppendLine($"- 90-365 days: {FormatBytes(bucket90To365)}");
        sb.AppendLine($"- >1 year: {FormatBytes(bucketGt365)}");
        if (scannedFiles >= MaxSearchScannedEntries)
        {
            sb.AppendLine($"(Scan capped at {MaxSearchScannedEntries:N0} files.)");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteFindDuplicates(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string path = GetString(root, "path") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Directory does not exist: {path}");
        }

        double minSizeMb = GetDouble(root, "minSizeMb", 1.0);
        long minBytes = Math.Max(1, (long)(minSizeMb * 1024 * 1024));
        int maxGroups = Math.Clamp(GetInt(root, "maxGroups", 10), 1, 30);

        var bySize = new Dictionary<long, List<string>>();
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(path));
        int scanned = 0;

        while (pending.Count > 0 && scanned < MaxDuplicateScannedFiles)
        {
            ct.ThrowIfCancellationRequested();
            string current = pending.Pop();
            IEnumerable<FileSystemInfo> items;
            try
            {
                items = new DirectoryInfo(current).EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true });
            }
            catch
            {
                continue;
            }

            foreach (FileSystemInfo entry in items)
            {
                ct.ThrowIfCancellationRequested();
                if (entry is DirectoryInfo sub && !sub.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    pending.Push(sub.FullName);
                }
                else if (entry is FileInfo file)
                {
                    scanned++;
                    long len = SafeFileLength(file);
                    if (len >= minBytes)
                    {
                        if (!bySize.TryGetValue(len, out List<string>? list))
                        {
                            list = [];
                            bySize[len] = list;
                        }
                        list.Add(file.FullName);
                    }

                    if (scanned >= MaxDuplicateScannedFiles)
                    {
                        break;
                    }
                }
            }
        }

        var duplicateGroups = new List<(long Size, string Hash, List<string> Files)>();
        foreach (var kv in bySize.Where(k => k.Value.Count >= 2).OrderByDescending(k => k.Key * (k.Value.Count - 1)))
        {
            ct.ThrowIfCancellationRequested();
            var byPartial = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (string filePath in kv.Value)
            {
                string? partial = TryComputePartialHash(filePath);
                if (partial is null) continue;
                if (!byPartial.TryGetValue(partial, out List<string>? pList))
                {
                    pList = [];
                    byPartial[partial] = pList;
                }
                pList.Add(filePath);
            }

            foreach (var pKv in byPartial.Where(p => p.Value.Count >= 2))
            {
                var byFull = new Dictionary<string, List<string>>(StringComparer.Ordinal);
                foreach (string filePath in pKv.Value)
                {
                    ct.ThrowIfCancellationRequested();
                    string? fullHash = TryComputeFullSha256(filePath);
                    if (fullHash is null) continue;
                    if (!byFull.TryGetValue(fullHash, out List<string>? fList))
                    {
                        fList = [];
                        byFull[fullHash] = fList;
                    }
                    fList.Add(filePath);
                }

                foreach (var fKv in byFull.Where(f => f.Value.Count >= 2))
                {
                    duplicateGroups.Add((kv.Key, fKv.Key, fKv.Value));
                }
            }

            if (duplicateGroups.Count >= maxGroups * 2)
            {
                break;
            }
        }

        var topGroups = duplicateGroups
            .OrderByDescending(g => g.Size * (g.Files.Count - 1))
            .Take(maxGroups)
            .ToList();

        if (topGroups.Count == 0)
        {
            return new AgentToolResult(call.Id, call.ToolName, true, $"No duplicate files >= {minSizeMb:0.##} MB found in \"{path}\" (scanned {scanned:N0} files).");
        }

        long totalReclaimable = topGroups.Sum(g => g.Size * (g.Files.Count - 1));
        var sb = new StringBuilder();
        sb.AppendLine($"Found {topGroups.Count} verified SHA-256 duplicate group(s) (reclaimable: {FormatBytes(totalReclaimable)}):");
        foreach (var group in topGroups)
        {
            sb.AppendLine($"- {FormatBytes(group.Size)} x {group.Files.Count} copies (sha256:{group.Hash[..12]}...):");
            foreach (string file in group.Files)
            {
                sb.AppendLine($"  * {file}");
            }
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteInspectFileInfo(AgentToolCall call, JsonElement root)
    {
        string path = GetString(root, "path") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, "Path is required.");
        }

        FileSystemItemMetadata meta = new FileSystemMetadataCollector().Collect(path);
        KnownPathMatch? kb = KnownPathKnowledgeBase.TryMatch(meta);
        WindowsEnrichedFacts? facts = WindowsMetadataEnricher.TryCollect(meta);

        var sb = new StringBuilder();
        sb.AppendLine($"Path: {meta.FullPath}");
        sb.AppendLine($"Type: {(meta.IsDirectory ? "Directory" : "File")} | CloudState: {meta.CloudState} | Attributes: {meta.Attributes}");
        if (meta.LogicalSize is long len)
        {
            sb.AppendLine($"Size: {FormatBytes(len)} ({len:N0} bytes)");
        }
        sb.AppendLine($"Created (UTC): {meta.CreatedUtc:yyyy-MM-dd HH:mm:ss} | Modified (UTC): {meta.LastModifiedUtc:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Protected OS path: {SafeFileActionExecutor.IsProtectedPath(meta.FullPath)}");

        try
        {
            FileSystemInfo fsInfo = meta.IsDirectory ? new DirectoryInfo(meta.FullPath) : new FileInfo(meta.FullPath);
            if (!string.IsNullOrWhiteSpace(fsInfo.LinkTarget))
            {
                sb.AppendLine($"Link target: {fsInfo.LinkTarget}");
            }
        }
        catch { }

        if (facts is not null)
        {
            sb.AppendLine($"PE Info: Publisher={facts.Publisher ?? "?"}; Product={facts.ProductName ?? "?"}; Description={facts.FileDescription ?? "?"}; Version={facts.FileVersion ?? "?"}");
        }

        if (kb is not null)
        {
            sb.AppendLine($"KB Match: {kb.DisplayName} ({kb.Category}) -> {kb.Conclusion} | {kb.RecommendedAction}");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteReadTextPreview(AgentToolCall call, JsonElement root)
    {
        string path = GetString(root, "path") ?? string.Empty;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"File does not exist: {path}");
        }

        string fileName = Path.GetFileName(path);
        if (IsSensitivePreviewFilename(fileName))
        {
            return new AgentToolResult(call.Id, call.ToolName, false, $"Refused to preview potentially sensitive secret/credential file: {fileName}");
        }

        int maxLines = Math.Clamp(GetInt(root, "maxLines", 80), 1, 300);
        byte[] buffer = new byte[MaxPreviewBytes];
        int bytesRead;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            bytesRead = fs.Read(buffer, 0, buffer.Length);
        }

        if (bytesRead == 0)
        {
            return new AgentToolResult(call.Id, call.ToolName, true, "(File is empty)");
        }

        for (int i = 0; i < bytesRead; i++)
        {
            if (buffer[i] == 0)
            {
                return new AgentToolResult(call.Id, call.ToolName, false, $"Refused binary file preview (NUL byte detected): {fileName}");
            }
        }

        string text = Encoding.UTF8.GetString(buffer, 0, bytesRead);
        string[] lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var sb = new StringBuilder();
        int take = Math.Min(maxLines, lines.Length);
        for (int i = 0; i < take; i++)
        {
            sb.AppendLine(lines[i]);
        }

        if (lines.Length > take || bytesRead == MaxPreviewBytes)
        {
            sb.AppendLine("... (preview truncated)");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteGetSystemStorage(AgentToolCall call)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Local Drives:");
        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                {
                    sb.AppendLine($"- {drive.Name} ({drive.DriveType}, not ready)");
                    continue;
                }

                long used = Math.Max(0L, drive.TotalSize - drive.AvailableFreeSpace);
                sb.AppendLine($"- {drive.Name} [{drive.VolumeLabel}] ({drive.DriveFormat}): {FormatBytes(drive.AvailableFreeSpace)} free / {FormatBytes(drive.TotalSize)} total ({FormatBytes(used)} used)");
            }
            catch
            {
                sb.AppendLine($"- {drive.Name} (unavailable)");
            }
        }

        (ulong binBytes, ulong binItems) = SafeFileActionExecutor.QueryRecycleBin();
        sb.AppendLine($"Windows Recycle Bin: {FormatBytes((long)binBytes)} across {binItems:N0} item(s).");
        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteCheckRunningProcesses(AgentToolCall call, JsonElement root)
    {
        string? filter = GetString(root, "nameFilter");
        var rows = new List<(string Name, int Pid, long MemoryBytes, string? Path)>();

        foreach (Process proc in Process.GetProcesses())
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(filter) &&
                    !proc.ProcessName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string? procPath = null;
                try { procPath = proc.MainModule?.FileName; } catch { }
                rows.Add((proc.ProcessName, proc.Id, proc.WorkingSet64, procPath));
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        var top = rows.OrderByDescending(r => r.MemoryBytes).Take(35).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"Running processes ({rows.Count} matched, showing top {top.Count} by memory):");
        foreach (var r in top)
        {
            string pathSuffix = string.IsNullOrWhiteSpace(r.Path) ? string.Empty : $" | {r.Path}";
            sb.AppendLine($"- {r.Name} (PID {r.Pid}) | {FormatBytes(r.MemoryBytes)}{pathSuffix}");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static AgentToolResult ExecuteListInstalledApps(AgentToolCall call, JsonElement root)
    {
        string? filter = GetString(root, "nameFilter");
        var apps = new List<(string Name, string Version, long SizeBytes, string? InstallLocation, string? Uninstall)>();

        ReadUninstallHive(Registry.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
        ReadUninstallHive(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall");
        ReadUninstallHive(Registry.CurrentUser, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");

        void ReadUninstallHive(RegistryKey hive, string subKeyPath)
        {
            try
            {
                using RegistryKey? key = hive.OpenSubKey(subKeyPath);
                if (key is null) return;

                foreach (string childName in key.GetSubKeyNames())
                {
                    try
                    {
                        using RegistryKey? child = key.OpenSubKey(childName);
                        string? displayName = child?.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(displayName)) continue;

                        if (!string.IsNullOrWhiteSpace(filter) &&
                            !displayName.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string version = child?.GetValue("DisplayVersion") as string ?? "";
                        long estKb = child?.GetValue("EstimatedSize") is int kb ? Math.Max(0, kb) : 0;
                        string? loc = child?.GetValue("InstallLocation") as string;
                        string? uninstall = child?.GetValue("UninstallString") as string;
                        apps.Add((displayName.Trim(), version.Trim(), estKb * 1024L, loc?.Trim(), uninstall?.Trim()));
                    }
                    catch { }
                }
            }
            catch { }
        }

        var distinct = apps
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.SizeBytes).First())
            .OrderByDescending(a => a.SizeBytes)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .Take(40)
            .ToList();

        if (distinct.Count == 0)
        {
            return new AgentToolResult(call.Id, call.ToolName, true, "No matching installed applications found in Uninstall registry.");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"Installed applications (showing {distinct.Count}):");
        foreach (var app in distinct)
        {
            string sizeStr = app.SizeBytes > 0 ? FormatBytes(app.SizeBytes) : "size unknown";
            string verStr = string.IsNullOrWhiteSpace(app.Version) ? string.Empty : $" v{app.Version}";
            string locStr = string.IsNullOrWhiteSpace(app.InstallLocation) ? string.Empty : $" | {app.InstallLocation}";
            string uninstStr = string.IsNullOrWhiteSpace(app.Uninstall) ? string.Empty : $" | Uninstall: {app.Uninstall}";
            sb.AppendLine($"- {app.Name}{verStr} ({sizeStr}){locStr}{uninstStr}");
        }

        return new AgentToolResult(call.Id, call.ToolName, true, sb.ToString().TrimEnd());
    }

    private static async Task<AgentToolResult> ExecuteOpenInExplorerAsync(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string path = GetString(root, "path") ?? string.Empty;
        FileActionExecutionResult result = await SafeFileActionExecutor.ExecuteAsync(
            new ProposedFileAction("open", FileActionKind.OpenInExplorer, "Open in Explorer", string.Empty, path, null, false),
            ct).ConfigureAwait(false);
        return new AgentToolResult(call.Id, call.ToolName, result.Success, result.Summary);
    }

    private static async Task<AgentToolResult> ExecuteMoveToRecycleBinAsync(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        IReadOnlyList<string> paths = GetStringArray(root, "paths");
        if (paths.Count == 0)
        {
            return new AgentToolResult(call.Id, call.ToolName, false, "No paths provided.");
        }

        ulong totalFreed = 0;
        int succeeded = 0;
        var messages = new List<string>();
        foreach (string p in paths)
        {
            FileActionExecutionResult res = await SafeFileActionExecutor.MoveToRecycleBinAsync(p, ct).ConfigureAwait(false);
            if (res.Success)
            {
                succeeded++;
                totalFreed += res.FreedBytes;
            }
            messages.Add(res.Summary);
        }

        return new AgentToolResult(
            call.Id,
            call.ToolName,
            succeeded > 0,
            string.Join(Environment.NewLine, messages),
            totalFreed);
    }

    private static async Task<AgentToolResult> ExecuteClearFolderContentsAsync(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string path = GetString(root, "path") ?? string.Empty;
        FileActionExecutionResult res = await SafeFileActionExecutor.ClearFolderContentsAsync(path, ct).ConfigureAwait(false);
        return new AgentToolResult(call.Id, call.ToolName, res.Success, res.Summary, res.FreedBytes);
    }

    private static async Task<AgentToolResult> ExecuteMoveOrRenameAsync(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string src = GetString(root, "sourcePath") ?? string.Empty;
        string dst = GetString(root, "destinationPath") ?? string.Empty;
        FileActionExecutionResult res = await SafeFileActionExecutor.MoveOrRenameAsync(src, dst, ct).ConfigureAwait(false);
        return new AgentToolResult(call.Id, call.ToolName, res.Success, res.Summary, res.FreedBytes);
    }

    private static async Task<AgentToolResult> ExecuteCompressToZipAsync(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string src = GetString(root, "sourcePath") ?? string.Empty;
        string? zipPath = GetString(root, "zipPath");
        bool recycleOriginal = GetBool(root, "recycleOriginal");
        FileActionExecutionResult res = await SafeFileActionExecutor.CompressToZipAsync(src, zipPath, recycleOriginal, ct).ConfigureAwait(false);
        return new AgentToolResult(call.Id, call.ToolName, res.Success, res.Summary, res.FreedBytes);
    }

    private static AgentToolResult ExecuteCreateDirectory(AgentToolCall call, JsonElement root)
    {
        string path = GetString(root, "path") ?? string.Empty;
        FileActionExecutionResult res = SafeFileActionExecutor.CreateDirectorySafe(path);
        return new AgentToolResult(call.Id, call.ToolName, res.Success, res.Summary);
    }

    private static async Task<AgentToolResult> ExecuteRunPowerShellAsync(AgentToolCall call, JsonElement root, CancellationToken ct)
    {
        string command = GetString(root, "command") ?? string.Empty;
        string? workingDir = GetString(root, "workingDirectory");
        bool elevated = GetBool(root, "elevated");
        int timeoutSeconds = GetInt(root, "timeoutSeconds", 120);

        FileActionExecutionResult res = await SafeFileActionExecutor.RunPowerShellAsync(
            command,
            workingDir,
            elevated,
            timeoutSeconds,
            ct).ConfigureAwait(false);

        string output = string.IsNullOrWhiteSpace(res.CommandOutput)
            ? res.Summary
            : $"{res.Summary}\n{res.CommandOutput}";

        return new AgentToolResult(call.Id, call.ToolName, res.Success, output, res.FreedBytes);
    }

    private static bool IsSensitivePreviewFilename(string fileName)
    {
        string lower = fileName.ToLowerInvariant();
        if (lower == ".env" || lower.StartsWith(".env.", StringComparison.Ordinal) ||
            lower == ".npmrc" || lower == ".pypirc" || lower == ".netrc" ||
            lower.StartsWith("id_rsa", StringComparison.Ordinal) ||
            lower.StartsWith("id_ed25519", StringComparison.Ordinal))
        {
            return true;
        }

        string ext = Path.GetExtension(lower);
        if (ext is ".pem" or ".key" or ".pfx" or ".p12" or ".kdbx")
        {
            return true;
        }

        return lower.Contains("secret", StringComparison.Ordinal) ||
               lower.Contains("credential", StringComparison.Ordinal) ||
               lower.Contains("apikey", StringComparison.Ordinal) ||
               lower.Contains("api_key", StringComparison.Ordinal);
    }

    private static string? TryComputePartialHash(string filePath)
    {
        try
        {
            byte[] buf = new byte[4096];
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.Read(buf, 0, buf.Length);
            return Convert.ToHexString(SHA256.HashData(buf.AsSpan(0, read)));
        }
        catch
        {
            return null;
        }
    }

    private static string? TryComputeFullSha256(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return Convert.ToHexString(SHA256.HashData(fs));
        }
        catch
        {
            return null;
        }
    }

    private static Regex WildcardToRegex(string pattern)
    {
        string regexPattern = "^" + Regex.Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return new Regex(regexPattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static JsonDocument ParseArgs(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return JsonDocument.Parse("{}");
        }

        try
        {
            return JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return JsonDocument.Parse("{}");
        }
    }

    private static string? GetString(JsonElement root, string prop)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(prop, out JsonElement el) &&
            el.ValueKind == JsonValueKind.String)
        {
            return el.GetString();
        }
        return null;
    }

    private static IReadOnlyList<string> GetStringArray(JsonElement root, string prop)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty(prop, out JsonElement el))
        {
            return Array.Empty<string>();
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            string? single = el.GetString();
            return string.IsNullOrWhiteSpace(single) ? Array.Empty<string>() : [single];
        }

        if (el.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<string>();
        }

        var list = new List<string>();
        foreach (JsonElement item in el.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? v = item.GetString();
                if (!string.IsNullOrWhiteSpace(v))
                {
                    list.Add(v);
                }
            }
        }
        return list;
    }

    private static int GetInt(JsonElement root, string prop, int defaultValue)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(prop, out JsonElement el) &&
            el.TryGetInt32(out int v))
        {
            return v;
        }
        return defaultValue;
    }

    private static double GetDouble(JsonElement root, string prop, double defaultValue)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(prop, out JsonElement el) &&
            el.TryGetDouble(out double v))
        {
            return v;
        }
        return defaultValue;
    }

    private static bool GetBool(JsonElement root, string prop)
    {
        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty(prop, out JsonElement el) &&
            el.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            return el.GetBoolean();
        }
        return false;
    }

    private static long SafeFileLength(FileInfo file)
    {
        try { return Math.Max(0L, file.Length); }
        catch { return 0L; }
    }

    private static DateTime SafeLastWriteUtc(FileSystemInfo entry)
    {
        try { return entry.LastWriteTimeUtc; }
        catch { return DateTime.MinValue; }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0L, bytes);
        int idx = 0;
        while (value >= 1024.0 && idx < units.Length - 1)
        {
            value /= 1024.0;
            idx++;
        }

        return idx == 0
            ? string.Format(CultureInfo.InvariantCulture, "{0:0} {1}", value, units[idx])
            : string.Format(CultureInfo.InvariantCulture, "{0:0.##} {1}", value, units[idx]);
    }
}
