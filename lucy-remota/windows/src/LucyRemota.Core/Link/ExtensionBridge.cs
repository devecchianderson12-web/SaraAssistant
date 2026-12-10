using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace LucyRemota.Core.Link;

/// <summary>
/// Puente con la extensión «Lucy Remota · música invisible» de Chrome/Edge: la extensión se conecta acá
/// (WebSocket en 127.0.0.1, sólo esta PC) y Lucy le pide cosas como «poné este video en tu YouTube
/// Music». Sólo se acepta la extensión de Lucy (se comprueba su origen); cualquier otra conexión,
/// por ejemplo de una página web, se rechaza.
/// </summary>
public sealed class ExtensionBridge : IAsyncDisposable
{
    /// <summary>Id fijo de la extensión (sale de la clave pública de su manifest.json).</summary>
    public const string ExtensionId = "aakijnjgjhnpkogpaplieamhmlhholno";

    /// <summary>Puertos que prueba la extensión, en orden (el primero libre es el de Lucy).</summary>
    public static readonly int[] Ports = [47831, 47832, 47833];

    readonly ConcurrentDictionary<int, TaskCompletionSource<JsonObject>> pending = new();
    readonly SemaphoreSlim sending = new(1, 1);
    readonly CancellationTokenSource stop = new();
    readonly Action<string>? log;
    TcpListener? listener;
    WebSocket? socket;
    int nextId;

    public ExtensionBridge(Action<string>? log = null) { this.log = log; }

    /// <summary>Orígenes aceptados (las pruebas pueden agregar otro).</summary>
    public HashSet<string> AllowedOrigins { get; } = [$"chrome-extension://{ExtensionId}", $"extension://{ExtensionId}"];

    /// <summary>Puerto en uso (0 si no se pudo abrir ninguno).</summary>
    public int Port { get; private set; }

    /// <summary>¿Está conectada la extensión ahora?</summary>
    public bool Connected => socket?.State == WebSocketState.Open;

    /// <summary>Navegador de la extensión conectada (su «user agent»), para saber si es Chrome o Edge.</summary>
    public string? UserAgent { get; private set; }

    /// <summary>Se conectó o se desconectó la extensión.</summary>
    public event Action? Changed;

    public void Start(IEnumerable<int>? ports = null)
    {
        foreach (var p in ports ?? Ports)
        {
            try
            {
                var l = new TcpListener(IPAddress.Loopback, p);
                l.Start();
                listener = l;
                Port = ((IPEndPoint)l.LocalEndpoint).Port;
                break;
            }
            catch (SocketException) { }
        }
        if (listener == null) { log?.Invoke("Extensión: no hay puerto libre"); return; }
        _ = Task.Run(AcceptLoop);
        _ = Task.Run(PingLoop);
    }

    /// <summary>Espera a que se conecte la extensión (por ejemplo, tras abrir el navegador).</summary>
    public async Task<bool> WaitConnectedAsync(TimeSpan timeout, CancellationToken ct = default)
    {
        var until = DateTime.UtcNow + timeout;
        while (!Connected && DateTime.UtcNow < until) await Task.Delay(150, ct);
        return Connected;
    }

    /// <summary>Manda una orden y espera la respuesta (null si no hay extensión o no contestó a tiempo).</summary>
    public async Task<JsonObject?> CallAsync(JsonObject message, TimeSpan timeout, CancellationToken ct = default)
    {
        if (!Connected) return null;
        var id = Interlocked.Increment(ref nextId);
        message["id"] = id;
        var tcs = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = tcs;
        try
        {
            if (!await SendAsync(message, ct)) return null;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            using var _ = limit.Token.Register(() => tcs.TrySetCanceled());
            return await tcs.Task;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
        finally { pending.TryRemove(id, out _); }
    }

    async Task<bool> SendAsync(JsonObject message, CancellationToken ct)
    {
        var ws = socket;
        if (ws?.State != WebSocketState.Open) return false;
        await sending.WaitAsync(ct);
        try
        {
            await ws.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, ct);
            return true;
        }
        catch (Exception) { return false; }
        finally { sending.Release(); }
    }

