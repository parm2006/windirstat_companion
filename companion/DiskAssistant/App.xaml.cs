using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using DiskAssistant.Services;

namespace DiskAssistant;

public partial class App : Application
{
    private CancellationTokenSource? ipcCts;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        string[] fullArgs = Environment.GetCommandLineArgs();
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

        base.OnExit(e);
    }
}
