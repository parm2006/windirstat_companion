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

    [Fact]
    public void LoadLaunchOptions_parses_cursor_coordinates_and_audit_mode()
    {
        string auditPath = Path.Combine(Path.GetTempPath(), $"WDA{Guid.NewGuid():N}.tmp");
        try
        {
            var auditContext = new WinDirStatAuditContext
            {
                SchemaVersion = 1,
                RootPath = @"C:\",
                RootName = "C:",
                TotalPhysicalSize = 1000,
                TopItems = []
            };
            File.WriteAllText(
                auditPath,
                JsonSerializer.Serialize(auditContext, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            LaunchOptions options = new LaunchContextLoader().LoadLaunchOptions(
                ["DiskAssistant.exe", "--audit", auditPath, "--cursor", "640,480", "--owner-hwnd", "123456"]);

            Assert.Equal(LaunchMode.DriveAudit, options.Mode);
            Assert.NotNull(options.AuditContext);
            Assert.Equal(640, options.CursorPhysicalX);
            Assert.Equal(480, options.CursorPhysicalY);
            Assert.Equal(123456, options.OwnerHwnd);
            Assert.False(File.Exists(auditPath));
        }
        finally
        {
            if (File.Exists(auditPath))
            {
                File.Delete(auditPath);
            }
        }
    }

    [Fact]
    public void LoadLaunchOptions_with_no_arguments_returns_standalone_general_mode()
    {
        LaunchOptions options = new LaunchContextLoader().LoadLaunchOptions(["DiskAssistant.exe"]);

        Assert.Equal(LaunchMode.SingleItem, options.Mode);
        Assert.True(options.IsStandaloneGeneralMode);
        Assert.NotNull(options.ItemMetadata);
        Assert.True(options.ItemMetadata.IsDirectory);
    }

    [Fact]
    public void LoadLaunchOptions_parses_sidepanel_scansync_and_selectsync_modes()
    {
        LaunchOptions sidePanel = new LaunchContextLoader().LoadLaunchOptions(
            ["DiskAssistant.exe", "--sidepanel", "--owner-hwnd", "98765"]);
        Assert.Equal(LaunchMode.SidePanel, sidePanel.Mode);
        Assert.Equal(98765, sidePanel.OwnerHwnd);
        Assert.False(sidePanel.FocusWindow);

        string auditPath = Path.Combine(Path.GetTempPath(), $"WDA{Guid.NewGuid():N}.tmp");
        string selectFile = Path.GetTempFileName();
        string selectContextPath = WriteContext(selectFile);
        try
        {
            var auditContext = new WinDirStatAuditContext
            {
                SchemaVersion = 1,
                RootPath = @"C:\",
                RootName = "C:",
                TotalPhysicalSize = 5000,
                TopItems = []
            };
            File.WriteAllText(
                auditPath,
                JsonSerializer.Serialize(auditContext, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

            LaunchOptions scanSync = new LaunchContextLoader().LoadLaunchOptions(
                ["DiskAssistant.exe", "--scan-sync", auditPath, "--owner-hwnd", "98765"]);
            Assert.Equal(LaunchMode.ScanSync, scanSync.Mode);
            Assert.NotNull(scanSync.AuditContext);
            Assert.False(scanSync.FocusWindow);
            Assert.False(File.Exists(auditPath));

            LaunchOptions selectSync = new LaunchContextLoader().LoadLaunchOptions(
                ["DiskAssistant.exe", "--select-sync", selectContextPath]);
            Assert.Equal(LaunchMode.SelectSync, selectSync.Mode);
            Assert.NotNull(selectSync.ItemMetadata);
            Assert.False(selectSync.FocusWindow);
            Assert.False(File.Exists(selectContextPath));
        }
        finally
        {
            if (File.Exists(auditPath)) File.Delete(auditPath);
            if (File.Exists(selectFile)) File.Delete(selectFile);
            if (File.Exists(selectContextPath)) File.Delete(selectContextPath);
        }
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
