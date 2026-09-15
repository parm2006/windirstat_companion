using System.IO;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class SelectionContextReaderTests
{
    [Fact]
    public void ReadAndDelete_reads_valid_version_one_context()
    {
        string path = WriteContext(
            """
            {
              "schemaVersion": 1,
              "fullPath": "C:\\Data",
              "name": "Data",
              "extension": "",
              "itemType": "directory",
              "physicalSize": 4096,
              "logicalSize": 8192,
              "fileCount": 4,
              "folderCount": 2,
              "itemCount": 6,
              "parentFraction": 0.25,
              "absoluteFraction": 0.10,
              "lastChangedUtc": "2026-09-14T12:00:00Z",
              "attributes": 16,
              "scanComplete": true,
              "immediateChildCount": 1,
              "largestChildren": [
                {
                  "fullPath": "C:\\Data\\video.mp4",
                  "name": "video.mp4",
                  "itemType": "file",
                  "physicalSize": 3072,
                  "logicalSize": 3072,
                  "fileCount": 0,
                  "folderCount": 0,
                  "itemCount": 0,
                  "parentFraction": 0.75,
                  "absoluteFraction": 0.075
                }
              ],
              "futureField": "ignored"
            }
            """);

        WinDirStatSelectionContext context =
            SelectionContextReader.ReadAndDelete(path);

        Assert.Equal(1, context.SchemaVersion);
        Assert.Equal(@"C:\Data", context.FullPath);
        Assert.Equal(WinDirStatItemType.Directory, context.ItemType);
        Assert.Equal<ulong>(4096, context.PhysicalSize);
        Assert.Equal<ulong>(8192, context.LogicalSize);
        Assert.Single(context.LargestChildren);
        Assert.Equal(
            @"C:\Data\video.mp4",
            context.LargestChildren[0].FullPath);

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReadAndDelete_rejects_unsupported_schema_version()
    {
        string path = WriteContext(
            """
            {
              "schemaVersion": 2,
              "fullPath": "C:\\Data",
              "name": "Data",
              "extension": "",
              "itemType": "directory",
              "immediateChildCount": 0,
              "largestChildren": []
            }
            """);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SelectionContextReader.ReadAndDelete(path));

        Assert.Contains("schema version 2", exception.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReadAndDelete_rejects_more_than_twenty_children()
    {
        string children = string.Join(
            ",",
            Enumerable.Range(1, 21).Select(index =>
                $$"""
                {
                  "fullPath": "C:\\Data\\{{index}}.txt",
                  "name": "{{index}}.txt",
                  "itemType": "file"
                }
                """));

        string path = WriteContext(
            $$"""
            {
              "schemaVersion": 1,
              "fullPath": "C:\\Data",
              "name": "Data",
              "extension": "",
              "itemType": "directory",
              "immediateChildCount": 21,
              "largestChildren": [{{children}}]
            }
            """);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SelectionContextReader.ReadAndDelete(path));

        Assert.Contains("more than 20", exception.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReadAndDelete_rejects_missing_path()
    {
        string path = WriteContext(
            """
            {
              "schemaVersion": 1,
              "fullPath": "",
              "name": "Data",
              "extension": "",
              "itemType": "directory",
              "immediateChildCount": 0,
              "largestChildren": []
            }
            """);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SelectionContextReader.ReadAndDelete(path));

        Assert.Contains("path", exception.Message);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReadAndDelete_deletes_malformed_context_file()
    {
        string path = WriteContext("{ invalid json");

        Assert.Throws<InvalidDataException>(
            () => SelectionContextReader.ReadAndDelete(path));

        Assert.False(File.Exists(path));
    }

    [Fact]
    public void ReadAndDelete_rejects_non_WinDirStat_file_without_deleting_it()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"unrelated-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "important user data");

        try
        {
            InvalidDataException exception = Assert.Throws<InvalidDataException>(
                () => SelectionContextReader.ReadAndDelete(path));

            Assert.Contains("WinDirStat temporary context", exception.Message);
            Assert.True(File.Exists(path));
            Assert.Equal("important user data", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadAndDelete_rejects_oversized_context_before_reading_it()
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"WDA{Guid.NewGuid():N}.tmp");
        File.WriteAllBytes(
            path,
            new byte[SelectionContextReader.MaximumContextFileBytes + 1]);

        InvalidDataException exception = Assert.Throws<InvalidDataException>(
            () => SelectionContextReader.ReadAndDelete(path));

        Assert.Contains("too large", exception.Message);
        Assert.False(File.Exists(path));
    }

    private static string WriteContext(string json)
    {
        string path = Path.Combine(
            Path.GetTempPath(),
            $"WDA{Guid.NewGuid():N}.tmp");

        File.WriteAllText(path, json);
        return path;
    }
}
