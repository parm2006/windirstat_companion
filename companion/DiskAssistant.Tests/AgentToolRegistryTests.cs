using System.Text.Json;
using DiskAssistant.Models;
using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class AgentToolRegistryTests : IDisposable
{
    private readonly string tempDir;
    private readonly AgentToolRegistry registry = new();

    public AgentToolRegistryTests()
    {
        tempDir = Path.Combine(Path.GetTempPath(), $"WDA_AgentToolTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
        catch { }
    }

    [Fact]
    public async Task ReadOnlyTools_list_search_breakdown_and_inspect_work_on_temp_tree()
    {
        string subDir = Path.Combine(tempDir, "logs");
        Directory.CreateDirectory(subDir);
        string logFile = Path.Combine(subDir, "app.log");
        File.WriteAllText(logFile, "line1\nline2\n");

        AgentToolResult listResult = await registry.ExecuteToolAsync(
            new AgentToolCall("c1", "list_directory", JsonSerializer.Serialize(new { path = tempDir })));
        Assert.True(listResult.Success);
        Assert.Contains("logs", listResult.Output);

        AgentToolResult searchResult = await registry.ExecuteToolAsync(
            new AgentToolCall("c2", "search_files", JsonSerializer.Serialize(new { rootPath = tempDir, extension = ".log" })));
        Assert.True(searchResult.Success);
        Assert.Contains("app.log", searchResult.Output);

        AgentToolResult breakdownResult = await registry.ExecuteToolAsync(
            new AgentToolCall("c3", "disk_usage_breakdown", JsonSerializer.Serialize(new { path = tempDir })));
        Assert.True(breakdownResult.Success);
        Assert.Contains(".log", breakdownResult.Output);

        AgentToolResult inspectResult = await registry.ExecuteToolAsync(
            new AgentToolCall("c4", "inspect_file_info", JsonSerializer.Serialize(new { path = logFile })));
        Assert.True(inspectResult.Success);
        Assert.Contains("Protected OS path: False", inspectResult.Output);
    }

    [Fact]
    public async Task FindDuplicates_detects_exact_sha256_duplicates_only()
    {
        byte[] content = new byte[2048];
        Array.Fill(content, (byte)'A');
        byte[] distinct = new byte[2048];
        Array.Fill(distinct, (byte)'B');

        File.WriteAllBytes(Path.Combine(tempDir, "copy1.bin"), content);
        File.WriteAllBytes(Path.Combine(tempDir, "copy2.bin"), content);
        File.WriteAllBytes(Path.Combine(tempDir, "unique.bin"), distinct);

        AgentToolResult result = await registry.ExecuteToolAsync(
            new AgentToolCall("d1", "find_duplicates", JsonSerializer.Serialize(new { path = tempDir, minSizeMb = 0.001 })));

        Assert.True(result.Success);
        Assert.Contains("copy1.bin", result.Output);
        Assert.Contains("copy2.bin", result.Output);
        Assert.DoesNotContain("unique.bin", result.Output);
    }

    [Fact]
    public async Task ReadTextPreview_allows_normal_text_and_blocks_secrets_and_binary()
    {
        string okFile = Path.Combine(tempDir, "notes.txt");
        File.WriteAllText(okFile, "hello\nworld");
        string envFile = Path.Combine(tempDir, ".env");
        File.WriteAllText(envFile, "SECRET=123");
        string binFile = Path.Combine(tempDir, "data.bin");
        File.WriteAllBytes(binFile, [1, 2, 0, 3, 4]);

        AgentToolResult ok = await registry.ExecuteToolAsync(
            new AgentToolCall("p1", "read_text_preview", JsonSerializer.Serialize(new { path = okFile })));
        Assert.True(ok.Success);
        Assert.Contains("hello", ok.Output);

        AgentToolResult secret = await registry.ExecuteToolAsync(
            new AgentToolCall("p2", "read_text_preview", JsonSerializer.Serialize(new { path = envFile })));
        Assert.False(secret.Success);
        Assert.Contains("Refused", secret.Output);

        AgentToolResult bin = await registry.ExecuteToolAsync(
            new AgentToolCall("p3", "read_text_preview", JsonSerializer.Serialize(new { path = binFile })));
        Assert.False(bin.Success);
        Assert.Contains("binary", bin.Output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MutatingTools_create_directory_move_and_compress_work_safely()
    {
        string createdDir = Path.Combine(tempDir, "archive");
        AgentToolResult mkdirRes = await registry.ExecuteToolAsync(
            new AgentToolCall("m1", "create_directory", JsonSerializer.Serialize(new { path = createdDir })));
        Assert.True(mkdirRes.Success);
        Assert.True(Directory.Exists(createdDir));

        string fileA = Path.Combine(tempDir, "a.txt");
        string fileB = Path.Combine(createdDir, "b.txt");
        File.WriteAllText(fileA, "archive me please");

        AgentToolResult moveRes = await registry.ExecuteToolAsync(
            new AgentToolCall("m2", "move_or_rename", JsonSerializer.Serialize(new { sourcePath = fileA, destinationPath = fileB })));
        Assert.True(moveRes.Success);
        Assert.False(File.Exists(fileA));
        Assert.True(File.Exists(fileB));

        string zipPath = Path.Combine(tempDir, "archive.zip");
        AgentToolResult zipRes = await registry.ExecuteToolAsync(
            new AgentToolCall("m3", "compress_to_zip", JsonSerializer.Serialize(new { sourcePath = createdDir, zipPath, recycleOriginal = false })));
        Assert.True(zipRes.Success);
        Assert.True(File.Exists(zipPath));
        Assert.True(new FileInfo(zipPath).Length > 0);
    }

    [Fact]
    public void HardBlocks_reject_protected_paths_and_catastrophic_commands()
    {
        Assert.True(registry.IsHardBlocked(
            new AgentToolCall("b1", "move_to_recycle_bin", """{"paths":["C:\\Windows\\System32"]}"""),
            out _));

        Assert.True(registry.IsHardBlocked(
            new AgentToolCall("b2", "move_or_rename", """{"sourcePath":"C:\\Windows\\notepad.exe","destinationPath":"C:\\Temp\\notepad.exe"}"""),
            out _));

        Assert.True(registry.IsHardBlocked(
            new AgentToolCall("b3", "run_powershell", """{"command":"Format-Volume -DriveLetter C"}"""),
            out _));

        Assert.True(SafeFileActionExecutor.IsCatastrophicCommand(@"Remove-Item C:\Windows -Recurse -Force"));
        Assert.False(SafeFileActionExecutor.IsCatastrophicCommand(@"Get-ChildItem C:\Temp | Measure-Object"));
    }
}