    async Task AcceptLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener!.AcceptTcpClientAsync(stop.Token); }
            catch (Exception) { return; }
            _ = Task.Run(() => Serve(client));
        }
    }

    /// <summary>La extensión se duerme sin mensajes: un ping cada 20 s la mantiene despierta y conectada.</summary>
    async Task PingLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(20), stop.Token); } catch (OperationCanceledException) { return; }
            if (Connected) await SendAsync(new JsonObject { ["type"] = "ping" }, stop.Token);
        }
    }

    async Task Serve(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        WebSocket ws;
        try
        {
            var head = await ReadHeadAsync(stream);
            if (head == null) return;
            string? H(string name) => head.TryGetValue(name, out var v) ? v : null;
            var origin = H("origin") ?? "";
            var key = H("sec-websocket-key");
            if (key == null || !(H("upgrade") ?? "").Equals("websocket", StringComparison.OrdinalIgnoreCase) || !AllowedOrigins.Contains(origin))
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"));
                if (key != null) log?.Invoke($"Extensión: conexión rechazada (origen «{origin}»)");
                return;
            }
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n"));
            ws = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(20) });
        }
        catch (Exception) { return; }

        // La última conexión es la que vale (el navegador reinició la extensión, etc.).
        var old = Interlocked.Exchange(ref socket, ws);
        if (old != null) { try { old.Abort(); } catch { } }
        Changed?.Invoke();
        var buffer = new byte[64 * 1024];
        var message = new MemoryStream();
        try
        {
            while (ws.State == WebSocketState.Open && !stop.IsCancellationRequested)
            {
                var r = await ws.ReceiveAsync(buffer, stop.Token);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (message.Length > 1024 * 1024) break;
                if (!r.EndOfMessage) continue;
                JsonObject? m = null;
                try { m = JsonNode.Parse(message.ToArray()) as JsonObject; } catch (Exception) { }
                message.SetLength(0);
                if (m == null) continue;
                if (m["type"]?.GetValue<string>() == "hello")
                {
                    UserAgent = m["ua"]?.GetValue<string>();
                    log?.Invoke($"Extensión conectada (v{m["version"]}, {(IsEdge ? "Edge" : "Chrome")})");
                    Changed?.Invoke();
                }
                else if (m["id"] is JsonValue idv && idv.TryGetValue<int>(out var id) && pending.TryGetValue(id, out var tcs)) tcs.TrySetResult(m);
            }
        }
        catch (Exception) { }
        finally
        {
            if (Interlocked.CompareExchange(ref socket, null, ws) == ws) Changed?.Invoke();
            try { ws.Abort(); } catch { }
        }
    }

    /// <summary>¿La extensión conectada está en Edge?</summary>
    public bool IsEdge => UserAgent?.Contains(" Edg/", StringComparison.Ordinal) == true;

    /// <summary>Lee el pedido HTTP (sólo los encabezados) y los devuelve en minúsculas.</summary>
    static async Task<Dictionary<string, string>?> ReadHeadAsync(NetworkStream stream)
    {
        var buf = new byte[8192];
        var len = 0;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (len < buf.Length)
        {
            var n = await stream.ReadAsync(buf.AsMemory(len, 1), timeout.Token);
            if (n <= 0) return null;
            len += n;
            if (len >= 4 && buf[len - 4] == '\r' && buf[len - 3] == '\n' && buf[len - 2] == '\r' && buf[len - 1] == '\n') break;
        }
        var lines = Encoding.ASCII.GetString(buf, 0, len).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("GET ", StringComparison.Ordinal)) return null;
        var head = new Dictionary<string, string>();
        foreach (var line in lines.Skip(1))
        {
            var i = line.IndexOf(':');
            if (i > 0) head[line[..i].Trim().ToLowerInvariant()] = line[(i + 1)..].Trim();
        }
        return head;
    }

    public ValueTask DisposeAsync()
    {
        stop.Cancel();
        try { listener?.Stop(); } catch { }
        try { socket?.Abort(); } catch { }
        foreach (var t in pending.Values) t.TrySetCanceled();
        return ValueTask.CompletedTask;
    }
}
