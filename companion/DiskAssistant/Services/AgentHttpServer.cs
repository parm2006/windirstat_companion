using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAssistant.Models;

namespace DiskAssistant.Services;

public sealed class AgentHttpServer : IAsyncDisposable
{
    private const int MaxRequestBodyBytes = 4 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = CreateJsonOptions();

    private readonly AgentWorkspaceState workspace;
    private readonly byte[] tokenUtf8;
    private readonly string tokenString;
    private readonly ConcurrentDictionary<Guid, SseClient> sseClients = new();
    private readonly CancellationTokenSource serverCts = new();
    private readonly string webUiHtml;

    private HttpListener? listener;
    private Task? acceptLoopTask;
    private Task? heartbeatTask;
    private bool disposed;

    private sealed class SseClient(HttpListenerResponse response) : IDisposable
    {
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        public HttpListenerResponse Response { get; } = response;
        public StreamWriter Writer { get; } = new(response.OutputStream, new UTF8Encoding(false), leaveOpen: true);

        public void Dispose()
        {
            try { Writer.Dispose(); } catch { }
            try { Response.Close(); } catch { }
            WriteLock.Dispose();
        }
    }

    public AgentHttpServer(AgentWorkspaceState workspace, string authToken)
    {
        this.workspace = workspace ?? throw new ArgumentNullException(nameof(workspace));
        if (string.IsNullOrWhiteSpace(authToken))
        {
            throw new ArgumentException("Auth token cannot be empty.", nameof(authToken));
        }

        tokenString = authToken.Trim();
        tokenUtf8 = Encoding.UTF8.GetBytes(tokenString);
        webUiHtml = LoadEmbeddedWebUiHtml();

        this.workspace.EventPublished += OnWorkspaceEventPublished;
    }

    public int Port { get; private set; }
    public event Action? ShutdownRequested;

    public void Start(int requestedPort = 0)
    {
        if (listener is not null)
        {
            throw new InvalidOperationException("Server has already started.");
        }

        Exception? lastError = null;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int port = requestedPort > 0 ? requestedPort : AllocateEphemeralLoopbackPort();
            var candidate = new HttpListener();
            candidate.Prefixes.Add($"http://127.0.0.1:{port}/");
            try
            {
                candidate.Start();
                listener = candidate;
                Port = port;
                break;
            }
            catch (HttpListenerException ex)
            {
                lastError = ex;
                try { candidate.Close(); } catch { }
                if (requestedPort > 0)
                {
                    throw;
                }
            }
        }

        if (listener is null)
        {
            throw lastError ?? new InvalidOperationException("Unable to bind loopback HTTP listener.");
        }

