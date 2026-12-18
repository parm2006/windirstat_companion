using System.IO;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class KnownPathKnowledgeBaseTests
{
    [Fact]
    public void TryMatch_recognizes_winsxs_as_protected_with_dism_command()
    {
        FileSystemItemMetadata metadata = CreateMetadata(@"C:\Windows\WinSxS", isDirectory: true);

        KnownPathMatch? match = KnownPathKnowledgeBase.TryMatch(metadata);

        Assert.NotNull(match);
        Assert.Equal(DeletionConclusion.DoNotDelete, match.Conclusion);
        Assert.Equal(DeletionTarget.None, match.Target);
        Assert.Equal(SafeActionKind.CopyCommand, match.SafeAction.Kind);
        Assert.Contains("Dism.exe", match.SafeAction.TargetOrCommand);
    }

    [Fact]
    public void TryMatch_recognizes_nvidia_dxcache_as_contents_clearable()
    {
        FileSystemItemMetadata metadata = CreateMetadata(
            @"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache",
            isDirectory: true);

        KnownPathMatch? match = KnownPathKnowledgeBase.TryMatch(metadata);

        Assert.NotNull(match);
        Assert.Equal(DeletionConclusion.CanClearContents, match.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, match.Target);
        Assert.Equal(SafeActionKind.OpenInExplorer, match.SafeAction.Kind);
    }

    [Fact]
    public void TryMatch_recognizes_node_modules_and_user_temp()
    {
        KnownPathMatch? nodeMatch = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\Projects\web-app\node_modules", isDirectory: true));

        Assert.NotNull(nodeMatch);
        Assert.Equal(DeletionConclusion.CanDeleteSelectedItem, nodeMatch.Conclusion);
        Assert.Equal(DeletionTarget.SelectedFolder, nodeMatch.Target);
        Assert.Equal(SafeActionKind.CopyCommand, nodeMatch.SafeAction.Kind);

        KnownPathMatch? tempMatch = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\Temp", isDirectory: true));

        Assert.NotNull(tempMatch);
        Assert.Equal(DeletionConclusion.CanClearContents, tempMatch.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, tempMatch.Target);
    }

    [Fact]
    public void TryMatch_recognizes_docker_wsl_and_program_files_as_official_tool_only()
    {
        KnownPathMatch? dockerMatch = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\Docker\wsl", isDirectory: true));

        Assert.NotNull(dockerMatch);
        Assert.Equal(DeletionConclusion.UseOfficialCleanupMethod, dockerMatch.Conclusion);
        Assert.Contains("docker system prune", dockerMatch.SafeAction.TargetOrCommand);

        string pfDocker = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Docker",
            "Docker");

        KnownPathMatch? pfMatch = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(pfDocker, isDirectory: true));

        Assert.NotNull(pfMatch);
        Assert.Equal(DeletionConclusion.UseOfficialCleanupMethod, pfMatch.Conclusion);
        Assert.Equal(SafeActionKind.OpenInstalledApps, pfMatch.SafeAction.Kind);
        Assert.False(pfMatch.BypassLlm);
    }

    [Fact]
    public void TryMatch_returns_null_for_unknown_user_directory_and_windows_precedence_holds()
    {
        Assert.Null(KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"D:\Projects\custom-data-archive", isDirectory: true)));

        string windowsTemp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "Temp");

        DeletionGuidance guarded = ExplanationResponseHelper.BuildVerifiedGuidance(
            CreateMetadata(windowsTemp, isDirectory: true),
            new DeletionGuidance(
                DeletionLevel.SelectedItemMayBeDeleted,
                DeletionConclusion.CanDeleteSelectedItem,
                DeletionTarget.SelectedFolder,
                "Model claims safe",
                "Delete",
                [],
                [],
                []));

        Assert.Equal(DeletionConclusion.DoNotDelete, guarded.Conclusion);
        Assert.Equal(DeletionTarget.None, guarded.Target);
    }

    [Fact]
    public void TryMatch_recognizes_windows_installer_logs_minidump_recycle_bin_and_crash_dumps()
    {
        KnownPathMatch? installer = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Windows\Installer", isDirectory: true));

        Assert.NotNull(installer);
        Assert.Equal(DeletionLevel.NoDeletionRecommended, installer.Level);
        Assert.Equal(DeletionConclusion.DoNotDelete, installer.Conclusion);
        Assert.Equal(DeletionTarget.None, installer.Target);
        Assert.Equal(SafeActionKind.None, installer.SafeAction.Kind);

        KnownPathMatch? logs = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Windows\Logs", isDirectory: true));
        Assert.NotNull(logs);
        Assert.Equal(DeletionConclusion.DoNotDelete, logs.Conclusion);
        Assert.Equal(DeletionTarget.None, logs.Target);

        KnownPathMatch? minidump = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Windows\Minidump", isDirectory: true));
        Assert.NotNull(minidump);
        Assert.Equal(DeletionConclusion.DoNotDelete, minidump.Conclusion);
        Assert.Equal(DeletionTarget.None, minidump.Target);

        KnownPathMatch? recycleBin = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\$Recycle.Bin", isDirectory: true));
        Assert.NotNull(recycleBin);
        Assert.Equal(DeletionLevel.OfficialCleanupOnly, recycleBin.Level);
        Assert.Equal(DeletionConclusion.UseOfficialCleanupMethod, recycleBin.Conclusion);
        Assert.Equal(DeletionTarget.OfficialCleanupTool, recycleBin.Target);

        KnownPathMatch? crashDumps = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\CrashDumps", isDirectory: true));
        Assert.NotNull(crashDumps);
        Assert.Equal(DeletionConclusion.CanClearContents, crashDumps.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, crashDumps.Target);
    }

    [Fact]
    public void TryMatch_recognizes_gpu_and_gaming_paths()
    {
        KnownPathMatch? nvCache = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\NVIDIA\NV_Cache", isDirectory: true));
        Assert.NotNull(nvCache);
        Assert.Equal(DeletionConclusion.CanClearContents, nvCache.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, nvCache.Target);

        KnownPathMatch? steamShader = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Program Files (x86)\Steam\steamapps\shadercache", isDirectory: true));
        Assert.NotNull(steamShader);
        Assert.Equal(DeletionConclusion.CanClearContents, steamShader.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, steamShader.Target);

        KnownPathMatch? epicGames = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"D:\Epic Games\Fortnite", isDirectory: true));
        Assert.NotNull(epicGames);
        Assert.Equal(DeletionLevel.OfficialCleanupOnly, epicGames.Level);
        Assert.Equal(DeletionConclusion.UseOfficialCleanupMethod, epicGames.Conclusion);

        KnownPathMatch? minecraftAssets = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Roaming\.minecraft\assets", isDirectory: true));
        Assert.NotNull(minecraftAssets);
        Assert.Equal(DeletionConclusion.CanClearContents, minecraftAssets.Conclusion);

        KnownPathMatch? xboxGames = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"D:\XboxGames", isDirectory: true));
        Assert.NotNull(xboxGames);
        Assert.Equal(DeletionLevel.OfficialCleanupOnly, xboxGames.Level);
        Assert.Equal(DeletionConclusion.UseOfficialCleanupMethod, xboxGames.Conclusion);
    }

    [Fact]
    public void TryMatch_recognizes_dev_and_ai_paths()
    {
        KnownPathMatch? rustTarget = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\Projects\crate\target\debug", isDirectory: true));
        Assert.NotNull(rustTarget);
        Assert.Equal(DeletionConclusion.CanDeleteSelectedItem, rustTarget.Conclusion);
        Assert.Equal(DeletionTarget.SelectedFolder, rustTarget.Target);
        Assert.Equal(SafeActionKind.CopyCommand, rustTarget.SafeAction.Kind);

        KnownPathMatch? maven = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\.m2\repository", isDirectory: true));
        Assert.NotNull(maven);
        Assert.Equal(DeletionConclusion.CanClearContents, maven.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, maven.Target);

        KnownPathMatch? hfCache = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\.cache\huggingface", isDirectory: true));
        Assert.NotNull(hfCache);
        Assert.Equal(DeletionConclusion.CanClearContents, hfCache.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, hfCache.Target);

        KnownPathMatch? ollamaModels = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\.ollama\models", isDirectory: true));
        Assert.NotNull(ollamaModels);
        Assert.Equal(DeletionLevel.OfficialCleanupOnly, ollamaModels.Level);
        Assert.Equal(DeletionConclusion.UseOfficialCleanupMethod, ollamaModels.Conclusion);
        Assert.Equal(DeletionTarget.OfficialCleanupTool, ollamaModels.Target);
        Assert.Equal(SafeActionKind.CopyCommand, ollamaModels.SafeAction.Kind);

        KnownPathMatch? jetBrains = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\JetBrains\Rider2024.3\caches", isDirectory: true));
        Assert.NotNull(jetBrains);
        Assert.Equal(DeletionConclusion.CanClearContents, jetBrains.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, jetBrains.Target);

        KnownPathMatch? vsCodeCache = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Roaming\Code\Cache", isDirectory: true));
        Assert.NotNull(vsCodeCache);
        Assert.Equal(DeletionConclusion.CanClearContents, vsCodeCache.Conclusion);

        KnownPathMatch? vsCodeCachedData = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Roaming\Code\CachedData", isDirectory: true));
        Assert.NotNull(vsCodeCachedData);
        Assert.Equal(DeletionConclusion.CanClearContents, vsCodeCachedData.Conclusion);
    }

    [Fact]
    public void TryMatch_recognizes_browser_and_creative_caches()
    {
        KnownPathMatch? brave = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\BraveSoftware\Brave-Browser\User Data\Default\Cache", isDirectory: true));
        Assert.NotNull(brave);
        Assert.Equal(DeletionConclusion.CanClearContents, brave.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, brave.Target);

        KnownPathMatch? firefox = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Local\Mozilla\Firefox\Profiles\xyz.default-release\cache2", isDirectory: true));
        Assert.NotNull(firefox);
        Assert.Equal(DeletionConclusion.CanClearContents, firefox.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, firefox.Target);

        KnownPathMatch? adobe = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(@"C:\Users\alexdev\AppData\Roaming\Adobe\Common\Media Cache Files", isDirectory: true));
        Assert.NotNull(adobe);
        Assert.Equal(DeletionConclusion.CanClearContents, adobe.Conclusion);
        Assert.Equal(DeletionTarget.FolderContentsOnly, adobe.Target);
    }

    [Fact]
    public void BuildProposedActions_builds_clear_folder_and_move_to_recycle_bin_outside_protected_roots()
    {
        FileSystemItemMetadata cacheMeta = CreateMetadata(
            @"C:\Users\alexdev\.cache\huggingface",
            isDirectory: true,
            logicalSize: 4096);
        KnownPathMatch? cacheMatch = KnownPathKnowledgeBase.TryMatch(cacheMeta);
        DeletionGuidance cacheGuidance = KnownPathKnowledgeBase.BuildExplanation(cacheMatch!, cacheMeta).DeletionGuidance;

        IReadOnlyList<ProposedFileAction> cacheActions = KnownPathKnowledgeBase.BuildProposedActions(
            cacheMeta,
            cacheGuidance,
            cacheMatch);

        ProposedFileAction clearAction = Assert.Single(cacheActions);
        Assert.Equal(FileActionKind.ClearFolderContents, clearAction.Kind);
        Assert.Equal(@"C:\Users\alexdev\.cache\huggingface", clearAction.TargetPathOrCommandId);
        Assert.Equal(4096UL, clearAction.EstimatedBytes);
        Assert.False(clearAction.IsUndoableViaRecycleBin);

        FileSystemItemMetadata rustMeta = CreateMetadata(
            @"C:\Users\alexdev\Projects\app\target\debug",
            isDirectory: true,
            logicalSize: 8192);
        KnownPathMatch? rustMatch = KnownPathKnowledgeBase.TryMatch(rustMeta);
        DeletionGuidance rustGuidance = KnownPathKnowledgeBase.BuildExplanation(rustMatch!, rustMeta).DeletionGuidance;

        IReadOnlyList<ProposedFileAction> rustActions = KnownPathKnowledgeBase.BuildProposedActions(
            rustMeta,
            rustGuidance,
            rustMatch);

        ProposedFileAction recycleAction = Assert.Single(rustActions);
        Assert.Equal(FileActionKind.MoveToRecycleBin, recycleAction.Kind);
        Assert.Equal(@"C:\Users\alexdev\Projects\app\target\debug", recycleAction.TargetPathOrCommandId);
        Assert.Equal(8192UL, recycleAction.EstimatedBytes);
        Assert.True(recycleAction.IsUndoableViaRecycleBin);

        // Inside Windows or Program Files must never propose ClearFolderContents or MoveToRecycleBin.
        string windowsFolder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "SomeFolder");
        IReadOnlyList<ProposedFileAction> windowsActions = KnownPathKnowledgeBase.BuildProposedActions(
            CreateMetadata(windowsFolder, isDirectory: true),
            new DeletionGuidance(
                DeletionLevel.SelectedItemMayBeDeleted,
                DeletionConclusion.CanDeleteSelectedItem,
                DeletionTarget.SelectedFolder,
                "Synthetic permissive guidance",
                "Delete",
                [],
                [],
                []));
        Assert.Empty(windowsActions);

        string pfShaderCache = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "Steam",
            "steamapps",
            "shadercache");
        KnownPathMatch? pfShaderMatch = KnownPathKnowledgeBase.TryMatch(
            CreateMetadata(pfShaderCache, isDirectory: true));
        IReadOnlyList<ProposedFileAction> pfShaderActions = KnownPathKnowledgeBase.BuildProposedActions(
            CreateMetadata(pfShaderCache, isDirectory: true),
            KnownPathKnowledgeBase.BuildExplanation(pfShaderMatch!, CreateMetadata(pfShaderCache, isDirectory: true)).DeletionGuidance,
            pfShaderMatch);
        Assert.DoesNotContain(pfShaderActions, a => a.Kind == FileActionKind.ClearFolderContents);
    }

    [Theory]
    [InlineData(@"C:\Windows\WinSxS", "dism-component-cleanup")]
    [InlineData(@"C:\Windows\SoftwareDistribution\Download", "disk-cleanup")]
    [InlineData(@"C:\Users\alexdev\AppData\Local\Docker\wsl", "docker-system-prune")]
    [InlineData(@"C:\Users\alexdev\.nuget\packages", "nuget-locals-clear")]
    [InlineData(@"C:\Users\alexdev\AppData\Local\npm-cache", "npm-cache-clean")]
    [InlineData(@"C:\Users\alexdev\AppData\Local\pip\Cache", "pip-cache-purge")]
    [InlineData(@"C:\Users\alexdev\AppData\Local\uv\cache", "uv-cache-clean")]
    public void BuildProposedActions_maps_allowlisted_verified_commands(
        string path,
        string expectedCommandId)
    {
        FileSystemItemMetadata metadata = CreateMetadata(path, isDirectory: true);
        KnownPathMatch? match = KnownPathKnowledgeBase.TryMatch(metadata);
        Assert.NotNull(match);
        DeletionGuidance guidance = KnownPathKnowledgeBase.BuildExplanation(match, metadata).DeletionGuidance;

        IReadOnlyList<ProposedFileAction> actions = KnownPathKnowledgeBase.BuildProposedActions(
            metadata,
            guidance,
            match);

        Assert.Contains(
            actions,
            a => a.Kind == FileActionKind.RunVerifiedCommand &&
                 a.TargetPathOrCommandId == expectedCommandId);
    }

    [Fact]
    public void BuildProposedActions_includes_open_installed_apps_only_inside_program_files()
    {
        string pfApp = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "Contoso",
            "App");
        FileSystemItemMetadata pfMetadata = CreateMetadata(pfApp, isDirectory: true);
        KnownPathMatch? pfMatch = KnownPathKnowledgeBase.TryMatch(pfMetadata);
        DeletionGuidance pfGuidance = KnownPathKnowledgeBase.BuildExplanation(pfMatch!, pfMetadata).DeletionGuidance;

        IReadOnlyList<ProposedFileAction> pfActions = KnownPathKnowledgeBase.BuildProposedActions(
            pfMetadata,
            pfGuidance,
            pfMatch);

        ProposedFileAction appsAction = Assert.Single(pfActions);
        Assert.Equal(FileActionKind.OpenInstalledApps, appsAction.Kind);
        Assert.Equal("ms-settings:appsfeatures", appsAction.TargetPathOrCommandId);

        FileSystemItemMetadata ollamaMeta = CreateMetadata(
            @"C:\Users\alexdev\.ollama\models",
            isDirectory: true);
        KnownPathMatch? ollamaMatch = KnownPathKnowledgeBase.TryMatch(ollamaMeta);
        DeletionGuidance ollamaGuidance = KnownPathKnowledgeBase.BuildExplanation(ollamaMatch!, ollamaMeta).DeletionGuidance;

        IReadOnlyList<ProposedFileAction> ollamaActions = KnownPathKnowledgeBase.BuildProposedActions(
            ollamaMeta,
            ollamaGuidance,
            ollamaMatch);
        Assert.DoesNotContain(ollamaActions, a => a.Kind == FileActionKind.OpenInstalledApps);
    }

    private static FileSystemItemMetadata CreateMetadata(
        string fullPath,
        bool isDirectory,
        long? logicalSize = null) =>
        new(
            fullPath,
            Path.GetFileName(fullPath),
            isDirectory ? string.Empty : Path.GetExtension(fullPath),
            isDirectory,
            logicalSize ?? (isDirectory ? null : 1024),
            isDirectory ? FileAttributes.Directory : FileAttributes.Archive,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local);
}
