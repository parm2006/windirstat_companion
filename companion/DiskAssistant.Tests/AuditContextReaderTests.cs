using System.IO;
using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class AuditContextReaderTests
{
    [Fact]
    public void ReadAndDelete_reads_valid_audit_context_and_deletes_temp_file()
    {
        string path = Path.Combine(Path.GetTempPath(), $"WDA{Guid.NewGuid():N}.tmp");
        try
        {
            var context = new WinDirStatAuditContext
            {
                SchemaVersion = 1,
                RootPath = @"C:\",
                RootName = "Local Disk (C:)",
                TotalPhysicalSize = 100_000_000,
                TotalLogicalSize = 110_000_000,
                TotalFiles = 1200,
                TotalFolders = 150,
                TopItems =
                [
                    new WinDirStatAuditItem
                    {
                        FullPath = @"C:\Windows\WinSxS",
                        Name = "WinSxS",
                        ItemType = WinDirStatItemType.Directory,
                        PhysicalSize = 14_000_000,
                        LogicalSize = 14_000_000,
                        FileCount = 100,
                        FolderCount = 20,
                        AbsoluteFraction = 0.14
                    }
                ]
            };

            File.WriteAllText(path, JsonSerializer.Serialize(context, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            WinDirStatAuditContext loaded = AuditContextReader.ReadAndDelete(path);

            Assert.Equal(@"C:\", loaded.RootPath);
            Assert.Single(loaded.TopItems);
            Assert.False(File.Exists(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void ReadAndDelete_rejects_more_than_forty_items()
    {
        string path = Path.Combine(Path.GetTempPath(), $"WDA{Guid.NewGuid():N}.tmp");
        try
        {
            var items = Enumerable.Range(0, 41)
                .Select(i => new WinDirStatAuditItem
                {
                    FullPath = $@"C:\Data\Folder{i}",
                    Name = $"Folder{i}",
                    ItemType = WinDirStatItemType.Directory
                })
                .ToArray();

            var context = new WinDirStatAuditContext
            {
                SchemaVersion = 1,
                RootPath = @"C:\",
                RootName = "C:",
                TopItems = items
            };

            File.WriteAllText(path, JsonSerializer.Serialize(context, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            Assert.Throws<InvalidDataException>(() => AuditContextReader.ReadAndDelete(path));
        }
        finally
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}
