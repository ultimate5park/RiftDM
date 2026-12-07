using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FluxDM.Engine;

public sealed class SingleInstanceIpc : IDisposable
{
    public const string PipeName = "FluxDM_IPC_Pipe_v1";

    private readonly CancellationTokenSource _cts = new();
    public event Action<IpcRequest>? RequestReceived;

    public static bool TrySendToRunningInstance(IpcRequest request)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", PipeName, PipeDirection.Out);
            client.Connect(1500);
            string json = JsonSerializer.Serialize(request, FluxJsonContext.Default.IpcRequest);
            byte[] data = Encoding.UTF8.GetBytes(json);
            client.Write(data, 0, data.Length);
            client.Flush();
            return true;
        }
        catch
        {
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
            try
            {
                using var server = new NamedPipeServerStream(
                    PipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, leaveOpen: true);
                string payload = await reader.ReadToEndAsync(ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(payload))
                {
                    var req = JsonSerializer.Deserialize(payload, FluxJsonContext.Default.IpcRequest);
                    if (req != null)
                    {
                        RequestReceived?.Invoke(req);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                try { await Task.Delay(250, ct).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }
        _cts.Dispose();
    }
}
