using System.IO;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class ExplanationPromptBuilderTests
{
    [Fact]
    public void Build_DistinguishesCreationOpeningAndCurrentRequirement()
    {
        var metadata = new FileSystemItemMetadata(
            @"D:\ExampleUser\MyDownloads\pixilart-sprite.png",
            "pixilart-sprite.png",
            ".png",
            false,
            100,
            FileAttributes.Archive,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local,
            FileContentKind.Image,
            true);

        string prompt = ExplanationPromptBuilder.Build(metadata);

        Assert.Contains("likelyCreatedBy", prompt);
        Assert.Contains("openedBy", prompt);
        Assert.Contains("currentlyRequiredBy", prompt);
        Assert.Contains("parent folder suggests context", prompt,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Build_includes_verified_windirstat_scan_context()
    {
        var scanContext = new WinDirStatSelectionContext
        {
            SchemaVersion = 1,
            FullPath = @"C:\Data",
            Name = "Data",
            Extension = string.Empty,
            ItemType = WinDirStatItemType.Directory,
            PhysicalSize = 4096,
            LogicalSize = 8192,
            FileCount = 4,
            FolderCount = 2,
            ItemCount = 6,
            ParentFraction = 0.25,
            AbsoluteFraction = 0.10,
            ScanComplete = true,
            ImmediateChildCount = 0,
            LargestChildren = []
        };

        var metadata = new FileSystemItemMetadata(
            @"C:\Data",
            "Data",
            string.Empty,
            true,
            null,
            FileAttributes.Directory,
            DateTime.UnixEpoch,
            DateTime.UnixEpoch,
            CloudFileState.Local,
            WinDirStatContext: scanContext);

        string prompt = ExplanationPromptBuilder.Build(metadata);

        Assert.Contains("WinDirStatContext", prompt);
        Assert.Contains("\"PhysicalSize\": 4096", prompt);
        Assert.Contains("\"FileCount\": 4", prompt);
    }
}
