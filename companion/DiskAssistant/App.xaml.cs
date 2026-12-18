using System.Diagnostics;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DiskAssistant.Services;

namespace DiskAssistant;

public partial class App : Application
{
    private CancellationTokenSource? ipcCts;
    private AgentWorkspaceState? serverWorkspace;
    private AgentHttpServer? httpServer;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string[] fullArgs = Environment.GetCommandLineArgs();
        if (fullArgs.Any(a => string.Equals(a, "--server", StringComparison.OrdinalIgnoreCase)))
        {
            StartHeadlessServerMode(fullArgs);
            return;
        }

        bool deliveredToExisting = Task
            .Run(() => SingleInstanceIpc.TrySendArgumentsAsync(fullArgs))
            .GetAwaiter()
            .GetResult();

        if (deliveredToExisting)
        {
            Shutdown(0);
            return;
        }

        ipcCts = new CancellationTokenSource();
        var window = new MainWindow();
        MainWindow = window;

        _ = SingleInstanceIpc.StartServer(
            incomingArgs =>
            {
                window.Dispatcher.InvokeAsync(async () =>
                {
                    await window.HandleIncomingLaunchArgumentsAsync(incomingArgs);
                });
            },
            ipcCts.Token);

        window.Show();
    }

    private void StartHeadlessServerMode(string[] args)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        string? token = null;
        string? portFile = null;
        int requestedPort = 0;
        int parentPid = 0;

        for (int i = 1; i < args.Length; i++)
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
            token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        }

        try
        {
            serverWorkspace = new AgentWorkspaceState();
            httpServer = new AgentHttpServer(serverWorkspace, token);
            httpServer.ShutdownRequested += () =>
            {
                Dispatcher.BeginInvoke(() => Shutdown(0));
            };

            httpServer.Start(requestedPort);

            if (!string.IsNullOrWhiteSpace(portFile))
            {
                AgentHttpServer.WritePortFileAtomic(portFile, httpServer.Port);
            }

            if (parentPid > 0)
            {
                _ = WatchParentProcessAsync(parentPid);
            }
        }
        catch
        {
            Shutdown(1);
        }
    }

    private async Task WatchParentProcessAsync(int parentPid)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync();
        }
        catch
        {
        }

        _ = Dispatcher.BeginInvoke(() => Shutdown(0));
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            ipcCts?.Cancel();
            ipcCts?.Dispose();
        }
        catch
        {
        }

        if (httpServer is not null)
        {
            try
            {
                httpServer.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
            }
        }

        try
        {
            serverWorkspace?.Dispose();
        }
        catch
        {
        }

        base.OnExit(e);
    }
}
