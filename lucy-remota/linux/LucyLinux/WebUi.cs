using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Link;
using QRCoder;

namespace LucyLinux;

/// <summary>
/// La ventana de Lucy en Linux: una página en tu navegador, sólo en esta computadora
/// (http://127.0.0.1:47811). Vincular el teléfono, la clave de Google, la escucha y el registro.
/// </summary>
sealed class WebUi(PcLink link, PcStore store, Live live, Action<bool> setListening) : IDisposable
{
    public const int Port = 47811;
    public static string Address => $"http://127.0.0.1:{Port}/";
    readonly HttpListener http = new();
    readonly List<CommandRecord> history = [];

    public void Remember(CommandRecord r) { lock (history) { history.Add(r); if (history.Count > 40) history.RemoveAt(0); } }

    /// <summary>false si ya hay otra Lucy abierta (el puerto está ocupado).</summary>
    public bool TryStart()
    {
        http.Prefixes.Add(Address);
        try { http.Start(); }
        catch (HttpListenerException) { return false; }
        _ = Task.Run(LoopAsync);
        return true;
    }

    async Task LoopAsync()
    {
        while (http.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await http.GetContextAsync(); } catch (Exception) { return; }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(ctx); }
                catch (Exception e) { Log.Write("Página de ajustes: " + e.Message); try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch (Exception) { } }
            });
        }
    }

    async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        // Sólo desde esta computadora y sin que otra página web pueda mandar órdenes (encabezado propio).
        var host = req.Headers["Host"] ?? "";
        if (host != $"127.0.0.1:{Port}" && host != $"localhost:{Port}") { res.StatusCode = 403; res.Close(); return; }
        if (req.HttpMethod == "POST" && req.Headers["X-Lucy"] != "1") { res.StatusCode = 403; res.Close(); return; }
        var path = req.Url?.AbsolutePath ?? "/";
        JsonObject? body = null;
        if (req.HttpMethod == "POST")
        {
            using var r = new StreamReader(req.InputStream, Encoding.UTF8);
            var text = await r.ReadToEndAsync();
            try { body = JsonNode.Parse(text) as JsonObject; } catch (Exception) { }
            body ??= new JsonObject();
        }
        switch (path)
        {
            case "/":
                await Send(res, Page.Html, "text/html; charset=utf-8");
                return;
            case "/icono.png" when File.Exists(Program.IconPath):
                res.ContentType = "image/png";
                await res.OutputStream.WriteAsync(await File.ReadAllBytesAsync(Program.IconPath));
                res.Close();
                return;
            case "/api/estado":
                await Send(res, State().ToJsonString(), "application/json");
                return;
            case "/api/vincular" when body != null:
                link.StartPairing();
                Log.Write("Vinculación abierta (5 minutos)");
                break;
            case "/api/cancelar" when body != null:
                link.CancelPairing();
                break;
            case "/api/desvincular" when (body?["id"]?.GetValue<string>() is { } id):
                await link.UnpairAsync(id);
                Log.Write("Teléfono desvinculado");
                break;
            case "/api/escucha" when body != null:
                setListening(body["on"]?.GetValue<bool>() == true);
                break;
            case "/api/ajustes" when body != null:
                if (body["google_key"]?.GetValue<string>() is { } key && key != "********")
                {
                    Secrets.Set(Secrets.Google, key);
                    Log.Write(key.Trim().Length > 0 ? "Clave de Google guardada" : "Clave de Google borrada");
                }
                Settings.Update(s =>
                {
                    if (body["user_name"]?.GetValue<string>() is { } n) s.UserName = n.Trim()[..Math.Min(n.Trim().Length, 60)];
                    if (body["pc_name"]?.GetValue<string>() is { } pc) s.PcName = pc.Trim()[..Math.Min(pc.Trim().Length, 60)];
                    if (body["personality"]?.GetValue<string>() is "formal" or "rioplatense") s.Personality = body["personality"]!.GetValue<string>();
                    if (body["voice"]?.GetValue<string>() is { } v && Live.Voices.Contains(v)) s.GoogleVoice = v;
                    if (body["only_when_called"] is JsonValue w) s.OnlyWhenCalled = w.GetValue<bool>();
                    if (body["allow_power"] is JsonValue a) s.AllowPower = a.GetValue<bool>();
                });
                // Voz y forma de hablar nuevas: se reconecta la escucha.
                if (Settings.Current.Listen) { await live.StopAsync(); live.Start(); }
                break;
            default:
                res.StatusCode = 404;
                res.Close();
                return;
        }
        await Send(res, State().ToJsonString(), "application/json");
    }

    static async Task Send(HttpListenerResponse res, string text, string type)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.ContentType = type;
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    JsonObject State()
    {
        var s = Settings.Current;
        var connected = link.Connected;
        var phones = new JsonArray(store.Devices.Select(d => (JsonNode)new JsonObject
        {
            ["id"] = d.Id, ["name"] = d.Name,
            ["connected"] = connected.Any(c => c.Id == d.Id),
            ["via"] = connected.FirstOrDefault(c => c.Id == d.Id) is { } c ? (c.ViaRelay ? "Internet" : c.Address) : null,
        }).ToArray());
        JsonObject? pairing = null;
        if (link.Pairing is { } w)
        {
            using var gen = new QRCodeGenerator();
            var data = gen.CreateQrCode(w.QrPayload(store.PcId, store.PcName, store.Key.PublicSpki), QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(8, [0x0E, 0x0A, 0x1E], [0xFF, 0xFF, 0xFF], true);
            pairing = new JsonObject
            {
                ["qr"] = "data:image/png;base64," + Convert.ToBase64String(png),
                ["code"] = w.ManualCode,
                ["seconds"] = (int)Math.Max(0, (w.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds),
            };
        }
        JsonArray lines;
        lock (live.Lines) lines = new JsonArray(live.Lines.TakeLast(20).Select(l => (JsonNode)new JsonObject { ["who"] = l.who, ["text"] = l.text, ["at"] = l.at.ToString("HH:mm") }).ToArray());
        JsonArray orders;
        lock (history) orders = new JsonArray(history.TakeLast(15).Reverse<CommandRecord>().Select(r => (JsonNode)new JsonObject
            { ["at"] = r.At.ToLocalTime().ToString("HH:mm"), ["intent"] = r.Intent, ["status"] = r.Status, ["message"] = r.Message, ["device"] = r.Device }).ToArray());
        return new JsonObject
        {
            ["version"] = Program.Version,
            ["pc"] = store.PcName,
            ["phones"] = phones,
            ["pairing"] = pairing,
            ["listen"] = s.Listen,
            ["state"] = live.State,
            ["awake"] = live.InConversation,
            ["has_key"] = Secrets.Get(Secrets.Google).Length > 0,
            ["lines"] = lines,
            ["orders"] = orders,
            ["log"] = Log.Tail(40),
            ["settings"] = new JsonObject
            {
                ["user_name"] = s.UserName, ["pc_name"] = s.PcName, ["personality"] = s.Personality, ["voice"] = s.GoogleVoice,
                ["only_when_called"] = s.OnlyWhenCalled, ["allow_power"] = s.AllowPower,
            },
            ["voices"] = new JsonArray(Live.Voices.Select(v => (JsonNode)v).ToArray()),
            ["tools"] = new JsonObject
            {
                ["audio"] = Sh.Has("parecord") || Sh.Has("pw-record"), ["volumen"] = Sh.Has("wpctl") || Sh.Has("pactl"),
                ["musica"] = Sh.Has("playerctl"), ["ventanas"] = Sh.Has("wmctrl"), ["avisos"] = Sh.Has("notify-send"),
            },
        };
    }

    public void Dispose() { try { http.Stop(); http.Close(); } catch (Exception) { } }
}
