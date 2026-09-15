using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class FileSystemItemClassifierTests
{
    [Theory]
    [InlineData(@"D:\ExampleUser\MyDocs\OneDrive\Videos\Roblox\recording.wmv", FileContentKind.Video)]
    [InlineData(@"D:\ExampleUser\MyDownloads\pixilart-sprite.png", FileContentKind.Image)]
    public void Classify_UserMedia_ReturnsLikelyUserContent(
        string path,
        FileContentKind expectedKind)
    {
        ItemClassification result = FileSystemItemClassifier.Classify(
            path,
            isDirectory: false);

        Assert.Equal(expectedKind, result.ContentKind);
        Assert.True(result.IsLikelyUserContent);
    }

    [Fact]
    public void Classify_ProgramFilesImage_DoesNotReturnUserContent()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "ExampleApp",
            "logo.png");

        ItemClassification result = FileSystemItemClassifier.Classify(
            path,
            isDirectory: false);

        Assert.False(result.IsLikelyUserContent);
    }
}
