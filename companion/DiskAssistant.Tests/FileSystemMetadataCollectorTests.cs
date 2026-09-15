using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class FileSystemMetadataCollectorTests : IDisposable
{
    private readonly string testDirectory = Path.Combine(
        Path.GetTempPath(), $"DiskAssistantTests-{Guid.NewGuid():N}");

    public FileSystemMetadataCollectorTests()
    {
        Directory.CreateDirectory(testDirectory);
    }

    [Fact]
    public void Collect_File_ReturnsFileMetadata()
    {
        string path = Path.Combine(testDirectory, "index.db");
        File.WriteAllBytes(path, new byte[1536]);

        var metadata = new FileSystemMetadataCollector().Collect(path);

        Assert.Equal(Path.GetFullPath(path), metadata.FullPath);
        Assert.Equal("index.db", metadata.Name);
        Assert.Equal(".db", metadata.Extension);
        Assert.False(metadata.IsDirectory);
        Assert.Equal(1536, metadata.LogicalSize);
        Assert.Equal(CloudFileState.Local, metadata.CloudState);
    }

    [Fact]
    public void Collect_Directory_DoesNotRecursivelyCalculateSize()
    {
        File.WriteAllBytes(Path.Combine(testDirectory, "large.bin"), new byte[4096]);

        var metadata = new FileSystemMetadataCollector().Collect(testDirectory);

        Assert.True(metadata.IsDirectory);
        Assert.Null(metadata.LogicalSize);
        Assert.Equal(string.Empty, metadata.Extension);
    }

    [Fact]
    public void Collect_MissingPath_ThrowsFileNotFoundException()
    {
        string path = Path.Combine(testDirectory, "missing.file");

        var exception = Assert.Throws<FileNotFoundException>(
            () => new FileSystemMetadataCollector().Collect(path));

        Assert.Equal(path, exception.FileName);
    }

    public void Dispose()
    {
        Directory.Delete(testDirectory, recursive: true);
    }
}
