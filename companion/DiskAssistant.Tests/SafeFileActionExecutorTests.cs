using System.Diagnostics;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class SafeFileActionExecutorTests : IDisposable
{
    private readonly string testDirectory = Path.Combine(
        Path.GetTempPath(), $"DiskAssistantSafeActionTests-{Guid.NewGuid():N}");

    public SafeFileActionExecutorTests()
    {
        Directory.CreateDirectory(testDirectory);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"C:\")]
    [InlineData("C:/")]
    [InlineData(@"D:\")]
    [InlineData(@"C:\$Recycle.Bin")]
    [InlineData(@"D:\$Recycle.Bin\S-1-5-21")]
    [InlineData(@"C:\hiberfil.sys")]
    [InlineData(@"C:\pagefile.sys")]
    [InlineData(@"C:\swapfile.sys")]
    [InlineData(@"\\server\share\file.txt")]
    [InlineData(@"\\?\UNC\server\share\file.txt")]
    [InlineData(@"//server/share/file.txt")]
    [InlineData(@"\\.\PhysicalDrive0")]
    [InlineData(@"\\?\C:\Windows\System32")]
    [InlineData(@"..\..\Windows\System32")]
    [InlineData(@".\temp.txt")]
    [InlineData(@"\Windows\System32")]
    [InlineData(@"C:Windows\System32")]
    [InlineData(@"C:\Users\sample\..\..\Windows\System32")]
    [InlineData(@"D:\Windows\System32\ntoskrnl.exe")]
    [InlineData(@"S:\EFI\Microsoft\Boot\bootmgfw.efi")]
    [InlineData(@"C:\Boot\BCD")]
    [InlineData(@"C:\Recovery\WindowsRE\Winre.wim")]
    [InlineData(@"C:\System Volume Information")]
    [InlineData(@"C:\bootmgr")]
    [InlineData(@"C:\$MFT")]
    [InlineData(@"C:\ProgramData")]
    [InlineData(@"C:\Users")]
    [InlineData(@"C:\Users\Alice")]
    [InlineData(@"C:\Users\Alice\NTUSER.DAT")]
    [InlineData(@"C:\Users\Alice\.ssh\id_ed25519")]
    [InlineData(@"C:\Users\Alice\AppData\Local")]
    public void IsProtectedPath_StaticAndRootTargets_ReturnsTrue(string? path)
    {
        Assert.True(SafeFileActionExecutor.IsProtectedPath(path));
    }

    [Fact]
    public void IsProtectedPath_SpecialWindowsDirectories_ReturnsTrue()
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        string microsoftProgramData = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Microsoft");

        Assert.True(SafeFileActionExecutor.IsProtectedPath(windowsDir));
        Assert.True(SafeFileActionExecutor.IsProtectedPath(Path.Combine(windowsDir, "System32")));
        Assert.True(SafeFileActionExecutor.IsProtectedPath(programFiles));
        Assert.True(SafeFileActionExecutor.IsProtectedPath(Path.Combine(programFiles, "Common Files")));
        Assert.True(SafeFileActionExecutor.IsProtectedPath(programFilesX86));
        Assert.True(SafeFileActionExecutor.IsProtectedPath(microsoftProgramData));
        Assert.True(SafeFileActionExecutor.IsProtectedPath(Path.Combine(microsoftProgramData, "Windows")));
    }

    [Fact]
    public void IsProtectedPath_TempAndPrefixSimilarPaths_ReturnsFalse()
    {
        string driveRoot = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? @"C:\";
        string windowsLookalike = Path.Combine(driveRoot, "WindowsBackup", "logs");
        string nonRootPagefile = Path.Combine(testDirectory, "pagefile.sys");

        Assert.False(SafeFileActionExecutor.IsProtectedPath(testDirectory));
        Assert.False(SafeFileActionExecutor.IsProtectedPath(windowsLookalike));
        Assert.False(SafeFileActionExecutor.IsProtectedPath(nonRootPagefile));
        Assert.False(SafeFileActionExecutor.IsProtectedPath(@"C:\Users\Alice\AppData\Local\Temp\x.tmp"));
        Assert.False(SafeFileActionExecutor.IsProtectedPath(@"C:\Users\Alice\Downloads\a.zip"));
        Assert.False(SafeFileActionExecutor.IsProtectedPath(@"C:\BootcampNotes\a.pdf"));
        Assert.False(SafeFileActionExecutor.IsProtectedPath(@"C:\Users\Bob\Downloads\NTUSER.DAT.bak"));
    }

    [Fact]
    public void IsProtectedPath_JunctionToSystem32_ReturnsTrueForJunctionAndChild()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"DiskAssistantJunctionTest-{Guid.NewGuid():N}");
        string junctionPath = Path.Combine(tempRoot, "junc_sys32");
        string system32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32");

        Directory.CreateDirectory(tempRoot);
        try
        {
            RunCmd($"/c mklink /J \"{junctionPath}\" \"{system32}\"");

            Assert.True(SafeFileActionExecutor.IsProtectedPath(junctionPath));
            Assert.True(SafeFileActionExecutor.IsProtectedPath(Path.Combine(junctionPath, "kernel32.dll")));
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                RunCmd($"/c rmdir \"{junctionPath}\"");
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void IsProtectedPath_BenignJunctionToTempDirectory_ReturnsFalseForJunctionAndChild()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), $"DiskAssistantJunctionTest-{Guid.NewGuid():N}");
        string targetDir = Path.Combine(tempRoot, "target");
        string childFile = Path.Combine(targetDir, "sample.tmp");
        string junctionPath = Path.Combine(tempRoot, "junc_benign");

        Directory.CreateDirectory(targetDir);
        File.WriteAllText(childFile, "ok");
        try
        {
            RunCmd($"/c mklink /J \"{junctionPath}\" \"{targetDir}\"");

            Assert.False(SafeFileActionExecutor.IsProtectedPath(junctionPath));
            Assert.False(SafeFileActionExecutor.IsProtectedPath(Path.Combine(junctionPath, "sample.tmp")));
        }
        finally
        {
            if (Directory.Exists(junctionPath))
            {
                RunCmd($"/c rmdir \"{junctionPath}\"");
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void RunCmd(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        });
        Assert.NotNull(process);
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"cmd.exe {arguments} failed ({process.ExitCode}): {process.StandardError.ReadToEnd()}");
    }

    [Theory]
    [InlineData(@"Remove-Item -Recurse -Force C:\Windows", true)]
    [InlineData(@"Remove-Item -Recurse -Force C:\Windows\System32", true)]
    [InlineData(@"Remove-Item -Recurse -Force ""C:\Windows\System32\drivers\ntfs.sys""", true)]
    [InlineData(@"Remove-Item C:/Windows/System32", true)]
    [InlineData(@"Remove-Item -Recurse -Force ""C:\Program Files\App\bin""", true)]
    [InlineData(@"Remove-Item -Recurse -Force ""C:\Program Files (x86)\Tool""", true)]
    [InlineData(@"del /f /q C:\System32\*", true)]
    [InlineData(@"del /f /q C:\System32\kernel32.dll", true)]
    [InlineData(@"Remove-Item -Recurse -Force C:\Users\*", true)]
    [InlineData(@"Remove-Item -Recurse -Force C:\Users\", true)]
    [InlineData(@"Remove-Item -Recurse -Force C:\", true)]
    [InlineData(@"Remove-Item C:\Windows; echo ok", true)]
    [InlineData(@"Remove-Item C:\WindowsBackup\logs\old.log", false)]
    [InlineData(@"Remove-Item C:\Users\demo\Downloads\old.zip", false)]
    [InlineData(@"Get-ChildItem C:\Windows\System32", false)]
    public void IsCatastrophicCommand_BlocksOsSubpathsWithoutOverblockingNormalDeletes(string command, bool expected)
    {
        Assert.Equal(expected, SafeFileActionExecutor.IsCatastrophicCommand(command));
    }

    [Fact]
    public async Task MoveToRecycleBinAsync_ProtectedPath_RejectsWithoutDeleting()
    {
        string system32 = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32");

        FileActionExecutionResult result = await SafeFileActionExecutor.MoveToRecycleBinAsync(system32);

        Assert.False(result.Success);
        Assert.Equal(0UL, result.FreedBytes);
        Assert.Equal(0, result.ItemsProcessed);
    }

    [Fact]
    public async Task ClearFolderContentsAsync_ProtectedPath_RejectsWithoutDeleting()
    {
        string windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

        FileActionExecutionResult result = await SafeFileActionExecutor.ClearFolderContentsAsync(windowsDir);

        Assert.False(result.Success);
        Assert.Equal(0UL, result.FreedBytes);
        Assert.Equal(0, result.ItemsProcessed);
    }

    [Theory]
    [InlineData("rm -rf /")]
    [InlineData("cmd.exe /c del /s /q C:\\*")]
    [InlineData("")]
    [InlineData("unknown-command-id")]
    public async Task RunVerifiedCommandAsync_ArbitraryOrUnknownCommand_Rejects(string commandId)
    {
        FileActionExecutionResult result = await SafeFileActionExecutor.RunVerifiedCommandAsync(commandId);

        Assert.False(result.Success);
        Assert.Equal(0, result.ItemsProcessed);
    }

    [Fact]
    public void VerifiedCommands_ContainsExpectedAllowlistEntries()
    {
        string[] expectedIds =
        [
            "dism-component-cleanup",
            "docker-system-prune",
            "npm-cache-clean",
            "nuget-locals-clear",
            "pip-cache-purge",
            "uv-cache-clean",
            "disk-cleanup"
        ];

        foreach (string id in expectedIds)
        {
            Assert.True(SafeFileActionExecutor.VerifiedCommands.ContainsKey(id), $"Missing verified command: {id}");
        }

        Assert.True(SafeFileActionExecutor.VerifiedCommands["dism-component-cleanup"].RequiresElevation);
        Assert.Equal("cleanmgr.exe", SafeFileActionExecutor.VerifiedCommands["disk-cleanup"].FileName);
    }

    [Fact]
    public async Task ClearFolderContentsAsync_TempDirectory_KeepsParentAndReportsProcessedAndFreedBytes()
    {
        string fileA = Path.Combine(testDirectory, "a.tmp");
        string fileB = Path.Combine(testDirectory, "b.log");
        string subDir = Path.Combine(testDirectory, "nested");
        Directory.CreateDirectory(subDir);
        string nestedFile = Path.Combine(subDir, "c.cache");

        File.WriteAllBytes(fileA, new byte[1024]);
        File.WriteAllBytes(fileB, new byte[2048]);
        File.WriteAllBytes(nestedFile, new byte[512]);

        FileActionExecutionResult result = await SafeFileActionExecutor.ClearFolderContentsAsync(testDirectory);

        Assert.True(result.Success);
        Assert.True(result.ItemsProcessed > 0);
        Assert.Equal(3, result.ItemsProcessed);
        Assert.Equal(0, result.ItemsSkipped);
        Assert.True(result.FreedBytes > 0);
        Assert.True(result.FreedBytes >= 3584UL);
        Assert.True(Directory.Exists(testDirectory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(testDirectory));
    }

    [Fact]
    public async Task ExecuteAsync_MoveToRecycleBinAction_RoutesAndMovesTempFile()
    {
        string filePath = Path.Combine(testDirectory, "single.tmp");
        File.WriteAllBytes(filePath, new byte[1536]);

        var action = new ProposedFileAction(
            Id: "move-1",
            Kind: FileActionKind.MoveToRecycleBin,
            Title: "Move temp file",
            Description: "Move temp file to Recycle Bin",
            TargetPathOrCommandId: filePath,
            EstimatedBytes: 1536,
            IsUndoableViaRecycleBin: true);

        FileActionExecutionResult result = await SafeFileActionExecutor.ExecuteAsync(action);

        Assert.True(result.Success);
        Assert.Equal(1, result.ItemsProcessed);
        Assert.Equal(1536UL, result.FreedBytes);
        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public void LocalInspectionTools_ListImmediateChildren_IsNonRecursiveAndBounded()
    {
        string smallFile = Path.Combine(testDirectory, "small.txt");
        string largeFile = Path.Combine(testDirectory, "large.bin");
        string subDir = Path.Combine(testDirectory, "subfolder");
        Directory.CreateDirectory(subDir);
        string nestedFile = Path.Combine(subDir, "nested-hidden.bin");

        File.WriteAllBytes(smallFile, new byte[128]);
        File.WriteAllBytes(largeFile, new byte[4096]);
        File.WriteAllBytes(nestedFile, new byte[8192]);

        IReadOnlyList<ChildInspectionEntry> children =
            LocalInspectionTools.ListImmediateChildren(testDirectory, limit: 2);

        Assert.Equal(2, children.Count);
        Assert.Equal("large.bin", children[0].Name);
        Assert.False(children[0].IsDirectory);
        Assert.Equal(4096, children[0].SizeBytes);
        Assert.DoesNotContain(children, entry => entry.Name == "nested-hidden.bin");
    }

    [Fact]
    public void LocalInspectionTools_FindStaleImmediateFiles_FiltersByAgeAndExcludesDirectories()
    {
        string freshFile = Path.Combine(testDirectory, "fresh.log");
        string staleFile = Path.Combine(testDirectory, "stale.log");
        string staleDir = Path.Combine(testDirectory, "stale-dir");

        File.WriteAllBytes(freshFile, new byte[512]);
        File.WriteAllBytes(staleFile, new byte[2048]);
        Directory.CreateDirectory(staleDir);

        File.SetLastWriteTimeUtc(freshFile, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddDays(-120));
        Directory.SetLastWriteTimeUtc(staleDir, DateTime.UtcNow.AddDays(-200));

        IReadOnlyList<ChildInspectionEntry> stale =
            LocalInspectionTools.FindStaleImmediateFiles(testDirectory, olderThanDays: 90, limit: 15);

        ChildInspectionEntry single = Assert.Single(stale);
        Assert.Equal("stale.log", single.Name);
        Assert.False(single.IsDirectory);
        Assert.Equal(2048, single.SizeBytes);
    }

    [Fact]
    public void LocalInspectionTools_FormatChildrenSummary_ReturnsReadableSummary()
    {
        File.WriteAllBytes(Path.Combine(testDirectory, "report.dat"), new byte[2048]);
        Directory.CreateDirectory(Path.Combine(testDirectory, "cache"));

        string summary = LocalInspectionTools.FormatChildrenSummary(testDirectory, limit: 10);

        Assert.Contains("report.dat", summary);
        Assert.Contains("2 KB", summary);
        Assert.Contains("cache", summary);
        Assert.Contains("[DIR]", summary);
    }

    public void Dispose()
    {
        if (Directory.Exists(testDirectory))
        {
            Directory.Delete(testDirectory, recursive: true);
        }
    }
}
