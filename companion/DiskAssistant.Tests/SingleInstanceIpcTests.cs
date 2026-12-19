using DiskAssistant.Services;

namespace DiskAssistant.Tests;

public sealed class SingleInstanceIpcTests
{
    [Fact]
    public async Task TrySendArgumentsAsync_delivers_arguments_to_running_server()
    {
        string pipeName = $"WinDirStatCompanion_Test_{Guid.NewGuid():N}";
        using var cts = new CancellationTokenSource();
        var receivedTcs = new TaskCompletionSource<string[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task serverTask = SingleInstanceIpc.StartServer(
            args => receivedTcs.TrySetResult(args),
            cts.Token,
            pipeName,
            readyTcs);

        await readyTcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        string[] expected = ["DiskAssistant.exe", "--context", @"C:\Temp\WDA1234.tmp", "--cursor", "300,400"];
        bool delivered = await SingleInstanceIpc.TrySendArgumentsAsync(expected, pipeName, timeoutMs: 2000);

        Assert.True(delivered);
        string[] actual = await receivedTcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(expected, actual);

        cts.Cancel();
        await serverTask;
    }

    [Fact]
    public async Task TrySendArgumentsAsync_returns_false_when_no_server_is_running()
    {
        string pipeName = $"WinDirStatCompanion_Missing_{Guid.NewGuid():N}";

        bool delivered = await SingleInstanceIpc.TrySendArgumentsAsync(
            ["DiskAssistant.exe", @"C:\Windows"],
            pipeName,
            timeoutMs: 100);

        Assert.False(delivered);
    }
}
