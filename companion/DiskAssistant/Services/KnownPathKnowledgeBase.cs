using System.IO;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public static class KnownPathKnowledgeBase
{
    public static KnownPathMatch? TryMatch(FileSystemItemMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        return TryMatchPath(metadata.FullPath, metadata.IsDirectory);
    }

    public static KnownPathMatch? TryMatchPath(string fullPath, bool isDirectory)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return null;
        }

        string normalized = NormalizePath(fullPath);
        string name = Path.GetFileName(normalized);

        // 1. Protected Windows OS stores & system files
        if (ContainsPathSuffix(normalized, @"Windows\WinSxS") ||
            ContainsPathSegmentSequence(normalized, "Windows", "WinSxS"))
        {
            return new KnownPathMatch(
                Id: "windows-winsxs",
                DisplayName: "Windows Component Store",
                Category: "Protected",
                SourceLabel: "Microsoft Windows",
                Summary: "Windows Component Store holding system binaries, updates, and hardlinked OS files.",
                Purpose: "Much of its reported size is hardlinked to System32, and manual deletion can break Windows Update and system stability.",
                Importance: "high",
                Level: DeletionLevel.NoDeletionRecommended,
                Conclusion: DeletionConclusion.DoNotDelete,
                Target: DeletionTarget.None,
                GuidanceExplanation: "This item is inside the Windows directory. Do not remove it manually.",
                RecommendedAction: "Run DISM component cleanup in an elevated terminal instead of deleting files manually.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy DISM cmd",
                    "Dism.exe /Online /Cleanup-Image /StartComponentCleanup"));
        }

        if (ContainsPathSuffix(normalized, @"Windows\SoftwareDistribution\Download") ||
            ContainsPathSegmentSequence(normalized, "Windows", "SoftwareDistribution", "Download"))
        {
            return new KnownPathMatch(
                Id: "windows-update-download",
                DisplayName: "Windows Update Download Cache",
                Category: "Protected",
                SourceLabel: "Windows Update",
                Summary: "Stages downloaded Windows Update packages before and after installation.",
                Purpose: "Cleared safely through Windows Disk Cleanup or after stopping the Windows Update service.",
                Importance: "medium",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Inside the Windows directory; use Disk Cleanup (cleanmgr) rather than manual deletion.",
                RecommendedAction: "Run Windows Disk Cleanup as administrator to clear old Windows Update files.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy cleanmgr cmd",
                    "cleanmgr.exe"));
        }

        if (ContainsPathSegmentSequence(normalized, "Windows", "Installer"))
        {
            return new KnownPathMatch(
                Id: "windows-installer",
                DisplayName: "Windows Installer Cache",
                Category: "Protected",
                SourceLabel: "Microsoft Windows",
                Summary: "Protected Windows Installer database holding cached .msi and .msp packages.",
                Purpose: "Required by Windows Installer to repair, update, patch, and cleanly uninstall installed applications.",
                Importance: "high",
                Level: DeletionLevel.NoDeletionRecommended,
                Conclusion: DeletionConclusion.DoNotDelete,
                Target: DeletionTarget.None,
                GuidanceExplanation: "This item is inside Windows\\Installer. Never delete it manually because doing so breaks application repairs, updates, and uninstallers.",
                RecommendedAction: "Do not delete files in Windows\\Installer. Uninstall unneeded programs through Windows Installed Apps instead.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.None,
                    string.Empty,
                    string.Empty));
        }

        if (ContainsPathSegmentSequence(normalized, "Windows", "Logs"))
        {
            return new KnownPathMatch(
                Id: "windows-logs",
                DisplayName: "Windows Logs",
                Category: "Protected",
                SourceLabel: "Microsoft Windows",
                Summary: "System diagnostic, servicing (CBS/DISM), and Windows component log files.",
                Purpose: "Tracks Windows Update, servicing, and OS diagnostic events inside the Windows directory.",
                Importance: "medium",
                Level: DeletionLevel.NoDeletionRecommended,
                Conclusion: DeletionConclusion.DoNotDelete,
                Target: DeletionTarget.None,
                GuidanceExplanation: "This item is inside the Windows directory. Do not remove it manually.",
                RecommendedAction: "Use Windows Disk Cleanup or Storage Sense if old system logs need trimming.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (ContainsPathSegmentSequence(normalized, "Windows", "Minidump"))
        {
            return new KnownPathMatch(
                Id: "windows-minidump",
                DisplayName: "Windows Minidump",
                Category: "Protected",
                SourceLabel: "Microsoft Windows",
                Summary: "Small kernel crash dump files written after a Windows stop error (BSOD).",
                Purpose: "Used for diagnosing system crashes and driver faults; stored inside the protected Windows directory.",
                Importance: "medium",
                Level: DeletionLevel.NoDeletionRecommended,
                Conclusion: DeletionConclusion.DoNotDelete,
                Target: DeletionTarget.None,
                GuidanceExplanation: "This item is inside the Windows directory. Do not remove it manually.",
                RecommendedAction: "Use Windows Disk Cleanup (System error memory dump files) if you no longer need crash diagnostics.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (ContainsPathSegmentSequence(normalized, "$Recycle.Bin"))
        {
            return new KnownPathMatch(
                Id: "windows-recycle-bin",
                DisplayName: "Recycle Bin",
                Category: "OfficialTool",
                SourceLabel: "Microsoft Windows",
                Summary: "System-managed Recycle Bin store holding soft-deleted files and metadata.",
                Purpose: "Allows deleted user files to be restored until the Recycle Bin is emptied.",
                Importance: "medium",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Managed by Windows Shell; empty through Recycle Bin or Disk Cleanup rather than deleting $Recycle.Bin directly.",
                RecommendedAction: "Right-click Recycle Bin and choose 'Empty Recycle Bin', or use Windows Disk Cleanup.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (!isDirectory &&
            IsRootSystemPagingOrHibernateFile(normalized, name))
        {
            return new KnownPathMatch(
                Id: "windows-system-memory-file",
                DisplayName: name,
                Category: "Protected",
                SourceLabel: "Windows Kernel",
                Summary: $"Active Windows memory/power management file ({name}).",
                Purpose: "Managed directly by the Windows kernel for hibernation or virtual memory paging.",
                Importance: "high",
                Level: DeletionLevel.NoDeletionRecommended,
                Conclusion: DeletionConclusion.DoNotDelete,
                Target: DeletionTarget.None,
                GuidanceExplanation: "Windows locks and requires this system file; never delete it manually.",
                RecommendedAction: name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
                    ? "To reclaim hibernation space cleanly, disable hibernation via 'powercfg /h off' in an elevated prompt."
                    : "Adjust virtual memory paging size in Windows Advanced System Settings instead of deleting manually.",
                SafeAction: name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase)
                    ? new SafeActionDescriptor(SafeActionKind.CopyCommand, "Copy powercfg cmd", "powercfg /h off")
                    : new SafeActionDescriptor(SafeActionKind.None, string.Empty, string.Empty));
        }

        // Steam shader cache (may live under Program Files (x86)\Steam or a custom library)
        if (isDirectory && ContainsPathSegmentSequence(normalized, "steamapps", "shadercache"))
        {
            return new KnownPathMatch(
                Id: "steam-shader-cache",
                DisplayName: name,
                Category: "Cache",
                SourceLabel: "Steam",
                Summary: "Pre-compiled Vulkan and DirectX shader cache managed by Steam for installed games.",
                Purpose: "Reduces in-game shader stutter; Steam re-downloads or recompiles shaders if cleared.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Steam shader cache contents can be cleared while Steam and games are closed.",
                RecommendedAction: "Close Steam, then clear the contents inside this shadercache folder or disable Shader Pre-Caching in Steam Settings.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        // 2. Program Files (official uninstaller only)
        if (IsInsideProgramFiles(normalized))
        {
            return new KnownPathMatch(
                Id: "program-files",
                DisplayName: string.IsNullOrWhiteSpace(name) ? "Installed Application" : name,
                Category: "OfficialTool",
                SourceLabel: "Installed Application",
                Summary: "Application binaries or shared resources installed under Program Files.",
                Purpose: "Manual removal can leave broken shortcuts, services, and registry entries behind.",
                Importance: "high",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "This item belongs to an installed application location. Manual deletion may damage the application.",
                RecommendedAction: "Uninstall or repair via Windows Installed Apps or the application's built-in storage manager.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInstalledApps,
                    "Installed Apps",
                    "ms-settings:appsfeatures"),
                BypassLlm: false);
        }

        // 3. GPU & DirectX Shader Caches
        if (isDirectory &&
            (ContainsPathSegmentSequence(normalized, "NVIDIA", "DXCache") ||
             ContainsPathSegmentSequence(normalized, "NVIDIA", "GLCache") ||
             ContainsPathSegmentSequence(normalized, "NVIDIA", "NV_Cache") ||
             ContainsPathSegmentSequence(normalized, "AMD", "DxCache") ||
             ContainsPathSegmentSequence(normalized, "Intel", "ShaderCache") ||
             name.Equals("D3DSCache", StringComparison.OrdinalIgnoreCase)))
        {
            return new KnownPathMatch(
                Id: "gpu-shader-cache",
                DisplayName: name,
                Category: "Cache",
                SourceLabel: "Graphics Driver",
                Summary: "Stores compiled GPU shader caches generated by your graphics driver to reduce game and app stutter.",
                Purpose: "Clearing the contents frees space safely; apps and games automatically recompile needed shaders on next launch.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Compiled shader cache contents can be cleared while keeping the cache folder.",
                RecommendedAction: "Clear files inside this folder; skip any files currently locked by running apps.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        // 4. Temp & CrashDumps folders
        if (isDirectory &&
            (ContainsPathSegmentSequence(normalized, "AppData", "Local", "Temp") ||
             ContainsPathSegmentSequence(normalized, "Windows", "Temp")))
        {
            bool isWindowsTemp = ContainsPathSegmentSequence(normalized, "Windows", "Temp");
            return new KnownPathMatch(
                Id: isWindowsTemp ? "windows-temp" : "user-temp",
                DisplayName: "Temp",
                Category: "Cache",
                SourceLabel: "Windows / Apps",
                Summary: "Temporary scratch files written by installers, updaters, and running applications.",
                Purpose: "Old files left behind here can be cleared; Windows protects files currently held open by active processes.",
                Importance: "low",
                Level: isWindowsTemp ? DeletionLevel.NoDeletionRecommended : DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: isWindowsTemp ? DeletionConclusion.DoNotDelete : DeletionConclusion.CanClearContents,
                Target: isWindowsTemp ? DeletionTarget.None : DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: isWindowsTemp
                    ? "Inside the Windows directory. Use Disk Cleanup or Storage Sense to clear Windows Temp safely."
                    : "Temporary folder contents may be cleared; keep the Temp folder itself.",
                RecommendedAction: isWindowsTemp
                    ? "Use Windows Storage Sense or Disk Cleanup to clear system temp files."
                    : "Delete old files inside Temp and skip any locked files currently in use.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, "AppData", "Local", "CrashDumps"))
        {
            return new KnownPathMatch(
                Id: "user-crash-dumps",
                DisplayName: "CrashDumps",
                Category: "Cache",
                SourceLabel: "Windows Error Reporting",
                Summary: "Local user-mode crash dump (.dmp) files captured when desktop applications crash.",
                Purpose: "Only needed for debugging past app crashes; clearing contents frees space without affecting installed apps.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Local application crash dump contents may be cleared safely while keeping the CrashDumps folder.",
                RecommendedAction: "Clear .dmp files inside CrashDumps if you no longer need them for troubleshooting.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        // 5. Browser, Electron & Creative app caches
        if (isDirectory &&
            (ContainsPathSegmentSequence(normalized, "Google", "Chrome", "User Data") && IsCacheLeaf(name) ||
             ContainsPathSegmentSequence(normalized, "Microsoft", "Edge", "User Data") && IsCacheLeaf(name) ||
             ContainsPathSegmentSequence(normalized, "BraveSoftware", "Brave-Browser", "User Data") && IsCacheLeaf(name) ||
             ContainsPathSegmentSequence(normalized, "Mozilla", "Firefox", "Profiles") && name.Equals("cache2", StringComparison.OrdinalIgnoreCase) ||
             ContainsPathSegmentSequence(normalized, "discord", "Cache") ||
             ContainsPathSegmentSequence(normalized, "discord", "Code Cache") ||
             ContainsPathSegmentSequence(normalized, "Spotify", "Storage") ||
             ContainsPathSegmentSequence(normalized, "Spotify", "Data") ||
             ContainsPathSegmentSequence(normalized, "Code", "Cache") ||
             ContainsPathSegmentSequence(normalized, "Code", "CachedData")))
        {
            return new KnownPathMatch(
                Id: "app-web-cache",
                DisplayName: name,
                Category: "Cache",
                SourceLabel: "Browser / Desktop App",
                Summary: "Cached web assets, thumbnails, and compiled scripts stored to speed up page and app loads.",
                Purpose: "Can be cleared safely while the app is closed; the app re-downloads assets on demand.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Application cache contents can be safely cleared when the app is closed.",
                RecommendedAction: "Close the application first, then clear the contents inside this cache folder.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, "Adobe", "Common", "Media Cache Files"))
        {
            return new KnownPathMatch(
                Id: "creative-adobe-media-cache",
                DisplayName: name,
                Category: "Cache",
                SourceLabel: "Adobe Creative Cloud",
                Summary: "Conformed audio and video peak/media cache files created by Premiere Pro and After Effects.",
                Purpose: "Speeds up timeline scrubbing; Adobe regenerates needed cache files automatically when projects reopen.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Adobe media cache contents can be cleared safely when Adobe apps are closed.",
                RecommendedAction: "Close Premiere Pro / After Effects, then clear the contents of this cache folder (or use Media Cache preferences).",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        // 6. Docker WSL virtual disks
        if (ContainsPathSegmentSequence(normalized, "Docker", "wsl"))
        {
            return new KnownPathMatch(
                Id: "docker-wsl",
                DisplayName: name,
                Category: "OfficialTool",
                SourceLabel: "Docker Desktop",
                Summary: "WSL 2 virtual disk data storing Docker container images, volumes, and build caches.",
                Purpose: "Deleting files manually can corrupt Docker Desktop and lose local database volumes.",
                Importance: "high",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Use Docker's built-in prune commands so active volumes and WSL integration stay intact.",
                RecommendedAction: "Run 'docker system df' to inspect usage, then 'docker system prune' to clean unused images and build cache.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy prune cmd",
                    "docker system prune"));
        }

        // 7. Gaming libraries & caches
        if (isDirectory && ContainsPathSegmentSequence(normalized, "steamapps", "common"))
        {
            return new KnownPathMatch(
                Id: "steam-game",
                DisplayName: name,
                Category: "OfficialTool",
                SourceLabel: "Steam Library",
                Summary: "Installed Steam game files.",
                Purpose: "Removing files manually leaves Steam's appmanifest out of sync.",
                Importance: "medium",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Use Steam's Manage -> Uninstall option so Steam removes manifests and tracks free space properly.",
                RecommendedAction: "Uninstall through the Steam client rather than deleting the folder directly.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, "Epic Games"))
        {
            return new KnownPathMatch(
                Id: "epic-games",
                DisplayName: name,
                Category: "OfficialTool",
                SourceLabel: "Epic Games Launcher",
                Summary: "Installed Epic Games title or launcher library directory.",
                Purpose: "Manual removal can leave Epic Games Launcher manifests, prerequisites, and shortcuts out of sync.",
                Importance: "medium",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Use Epic Games Launcher's Uninstall option rather than deleting game folders manually.",
                RecommendedAction: "Uninstall through the Epic Games Launcher (Library -> ... -> Uninstall).",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, "XboxGames"))
        {
            return new KnownPathMatch(
                Id: "xbox-games",
                DisplayName: name,
                Category: "OfficialTool",
                SourceLabel: "Xbox / Microsoft Store",
                Summary: "Game packages installed through the Xbox app or Microsoft Store.",
                Purpose: "Registered with Windows Store / Gaming Services; manual deletion may leave package registrations broken.",
                Importance: "medium",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Uninstall Xbox / Microsoft Store games through the Xbox app or Windows Installed Apps.",
                RecommendedAction: "Open the Xbox app or Windows Installed Apps to uninstall games cleanly.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInstalledApps,
                    "Installed Apps",
                    "ms-settings:appsfeatures"));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, ".minecraft", "assets"))
        {
            return new KnownPathMatch(
                Id: "minecraft-assets",
                DisplayName: name,
                Category: "Cache",
                SourceLabel: "Minecraft Launcher",
                Summary: "Downloaded Minecraft sound, language, and resource asset objects.",
                Purpose: "Cached by the launcher and re-downloaded automatically on launch when missing; saves live in 'saves/'.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Minecraft asset cache contents can be cleared while keeping worlds and saves intact.",
                RecommendedAction: "Close Minecraft Launcher, then clear contents inside .minecraft\\assets if you need space.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        // 8. Developer artifacts, AI caches & package caches
        if (isDirectory && name.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
        {
            return new KnownPathMatch(
                Id: "dev-node-modules",
                DisplayName: "node_modules",
                Category: "DevArtifact",
                SourceLabel: "npm / Node.js",
                Summary: "Local JavaScript dependency tree installed for this project.",
                Purpose: "Can be deleted to reclaim space immediately and restored anytime with 'npm install' from package-lock.json.",
                Importance: "low",
                Level: DeletionLevel.SelectedItemMayBeDeleted,
                Conclusion: DeletionConclusion.CanDeleteSelectedItem,
                Target: DeletionTarget.SelectedFolder,
                GuidanceExplanation: "Reproducible project dependency folder; deleting it does not affect source files.",
                RecommendedAction: "Delete this folder if the project is inactive, and run 'npm install' later if needed.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy cleanup cmd",
                    $"Remove-Item -LiteralPath \"{normalized}\" -Recurse -Force"));
        }

        if (isDirectory &&
            (name.Equals(".venv", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("venv", StringComparison.OrdinalIgnoreCase) ||
             name.Equals("__pycache__", StringComparison.OrdinalIgnoreCase) ||
             name.Equals(".pytest_cache", StringComparison.OrdinalIgnoreCase)))
        {
            return new KnownPathMatch(
                Id: "dev-python-env",
                DisplayName: name,
                Category: "DevArtifact",
                SourceLabel: "Python Tooling",
                Summary: name.Contains("venv", StringComparison.OrdinalIgnoreCase)
                    ? "Isolated Python virtual environment containing installed packages."
                    : "Compiled Python bytecode or test cache generated automatically on run.",
                Purpose: "Reproducible from project dependencies (pyproject.toml / requirements.txt) or regenerated automatically.",
                Importance: "low",
                Level: DeletionLevel.SelectedItemMayBeDeleted,
                Conclusion: DeletionConclusion.CanDeleteSelectedItem,
                Target: DeletionTarget.SelectedFolder,
                GuidanceExplanation: "Reproducible Python environment or cache folder; source files live outside this folder.",
                RecommendedAction: name.Contains("venv", StringComparison.OrdinalIgnoreCase)
                    ? "Delete if you no longer actively run this environment; recreate with 'uv sync' or 'python -m venv'."
                    : "Safe to delete; Python recreates bytecode/test caches on the next run.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy cleanup cmd",
                    $"Remove-Item -LiteralPath \"{normalized}\" -Recurse -Force"));
        }

        if (isDirectory && ContainsPathSuffix(normalized, @"target\debug"))
        {
            return new KnownPathMatch(
                Id: "dev-rust-target-debug",
                DisplayName: @"target\debug",
                Category: "DevArtifact",
                SourceLabel: "Cargo (Rust)",
                Summary: "Rust Cargo debug build output directory containing intermediate artifacts and compiled crates.",
                Purpose: "Generated during 'cargo build' or 'cargo test' and fully reproducible from Cargo.toml / Cargo.lock.",
                Importance: "low",
                Level: DeletionLevel.SelectedItemMayBeDeleted,
                Conclusion: DeletionConclusion.CanDeleteSelectedItem,
                Target: DeletionTarget.SelectedFolder,
                GuidanceExplanation: "Reproducible Rust debug build directory; source code lives outside target\\debug.",
                RecommendedAction: "Delete target\\debug (or run 'cargo clean' in the project root) to reclaim build artifact space.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy cleanup cmd",
                    $"Remove-Item -LiteralPath \"{normalized}\" -Recurse -Force"));
        }

        if (isDirectory &&
            ContainsPathSegmentSequence(normalized, "AppData", "Local", "JetBrains") &&
            name.Equals("caches", StringComparison.OrdinalIgnoreCase))
        {
            return new KnownPathMatch(
                Id: "dev-jetbrains-caches",
                DisplayName: "JetBrains caches",
                Category: "Cache",
                SourceLabel: "JetBrains IDE",
                Summary: "Local IDE index, VFS, and symbol caches generated by a JetBrains IDE.",
                Purpose: "Speeds up code indexing and search; the IDE rebuilds caches automatically on next startup.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "JetBrains IDE cache contents can be cleared safely while the IDE is closed.",
                RecommendedAction: "Close the JetBrains IDE (or use File -> Invalidate Caches), then clear contents inside this caches folder.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, ".cache", "huggingface"))
        {
            return new KnownPathMatch(
                Id: "ai-huggingface-cache",
                DisplayName: name,
                Category: "Cache",
                SourceLabel: "Hugging Face",
                Summary: "Locally cached Hugging Face model weights, tokenizers, and datasets.",
                Purpose: "Avoids re-downloading models across runs; missing files re-download automatically when next loaded.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Hugging Face cache contents can be cleared safely when no training or inference job is running.",
                RecommendedAction: "Clear contents inside this cache directory (or delete unused model subdirectories in hub\\).",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.OpenInExplorer,
                    "Open in Explorer",
                    normalized));
        }

        if (isDirectory && ContainsPathSegmentSequence(normalized, ".ollama", "models"))
        {
            return new KnownPathMatch(
                Id: "ai-ollama-models",
                DisplayName: name,
                Category: "OfficialTool",
                SourceLabel: "Ollama",
                Summary: "Local Ollama model manifest and blob storage.",
                Purpose: "Managed by Ollama's local registry; removing blobs manually can leave model manifests out of sync.",
                Importance: "medium",
                Level: DeletionLevel.OfficialCleanupOnly,
                Conclusion: DeletionConclusion.UseOfficialCleanupMethod,
                Target: DeletionTarget.OfficialCleanupTool,
                GuidanceExplanation: "Use Ollama CLI commands so manifests and blob files stay consistent.",
                RecommendedAction: "Run 'ollama list' to inspect downloaded models and 'ollama rm <model>' to remove unused ones.",
                SafeAction: new SafeActionDescriptor(
                    SafeActionKind.CopyCommand,
                    "Copy ollama list",
                    "ollama list"));
        }

        if (isDirectory &&
            (ContainsPathSegmentSequence(normalized, ".gradle", "caches") ||
             ContainsPathSegmentSequence(normalized, ".nuget", "packages") ||
             ContainsPathSegmentSequence(normalized, ".m2", "repository") ||
             ContainsPathSegmentSequence(normalized, "pip", "Cache") ||
             ContainsPathSegmentSequence(normalized, "uv", "cache") ||
             ContainsPathSegmentSequence(normalized, "npm-cache") ||
             ContainsPathSegmentSequence(normalized, ".cargo", "registry", "cache")))
        {
            string tool = normalized.Contains("gradle", StringComparison.OrdinalIgnoreCase) ? "Gradle" :
                normalized.Contains("nuget", StringComparison.OrdinalIgnoreCase) ? "NuGet" :
                ContainsPathSegmentSequence(normalized, ".m2", "repository") ? "Maven" :
                normalized.Contains("cargo", StringComparison.OrdinalIgnoreCase) ? "Cargo (Rust)" :
                normalized.Contains("npm-cache", StringComparison.OrdinalIgnoreCase) ? "npm" : "Python (pip/uv)";

            string? command = tool switch
            {
                "NuGet" => "dotnet nuget locals all --clear",
                "npm" => "npm cache clean --force",
                "Python (pip/uv)" when normalized.Contains("uv", StringComparison.OrdinalIgnoreCase) => "uv cache clean",
                "Python (pip/uv)" => "pip cache purge",
                _ => null
            };

            return new KnownPathMatch(
                Id: "dev-package-cache",
                DisplayName: name,
                Category: "DevArtifact",
                SourceLabel: $"{tool} Package Cache",
                Summary: $"Shared local package download cache maintained by {tool}.",
                Purpose: "Reduces network downloads across builds; clearing it only causes packages to re-download when next needed.",
                Importance: "low",
                Level: DeletionLevel.FolderContentsMayBeCleared,
                Conclusion: DeletionConclusion.CanClearContents,
                Target: DeletionTarget.FolderContentsOnly,
                GuidanceExplanation: "Global developer package cache contents can be cleared safely.",
                RecommendedAction: command is not null
                    ? $"Clear via '{command}' or clear the contents of this cache directory."
                    : "Clear the contents of this cache directory while builds are not running.",
                SafeAction: command is not null
                    ? new SafeActionDescriptor(SafeActionKind.CopyCommand, "Copy cleanup cmd", command)
                    : new SafeActionDescriptor(SafeActionKind.OpenInExplorer, "Open in Explorer", normalized));
        }

        return null;
    }

    public static FileExplanation BuildExplanation(
        KnownPathMatch match,
        FileSystemItemMetadata metadata,
        WindowsEnrichedFacts? enriched = null)
    {
        ArgumentNullException.ThrowIfNull(match);
        ArgumentNullException.ThrowIfNull(metadata);

        string sourceLabel = !string.IsNullOrWhiteSpace(enriched?.Publisher)
            ? $"{enriched.Publisher} ({match.SourceLabel})"
            : match.SourceLabel;

        List<string> evidence =
        [
            $"Matched local rule '{match.Id}' ({match.Category}).",
            $"Path: {metadata.FullPath}"
        ];

        if (!string.IsNullOrWhiteSpace(enriched?.ProductName))
        {
            evidence.Add($"PE Product: {enriched.ProductName} {enriched.FileVersion}".Trim());
        }

        return new FileExplanation(
            Summary: match.Summary,
            Purpose: match.Purpose,
            Importance: match.Importance,
            LikelyCreatedBy: sourceLabel,
            OpenedBy: metadata.IsDirectory ? "Owning runtime or File Explorer" : "Owning application",
            CurrentlyRequiredBy: match.Conclusion == DeletionConclusion.DoNotDelete
                ? "Operating system / active services"
                : "No live dependency proven from metadata",
            Evidence: evidence,
            Uncertainty: "Instant local KB match (no LLM call required). Ask a follow-up question to inspect further.",
            DeletionGuidance: new DeletionGuidance(
                Level: match.Level,
                Conclusion: match.Conclusion,
                Target: match.Target,
                Explanation: match.GuidanceExplanation,
                RecommendedAction: match.RecommendedAction,
                PossibleEffects: [],
                Evidence: [$"Matched verified rule '{match.DisplayName}'."],
                Sources: []));
    }

    public static SafeActionDescriptor ResolveSafeAction(
        FileSystemItemMetadata metadata,
        DeletionGuidance guidance,
        KnownPathMatch? match = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(guidance);

        if (match is not null && match.SafeAction.Kind != SafeActionKind.None)
        {
            return match.SafeAction;
        }

        if (guidance.Conclusion == DeletionConclusion.UseOfficialCleanupMethod ||
            guidance.Target == DeletionTarget.OfficialCleanupTool)
        {
            return new SafeActionDescriptor(
                SafeActionKind.OpenInstalledApps,
                "Installed Apps",
                "ms-settings:appsfeatures");
        }

        if (guidance.Conclusion == DeletionConclusion.DoNotDelete)
        {
            return new SafeActionDescriptor(
                SafeActionKind.None,
                string.Empty,
                string.Empty);
        }

        return new SafeActionDescriptor(
            SafeActionKind.OpenInExplorer,
            "Open in Explorer",
            metadata.FullPath);
    }

    public static IReadOnlyList<ProposedFileAction> BuildProposedActions(
        FileSystemItemMetadata metadata,
        DeletionGuidance guidance,
        KnownPathMatch? match = null)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(guidance);

        string normalizedPath = NormalizePath(metadata.FullPath);
        bool isInsideWindows = IsInsideWindows(normalizedPath);
        bool isInsideProgramFiles = IsInsideProgramFiles(normalizedPath);
        ulong? estimatedBytes = metadata.LogicalSize is >= 0
            ? (ulong)metadata.LogicalSize.Value
            : metadata.WinDirStatContext?.LogicalSize;

        var actions = new List<ProposedFileAction>();

        if (guidance.Target == DeletionTarget.FolderContentsOnly &&
            metadata.IsDirectory &&
            !isInsideWindows &&
            !isInsideProgramFiles)
        {
            actions.Add(new ProposedFileAction(
                Id: "clear-folder-contents",
                Kind: FileActionKind.ClearFolderContents,
                Title: "Clear folder contents",
                Description: $"Remove items inside '{metadata.Name}' while keeping the directory itself.",
                TargetPathOrCommandId: normalizedPath,
                EstimatedBytes: estimatedBytes,
                IsUndoableViaRecycleBin: false));
        }

        if (guidance.Target is DeletionTarget.SelectedFolder or DeletionTarget.SelectedFile &&
            !isInsideWindows &&
            !isInsideProgramFiles)
        {
            actions.Add(new ProposedFileAction(
                Id: "move-to-recycle-bin",
                Kind: FileActionKind.MoveToRecycleBin,
                Title: "Move to Recycle Bin",
                Description: $"Move '{metadata.Name}' to the Windows Recycle Bin.",
                TargetPathOrCommandId: normalizedPath,
                EstimatedBytes: estimatedBytes,
                IsUndoableViaRecycleBin: true));
        }

        string? commandId = ResolveAllowlistedCommandId(match);
        if (commandId is not null)
        {
            actions.Add(new ProposedFileAction(
                Id: $"run-{commandId}",
                Kind: FileActionKind.RunVerifiedCommand,
                Title: GetVerifiedCommandTitle(commandId),
                Description: match!.RecommendedAction,
                TargetPathOrCommandId: commandId,
                EstimatedBytes: null,
                IsUndoableViaRecycleBin: false));
        }

        if (guidance.Target == DeletionTarget.OfficialCleanupTool && isInsideProgramFiles)
        {
            actions.Add(new ProposedFileAction(
                Id: "open-installed-apps",
                Kind: FileActionKind.OpenInstalledApps,
                Title: "Open Installed Apps",
                Description: "Open Windows Installed Apps settings to uninstall or repair this application safely.",
                TargetPathOrCommandId: "ms-settings:appsfeatures",
                EstimatedBytes: null,
                IsUndoableViaRecycleBin: false));
        }

        return actions;
    }

    private static string? ResolveAllowlistedCommandId(KnownPathMatch? match)
    {
        if (match is null)
        {
            return null;
        }

        return match.Id switch
        {
            "windows-winsxs" => "dism-component-cleanup",
            "windows-update-download" => "disk-cleanup",
            "docker-wsl" => "docker-system-prune",
            "dev-package-cache" => match.SafeAction.TargetOrCommand switch
            {
                var cmd when cmd.Contains("nuget", StringComparison.OrdinalIgnoreCase) => "nuget-locals-clear",
                var cmd when cmd.Contains("npm", StringComparison.OrdinalIgnoreCase) => "npm-cache-clean",
                var cmd when cmd.Contains("pip", StringComparison.OrdinalIgnoreCase) => "pip-cache-purge",
                var cmd when cmd.Contains("uv", StringComparison.OrdinalIgnoreCase) => "uv-cache-clean",
                _ => null
            },
            _ => null
        };
    }

    private static string GetVerifiedCommandTitle(string commandId) =>
        commandId switch
        {
            "dism-component-cleanup" => "Run DISM component cleanup",
            "disk-cleanup" => "Run Disk Cleanup",
            "docker-system-prune" => "Run Docker system prune",
            "nuget-locals-clear" => "Clear NuGet local caches",
            "npm-cache-clean" => "Clean npm cache",
            "pip-cache-purge" => "Purge pip cache",
            "uv-cache-clean" => "Clean uv cache",
            _ => $"Run {commandId}"
        };

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch
        {
            return path.Trim().TrimEnd('\\', '/');
        }
    }

    private static bool IsRootSystemPagingOrHibernateFile(string normalized, string name)
    {
        if (!name.Equals("hiberfil.sys", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("pagefile.sys", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("swapfile.sys", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string? dir = Path.GetDirectoryName(normalized);
        return !string.IsNullOrEmpty(dir) && dir.Length <= 3;
    }

    private static bool IsInsideWindows(string normalizedPath)
    {
        string windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return IsUnderDirectory(normalizedPath, windows);
    }

    private static bool IsInsideProgramFiles(string normalizedPath)
    {
        string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return IsUnderDirectory(normalizedPath, pf) || IsUnderDirectory(normalizedPath, pf86);
    }

    private static bool IsUnderDirectory(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        string trimmedDir = Path.TrimEndingDirectorySeparator(directory);
        return path.Equals(trimmedDir, StringComparison.OrdinalIgnoreCase) ||
               path.StartsWith(trimmedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCacheLeaf(string name) =>
        name.Equals("Cache", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Code Cache", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("GPUCache", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Service Worker", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsPathSuffix(string normalizedPath, string suffix)
    {
        string normalizedSuffix = suffix.Replace('/', '\\').Trim('\\');
        return normalizedPath.EndsWith("\\" + normalizedSuffix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsPathSegmentSequence(string normalizedPath, params string[] segments)
    {
        if (segments.Length == 0)
        {
            return false;
        }

        string[] parts = normalizedPath.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length < segments.Length)
        {
            return false;
        }

        for (int i = 0; i <= parts.Length - segments.Length; i++)
        {
            bool allMatch = true;
            for (int j = 0; j < segments.Length; j++)
            {
                if (!parts[i + j].Equals(segments[j], StringComparison.OrdinalIgnoreCase))
                {
                    allMatch = false;
                    break;
                }
            }

            if (allMatch)
            {
                return true;
            }
        }

        return false;
    }
}