        acceptLoopTask = Task.Run(() => AcceptLoopAsync(serverCts.Token));
        heartbeatTask = Task.Run(() => HeartbeatLoopAsync(serverCts.Token));
    }

    public static void WritePortFileAtomic(string portFilePath, int port)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portFilePath);
        string? dir = Path.GetDirectoryName(portFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string temp = portFilePath + $".{Guid.NewGuid():N}.tmp";
        File.WriteAllText(temp, port.ToString(), new UTF8Encoding(false));
        File.Move(temp, portFilePath, overwrite: true);
    }

    private static int AllocateEphemeralLoopbackPort()
    {
        using var tcp = new TcpListener(IPAddress.Loopback, 0);
        tcp.Start();
        return ((IPEndPoint)tcp.LocalEndpoint).Port;
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && listener is { IsListening: true })
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleContextAsync(context, ct), ct);
        }
    }

    private async Task HandleContextAsync(HttpListenerContext context, CancellationToken ct)
    {
        HttpListenerRequest req = context.Request;
        HttpListenerResponse res = context.Response;

        try
        {
            if (req.RemoteEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
            {
                await WriteErrorAsync(res, 403, "Forbidden");
                return;
            }

            string path = req.Url?.AbsolutePath ?? "/";
            string method = req.HttpMethod.ToUpperInvariant();

            if (!IsAuthorized(req, path))
            {
                await WriteErrorAsync(res, 401, "Unauthorized");
                return;
            }

            if (method == "GET" && path == "/")
            {
                await WriteHtmlAsync(res, webUiHtml);
                return;
            }

            if (method == "GET" && path == "/api/events")
            {
                await HandleSseAsync(res, ct);
                return;
            }

            if (method == "GET" && path == "/api/state")
            {
                await WriteJsonAsync(res, 200, workspace.GetSnapshot());
                return;
            }

            if (method == "GET" && path == "/api/history")
            {
                await WriteJsonAsync(res, 200, workspace.ListHistory(30));
                return;
            }

            if (method == "POST" && path == "/api/context/scan")
            {
                string body = await ReadBodyAsync(req, ct);
                WinDirStatAuditContext scanCtx = AuditContextReader.ParseJson(body);
                workspace.UpdateScanContext(scanCtx);
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/context/selection")
            {
                string body = await ReadBodyAsync(req, ct);
                WinDirStatSelectionContext selCtx = SelectionContextReader.ParseJson(body);
                SelectionSnapshotDto updated = workspace.UpdateSelectionContext(selCtx);
                await WriteJsonAsync(res, 200, updated);
                return;
            }

            if (method == "POST" && path == "/api/context/explain")
            {
                string body = await ReadBodyAsync(req, ct);
                WinDirStatSelectionContext selCtx = SelectionContextReader.ParseJson(body);
                bool started = await workspace.ExplainSelectionAsync(selCtx);
                await WriteJsonAsync(res, started ? 202 : 409, new { ok = started });
                return;
            }

            if (method == "POST" && path == "/api/context/audit")
            {
                string body = await ReadBodyAsync(req, ct);
                WinDirStatAuditContext auditCtx = AuditContextReader.ParseJson(body);
                workspace.OpenDriveAudit(auditCtx);
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/chat/send")
            {
                string body = await ReadBodyAsync(req, ct);
                var payload = DeserializeJson<ChatSendPayload>(body);
                if (payload is null || string.IsNullOrWhiteSpace(payload.Message))
                {
                    await WriteErrorAsync(res, 400, "Message is required.");
                    return;
                }

                bool started = workspace.StartUserMessage(payload.Message);
                if (!started)
                {
                    await WriteErrorAsync(res, 409, "Wait for the current agent run to finish or stop it first.");
                    return;
                }

                await WriteJsonAsync(res, 202, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/chat/stop")
            {
                workspace.StopCurrentRun();
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/chat/approve")
            {
                string body = await ReadBodyAsync(req, ct);
                var payload = DeserializeJson<ChatApprovePayload>(body);
                bool resolved = workspace.ResolveApproval(payload?.CallId ?? string.Empty, payload?.Approved == true);
                await WriteJsonAsync(res, resolved ? 200 : 404, new { ok = resolved });
                return;
            }

            if (method == "POST" && path == "/api/chat/new")
            {
                workspace.StartNewChat();
                await WriteJsonAsync(res, 200, workspace.GetSnapshot());
                return;
            }

            if (method == "POST" && path == "/api/tab")
            {
                string body = await ReadBodyAsync(req, ct);
                var payload = DeserializeJson<TabPayload>(body);
                workspace.SetActiveTab(payload?.Tab ?? "chat");
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/action/quick")
            {
                string body = await ReadBodyAsync(req, ct);
                var input = DeserializeJson<QuickActionInput>(body);
                if (input is null || string.IsNullOrWhiteSpace(input.Kind))
                {
                    await WriteErrorAsync(res, 400, "Action kind is required.");
                    return;
                }

                FileActionExecutionResult result = await workspace.ExecuteQuickActionAsync(input, ct);
                await WriteJsonAsync(res, 200, result);
                return;
            }

            if (method == "POST" && path == "/api/audit/clean-batch")
            {
                string body = await ReadBodyAsync(req, ct);
                var input = DeserializeJson<BatchAuditCleanInput>(body) ?? new BatchAuditCleanInput();
                FileActionExecutionResult result = await workspace.CleanAuditBatchAsync(input, ct);
                await WriteJsonAsync(res, 200, result);
                return;
            }

            if (method == "POST" && path == "/api/settings")
            {
                string body = await ReadBodyAsync(req, ct);
                var input = DeserializeJson<SettingsUpdateInput>(body) ?? new SettingsUpdateInput();
                WorkspaceSnapshotDto updated = workspace.UpdateSettings(input);
                await WriteJsonAsync(res, 200, updated);
                return;
            }

            if (method == "POST" && path == "/api/settings/test")
            {
                string body = await ReadBodyAsync(req, ct);
                var input = string.IsNullOrWhiteSpace(body) ? null : DeserializeJson<SettingsUpdateInput>(body);
                ConnectionTestResult testResult = await workspace.TestSettingsAsync(input, ct);
                await WriteJsonAsync(res, 200, testResult);
                return;
            }

            if (method == "POST" && path == "/api/history/load")
            {
                string body = await ReadBodyAsync(req, ct);
                var payload = DeserializeJson<HistoryIdPayload>(body);
                if (payload is null || string.IsNullOrWhiteSpace(payload.Id))
                {
                    await WriteErrorAsync(res, 400, "Session id is required.");
                    return;
                }

                bool loaded = workspace.LoadHistorySession(payload.Id);
                await WriteJsonAsync(res, loaded ? 200 : 404, new { ok = loaded });
                return;
            }

            if (method == "DELETE" && path.StartsWith("/api/history/", StringComparison.Ordinal))
            {
                string id = Uri.UnescapeDataString(path["/api/history/".Length..]);
                workspace.DeleteHistorySession(id);
                await WriteJsonAsync(res, 200, new { ok = true });
                return;
            }

            if (method == "POST" && path == "/api/shutdown")
            {
                await WriteJsonAsync(res, 200, new { ok = true });
                ShutdownRequested?.Invoke();
                return;
            }

            await WriteErrorAsync(res, 404, "Not found");
        }
        catch (InvalidDataException ex)
        {
            await SafeWriteErrorAsync(res, 400, ex.Message);
        }
        catch (ArgumentException ex)
        {
            await SafeWriteErrorAsync(res, 400, ex.Message);
        }
        catch (JsonException ex)
        {
            await SafeWriteErrorAsync(res, 400, $"Malformed JSON: {ex.Message}");
        }
        catch (Exception ex)
        {
            await SafeWriteErrorAsync(res, 500, ex.Message);
        }
    }

    private bool IsAuthorized(HttpListenerRequest req, string path)
    {
        string? supplied = req.Headers["X-Wds-Token"];
        if (string.IsNullOrEmpty(supplied) &&
            (path == "/" || path == "/api/events"))
        {
            supplied = req.QueryString["token"];
        }

        if (string.IsNullOrEmpty(supplied))
        {
            return false;
        }

        byte[] suppliedBytes = Encoding.UTF8.GetBytes(supplied);
        return suppliedBytes.Length == tokenUtf8.Length &&
               CryptographicOperations.FixedTimeEquals(suppliedBytes, tokenUtf8);
    }

    private async Task HandleSseAsync(HttpListenerResponse res, CancellationToken ct)
    {
        res.StatusCode = 200;
        res.ContentType = "text/event-stream; charset=utf-8";
        res.SendChunked = true;
        res.Headers["Cache-Control"] = "no-cache, no-store";
        res.Headers["X-Accel-Buffering"] = "no";

        Guid clientId = Guid.NewGuid();
        var client = new SseClient(res);
        sseClients[clientId] = client;

        try
        {
            await SendSseEventAsync(clientId, client, "state_changed", workspace.GetSnapshot());

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetResult());
            await tcs.Task;
        }
        catch
        {
        }
        finally
        {
            if (sseClients.TryRemove(clientId, out SseClient? removed))
            {
                removed.Dispose();
            }
        }
    }

    private void OnWorkspaceEventPublished(string eventName, object payload)
    {
        if (sseClients.IsEmpty || serverCts.IsCancellationRequested)
        {
            return;
        }

        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string frame = $"event: {eventName}\ndata: {json}\n\n";

        foreach ((Guid id, SseClient client) in sseClients.ToArray())
        {
            _ = SendRawFrameAsync(id, client, frame);
        }
    }

    private async Task SendSseEventAsync(Guid id, SseClient client, string eventName, object payload)
    {
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        string frame = $"event: {eventName}\ndata: {json}\n\n";
        await SendRawFrameAsync(id, client, frame);
    }

    private async Task SendRawFrameAsync(Guid id, SseClient client, string frame)
    {
        try
        {
            await client.WriteLock.WaitAsync(serverCts.Token);
            try
            {
                await client.Writer.WriteAsync(frame);
                await client.Writer.FlushAsync();
            }
            finally
            {
                client.WriteLock.Release();
            }
        }
        catch
        {
            if (sseClients.TryRemove(id, out SseClient? dead))
            {
                dead.Dispose();
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            foreach ((Guid id, SseClient client) in sseClients.ToArray())
            {
                _ = SendRawFrameAsync(id, client, ": keepalive\n\n");
            }
        }
    }

    private static async Task<string> ReadBodyAsync(HttpListenerRequest req, CancellationToken ct)
    {
        if (!req.HasEntityBody)
        {
            return string.Empty;
        }

        if (req.ContentLength64 > MaxRequestBodyBytes)
        {
            throw new InvalidDataException("Request body is too large.");
        }

        using var ms = new MemoryStream();
        byte[] buffer = new byte[16 * 1024];
        int total = 0;
        while (true)
        {
            int read = await req.InputStream.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            total += read;
            if (total > MaxRequestBodyBytes)
            {
                throw new InvalidDataException("Request body exceeded maximum allowed size.");
            }

            ms.Write(buffer, 0, read);
        }

        Encoding encoding = req.ContentEncoding ?? Encoding.UTF8;
        return encoding.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static T? DeserializeJson<T>(string json) =>
        string.IsNullOrWhiteSpace(json) ? default : JsonSerializer.Deserialize<T>(json, JsonOptions);

    private static async Task WriteHtmlAsync(HttpListenerResponse res, string html)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(html);
        res.StatusCode = 200;
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteJsonAsync(HttpListenerResponse res, int statusCode, object payload)
    {
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
        res.StatusCode = statusCode;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static Task WriteErrorAsync(HttpListenerResponse res, int statusCode, string message) =>
        WriteJsonAsync(res, statusCode, new { error = message });

    private static async Task SafeWriteErrorAsync(HttpListenerResponse res, int statusCode, string message)
    {
        try
        {
            await WriteErrorAsync(res, statusCode, message);
        }
        catch
        {
            try { res.Close(); } catch { }
        }
    }

    private static string LoadEmbeddedWebUiHtml()
    {
        Assembly asm = typeof(AgentHttpServer).Assembly;
        const string resourceName = "DiskAssistant.WebUi.index.html";
        using Stream? stream = asm.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Missing embedded resource '{resourceName}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = true
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        return options;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
        {
            return;
        }
        disposed = true;

        workspace.EventPublished -= OnWorkspaceEventPublished;
        serverCts.Cancel();

        try { listener?.Stop(); } catch { }
        try { listener?.Close(); } catch { }

        foreach (SseClient client in sseClients.Values)
        {
            client.Dispose();
        }
        sseClients.Clear();

        if (acceptLoopTask is not null)
        {
            try { await acceptLoopTask; } catch { }
        }
        if (heartbeatTask is not null)
        {
            try { await heartbeatTask; } catch { }
        }

        serverCts.Dispose();
    }

    private sealed record ChatSendPayload(string Message);
    private sealed record ChatApprovePayload(string CallId, bool Approved);
    private sealed record TabPayload(string Tab);
    private sealed record HistoryIdPayload(string Id);
}
