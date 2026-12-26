using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RiftDM.Engine;

public sealed class SingleInstanceIpc : IDisposable
{
    public const string PipeName = "RiftDM_IPC_Pipe_v1";
    public const int MaxMessageBytes = 4 * 1024 * 1024;
    private const int MaxConcurrentClients = 8;

    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);

    public event Action<IpcRequest>? RequestReceived;

    public SingleInstanceIpc(string? pipeName = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? PipeName : pipeName;
    }

    public static bool TrySendToRunningInstance(IpcRequest request, string? pipeName = null)
    {
        try
        {
            string targetPipe = string.IsNullOrWhiteSpace(pipeName) ? PipeName : pipeName;
            string json = JsonSerializer.Serialize(request, RiftJsonContext.Default.IpcRequest);
            byte[] data = Encoding.UTF8.GetBytes(json);
            if (data.Length == 0 || data.Length > MaxMessageBytes)
                return false;

            using var client = new NamedPipeClientStream(".", targetPipe, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            client.Connect(1500);
            client.Write(data, 0, data.Length);
            client.Flush();
            return true;
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("IPC", "Client send failed.", ex);
            return false;
        }
    }

    public void StartServer()
    {
        _ = Task.Run(() => ServerLoopAsync(_cts.Token));
    }

    private async Task ServerLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream? server = null;
            bool slotAcquired = false;
            try
            {
                await _clientSlots.WaitAsync(ct).ConfigureAwait(false);
                slotAcquired = true;

                server = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.In,
                    MaxConcurrentClients,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                // Hand off the connected pipe immediately so the accept loop can listen for the next client
                NamedPipeServerStream connectedPipe = server;
                server = null;
                slotAcquired = false;
                _ = Task.Run(() => HandleConnectedClientAsync(connectedPipe, ct), CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                RiftLogger.Warn("IPC", "IPC server loop error.", ex);
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
            }
            finally
            {
                if (server != null)
                {
                    try { server.Dispose(); } catch { }
                }
                if (slotAcquired)
                {
                    try { _clientSlots.Release(); } catch { }
                }
            }
        }
    }

    private async Task HandleConnectedClientAsync(NamedPipeServerStream server, CancellationToken ct)
    {
        try
        {
            using (server)
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(TimeSpan.FromSeconds(5));

                string? payload = await ReadBoundedUtf8Async(server, MaxMessageBytes, readCts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var req = JsonSerializer.Deserialize(payload, RiftJsonContext.Default.IpcRequest);
                    if (req != null && IsValidIpcRequest(req))
                    {
                        RequestReceived?.Invoke(req);
                    }
                    else
                    {
                        RiftLogger.Warn("IPC", "Dropped malformed or unsupported IPC request.");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutdown in progress
        }
        catch (OperationCanceledException)
        {
            RiftLogger.Warn("IPC", "Timed out reading from IPC client.");
        }
        catch (Exception ex)
        {
            RiftLogger.Warn("IPC", "IPC client handler error.", ex);
        }
        finally
        {
            try { _clientSlots.Release(); } catch { }
        }
    }

    private static bool IsValidIpcRequest(IpcRequest req)
    {
        string action = (req.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is "focus" or "quit") return true;
        if (action == "add")
        {
            if (string.IsNullOrWhiteSpace(req.Url)) return false;
            return Uri.TryCreate(req.Url.Trim(), UriKind.Absolute, out var uri) &&
                   (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
        }
        if (action == "batch_add")
        {
            if (req.Urls == null || req.Urls.Count == 0) return false;
            foreach (string u in req.Urls)
            {
                if (!string.IsNullOrWhiteSpace(u) &&
                    Uri.TryCreate(u.Trim(), UriKind.Absolute, out var uri) &&
                    (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                {
                    return true;
                }
            }
            return false;
        }
        return false;
    }

    private static async Task<string?> ReadBoundedUtf8Async(Stream stream, int maxBytes, CancellationToken ct)
    {
        using var ms = new MemoryStream(4096);
        byte[] buf = new byte[16 * 1024];
        int total = 0;

        while (true)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n <= 0) break;

            total += n;
            if (total > maxBytes)
            {
                RiftLogger.Warn("IPC", $"Rejected oversized IPC payload (> {maxBytes} bytes).");
                return null;
            }
            ms.Write(buf, 0, n);
        }

        return ms.Length > 0 ? Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length) : null;
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
        try { _clientSlots.Dispose(); } catch { }
    }
}
