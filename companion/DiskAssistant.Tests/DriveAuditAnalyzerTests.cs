using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class DriveAuditAnalyzerTests
{
    [Fact]
    public void Analyze_categorizes_items_and_calculates_safe_recoverable_bytes()
    {
        var context = new WinDirStatAuditContext
        {
            SchemaVersion = 1,
            RootPath = @"C:\",
            RootName = "Local Disk (C:)",
            TotalPhysicalSize = 50_000_000_000,
            TopItems =
            [
                new WinDirStatAuditItem
                {
                    FullPath = @"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache",
                    Name = "DXCache",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 4_000_000_000
                },
                new WinDirStatAuditItem
                {
                    FullPath = @"C:\Users\alexdev\Projects\app\node_modules",
                    Name = "node_modules",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 2_000_000_000
                },
                new WinDirStatAuditItem
                {
                    FullPath = @"C:\Windows\WinSxS",
                    Name = "WinSxS",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 14_000_000_000
                },
                new WinDirStatAuditItem
                {
                    FullPath = @"C:\Users\alexdev\AppData\Local\Docker\wsl",
                    Name = "wsl",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 8_000_000_000
                },
                new WinDirStatAuditItem
                {
                    FullPath = @"D:\Backups\raw-archive",
                    Name = "raw-archive",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 5_000_000_000
                }
            ]
        };

        DriveAuditReport report = DriveAuditAnalyzer.Analyze(context);

        Assert.Equal<ulong>(6_000_000_000, report.EstimatedRecoverableBytes);
        Assert.Equal(2, report.SafeToClean.Count);
        Assert.Single(report.OfficialTool);
        Assert.Single(report.Protected);
        Assert.Single(report.NeedsReview);
    }

    [Fact]
    public void BuildScrubbedAuditSummaryPrompt_redacts_usernames_before_cloud_call()
    {
        var context = new WinDirStatAuditContext
        {
            SchemaVersion = 1,
            RootPath = @"C:\Users\alexdev",
            RootName = "alexdev",
            TotalPhysicalSize = 6_000_000_000,
            TopItems =
            [
                new WinDirStatAuditItem
                {
                    FullPath = @"C:\Users\alexdev\AppData\Local\NVIDIA\DXCache",
                    Name = "DXCache",
                    ItemType = WinDirStatItemType.Directory,
                    PhysicalSize = 4_000_000_000
                }
            ]
        };

        DriveAuditReport report = DriveAuditAnalyzer.Analyze(context);
        string prompt = DriveAuditAnalyzer.BuildScrubbedAuditSummaryPrompt(
            report,
            new MetadataRedactor("alexdev", "DEVBOX-01"),
            redact: true);

        Assert.DoesNotContain("alexdev", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DXCache", prompt);
    }
}
