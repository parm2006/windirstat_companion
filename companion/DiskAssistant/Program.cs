using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using DiskAssistant.Services;

namespace DiskAssistant;

internal static class AppHost
{
    private const uint MbOk = 0x00000000;
    private const uint MbIconInformation = 0x00000040;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hWnd, string lpText, string lpCaption, uint uType);

    private static async Task<int> Main(string[] args)
    {
        if (!args.Any(a => string.Equals(a, "--server", StringComparison.OrdinalIgnoreCase)))
        {
            _ = MessageBoxW(
                IntPtr.Zero,
                "WinDirStat AI runs embedded inside WinDirStat. Launch WinDirStat_x64.exe and press Ctrl+Shift+I (or Ctrl+Space on a selected item).",
                "WinDirStat AI Companion",
                MbOk | MbIconInformation);
            return 0;
        }

        string? token = null;
        string? portFile = null;
        int requestedPort = 0;
        int parentPid = 0;

        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], "--token", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                token = args[++i];
            }
            else if (string.Equals(args[i], "--port-file", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                portFile = args[++i];
            }
            else if (string.Equals(args[i], "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                _ = int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out requestedPort);
            }
            else if (string.Equals(args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                _ = int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out parentPid);
            }
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        }

        var shutdownTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        try
        {
            using var serverWorkspace = new AgentWorkspaceState();
            await using var httpServer = new AgentHttpServer(serverWorkspace, token);
            httpServer.ShutdownRequested += () => shutdownTcs.TrySetResult();

            httpServer.Start(requestedPort);

            if (!string.IsNullOrWhiteSpace(portFile))
            {
                AgentHttpServer.WritePortFileAtomic(portFile, httpServer.Port);
            }

            if (parentPid > 0)
            {
                _ = WatchParentProcessAsync(parentPid, shutdownTcs);
            }

            await shutdownTcs.Task.ConfigureAwait(false);
            return 0;
        }
        catch
        {
            return 1;
        }
    }

    private static async Task WatchParentProcessAsync(int parentPid, TaskCompletionSource shutdownTcs)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        shutdownTcs.TrySetResult();
    }
}
