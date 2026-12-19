using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace DiskAssistant.Services;

public static class SingleInstanceIpc
{
    public static string GetDefaultPipeName()
    {
        string user = new string(
            Environment.UserName
                .Select(c => char.IsLetterOrDigit(c) ? c : '_')
                .ToArray());

        if (string.IsNullOrEmpty(user))
        {
            user = "default";
        }

        return $"WinDirStatCompanion_Ipc_v1_{user}";
    }

    public static async Task<bool> TrySendArgumentsAsync(
        IReadOnlyList<string> args,
        string? pipeName = null,
        int timeoutMs = 300)
    {
        ArgumentNullException.ThrowIfNull(args);
        string resolvedPipe = string.IsNullOrWhiteSpace(pipeName)
            ? GetDefaultPipeName()
            : pipeName;

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                resolvedPipe,
                PipeDirection.Out,
                PipeOptions.Asynchronous);

            await client.ConnectAsync(timeoutMs).ConfigureAwait(false);

            string payload = JsonSerializer.Serialize(args) + "\n";
            byte[] bytes = Encoding.UTF8.GetBytes(payload);
            await client.WriteAsync(bytes).ConfigureAwait(false);
            await client.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static Task StartServer(
        Action<string[]> onArgumentsReceived,
        CancellationToken cancellationToken,
        string? pipeName = null,
        TaskCompletionSource? ready = null)
    {
        ArgumentNullException.ThrowIfNull(onArgumentsReceived);
        string resolvedPipe = string.IsNullOrWhiteSpace(pipeName)
            ? GetDefaultPipeName()
            : pipeName;

        return Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        resolvedPipe,
                        PipeDirection.In,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);

                    ready?.TrySetResult();

                    await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

                    using var reader = new StreamReader(
                        server,
                        Encoding.UTF8,
                        detectEncodingFromByteOrderMarks: false,
                        leaveOpen: true);

                    string? line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        string[]? received = JsonSerializer.Deserialize<string[]>(line);
                        if (received is not null && received.Length > 0)
                        {
                            onArgumentsReceived(received);
                        }
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    ready?.TrySetCanceled(cancellationToken);
                    break;
                }
                catch (Exception ex)
                {
                    ready?.TrySetException(ex);
                    // Keep listening even if a client disconnects mid-stream or sends invalid JSON.
                }
            }

            ready?.TrySetCanceled(cancellationToken);
        }, CancellationToken.None);
    }
}
