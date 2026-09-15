using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class LaunchContextLoaderTests
{
    [Fact]
    public void Load_uses_selected_path_from_context_argument()
    {
        string selectedPath = Path.GetTempFileName();
        string contextPath = WriteContext(selectedPath);

        try
        {
            FileSystemItemMetadata metadata = new LaunchContextLoader().Load(
                ["DiskAssistant.exe", "--context", contextPath]);

            Assert.Equal(Path.GetFullPath(selectedPath), metadata.FullPath);
            Assert.NotNull(metadata.WinDirStatContext);
            Assert.Equal<ulong>(4096, metadata.WinDirStatContext.PhysicalSize);
            Assert.False(File.Exists(contextPath));
        }
        finally
        {
            File.Delete(selectedPath);
            File.Delete(contextPath);
        }
    }

    [Fact]
    public void Load_keeps_positional_path_compatibility()
    {
        string selectedPath = Path.GetTempFileName();

        try
        {
            FileSystemItemMetadata metadata = new LaunchContextLoader().Load(
                ["DiskAssistant.exe", selectedPath]);

            Assert.Equal(Path.GetFullPath(selectedPath), metadata.FullPath);
            Assert.Null(metadata.WinDirStatContext);
        }
        finally
        {
            File.Delete(selectedPath);
        }
    }

    [Fact]
    public void Load_rejects_context_switch_without_file()
    {
        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => new LaunchContextLoader().Load(
                ["DiskAssistant.exe", "--context"]));

        Assert.Contains("context-file path", exception.Message);
    }

    private static string WriteContext(string selectedPath)
    {
        string contextPath = Path.Combine(
            Path.GetTempPath(),
            $"WDA{Guid.NewGuid():N}.tmp");

        var context = new WinDirStatSelectionContext
        {
            SchemaVersion = 1,
            FullPath = selectedPath,
            Name = Path.GetFileName(selectedPath),
            Extension = Path.GetExtension(selectedPath),
            ItemType = WinDirStatItemType.File,
            PhysicalSize = 4096,
            LogicalSize = 8192,
            FileCount = 0,
            FolderCount = 0,
            ItemCount = 0,
            ParentFraction = 0.25,
            AbsoluteFraction = 0.10,
            LastChangedUtc = DateTime.UnixEpoch,
            Attributes = (uint)FileAttributes.Archive,
            ScanComplete = true,
            ImmediateChildCount = 0,
            LargestChildren = []
        };

        File.WriteAllText(
            contextPath,
            JsonSerializer.Serialize(
                context,
                new JsonSerializerOptions(JsonSerializerDefaults.Web)));

        return contextPath;
    }
}
