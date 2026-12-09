using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http;
using System.Net.WebSockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace LucyRemota.Modules;

/// <summary>
/// Música «a escondidas»: YouTube Music en un Chrome (o Edge) propio de Lucy, con la ventana oculta
/// (ni en pantalla ni en la barra de tareas). Lucy lo maneja por dentro (protocolo de depuración de
/// Chrome, sólo en 127.0.0.1): abre la canción, comprueba que suene, pausa, sigue, pasa y dice qué
/// suena. Usa un perfil aparte (%LOCALAPPDATA%\LucyRemota\musica-oculta), así no choca con tu Chrome;
/// para usar tu cuenta se inicia sesión una vez desde Ajustes. Se cierra solo tras 20 min en pausa.
/// </summary>
static partial class HiddenMusic
{
    static readonly HttpClient Local = new() { Timeout = TimeSpan.FromSeconds(3) };
    static readonly SemaphoreSlim Gate = new(1, 1);
    static Process? browser;
    static Cdp? page;
    static DateTime lastActive = DateTime.UtcNow;
    static System.Threading.Timer? reaper;

    public static string Profile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LucyRemota", "musica-oculta");

    /// <summary>¿Hay un reproductor oculto abierto?</summary>
    public static bool Running => page is { IsOpen: true };

    /// <summary>
    /// Pone el video [videoId] de YouTube Music (con su radio, así siguen canciones parecidas) y espera a
    /// que suene. Devuelve null si sonó, o el motivo si no.
    /// </summary>
    public static async Task<string?> PlayAsync(string videoId, CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try
        {
            var cdp = await EnsureAsync(ct);
            if (cdp == null) return "no hay Chrome ni Edge para abrirlo oculto";
            var url = $"https://music.youtube.com/watch?v={videoId}&list=RDAMVM{videoId}";
            await cdp.SendAsync("Page.navigate", new JsonObject { ["url"] = url }, ct);
            var sw = Stopwatch.StartNew();
            var nudged = false;
            while (sw.Elapsed < TimeSpan.FromSeconds(20))
            {
                await Task.Delay(500, ct);
                var s = (await cdp.EvalAsync(StateJs, ct)) is JsonValue v && v.TryGetValue<string>(out var str) ? str : null;
                if (s == "playing") { lastActive = DateTime.UtcNow; return null; }
                if (!nudged && sw.Elapsed > TimeSpan.FromSeconds(5) && s == "paused")
                {
                    nudged = true;
                    await cdp.EvalAsync(PlayJs, ct);
                }
            }
            return "YouTube Music no arrancó la canción";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception e) { Log.Write("Música oculta: " + e.Message); return e.Message; }
        finally { Gate.Release(); }
    }

    /// <summary>(sonando, título, artista) del reproductor oculto, o null si no hay.</summary>
    public static async Task<(bool playing, string title, string artist)?> StateAsync(CancellationToken ct = default)
    {
        if (!Running) return null;
        try
        {
            var o = await page!.EvalAsync(InfoJs, ct) as JsonObject;
            if (o == null) return null;
            return (o["playing"]?.GetValue<bool>() == true, o["title"]?.ToString() ?? "", o["artist"]?.ToString() ?? "");
        }
        catch (Exception) { return null; }
    }

    public static Task<bool> PauseAsync(CancellationToken ct = default) => Run("(()=>{const v=document.querySelector('video');if(!v)return false;v.pause();return true})()", ct);
    public static Task<bool> ResumeAsync(CancellationToken ct = default) => Run(PlayJs, ct);
    public static Task<bool> NextAsync(CancellationToken ct = default) => Run(Click("next-button"), ct);
    public static Task<bool> PreviousAsync(CancellationToken ct = default) => Run(Click("previous-button"), ct);

    static string Click(string cls) => $"(()=>{{const b=document.querySelector('ytmusic-player-bar .{cls}');if(!b)return false;b.click();return true}})()";

    static async Task<bool> Run(string js, CancellationToken ct)
    {
        if (!Running) return false;
        try
        {
            lastActive = DateTime.UtcNow;
            return (await page!.EvalAsync(js, ct))?.GetValue<bool>() == true;
        }
        catch (Exception) { return false; }
    }

    /// <summary>Cierra el reproductor oculto (al salir de Lucy, o tras un rato en pausa).</summary>
    public static void Stop()
    {
        try { page?.Dispose(); } catch { }
        page = null;
        try { if (browser is { HasExited: false }) browser.Kill(entireProcessTree: true); } catch { }
        browser = null;
    }

    /// <summary>
    /// Abre el mismo perfil a la vista para iniciar sesión en YouTube Music (una vez); después la música
    /// a escondidas usa tu cuenta (tus listas, sin publicidad si tenés Premium).
    /// </summary>
    public static bool OpenForLogin()
    {
        Stop();
        var exe = Browser();
        if (exe == null) return false;
        Directory.CreateDirectory(Profile);
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false };
        psi.ArgumentList.Add("--user-data-dir=" + Profile);
        psi.ArgumentList.Add("--no-first-run");
        psi.ArgumentList.Add("--no-default-browser-check");
        psi.ArgumentList.Add("https://accounts.google.com/ServiceLogin?continue=https://music.youtube.com/");
        using var _ = Process.Start(psi);
        return true;
    }

    static string? Browser() => AppsModule.BrowserPath("chrome.exe") ?? AppsModule.BrowserPath("msedge.exe");

    // ------------------------------------------------------------------ navegador oculto

    static async Task<Cdp?> EnsureAsync(CancellationToken ct)
    {
        if (page is { IsOpen: true } p) return p;
        page?.Dispose();
        page = null;
        Directory.CreateDirectory(Profile);
        var portFile = Path.Combine(Profile, "DevToolsActivePort");

        // Uno que quedó abierto (por ejemplo, si Lucy se reinició): se reusa.
        if (await AttachAsync(portFile, ct) is { } reused) return page = reused;

        // Si el perfil está abierto a la vista (iniciando sesión), no se puede usar oculto: se cierra.
        KillProfileProcesses();
        try { File.Delete(portFile); } catch { }
        var exe = Browser();
        if (exe == null) return null;
        var psi = new ProcessStartInfo(exe) { UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden };
        foreach (var a in new[]
        {
            "--user-data-dir=" + Profile, "--remote-debugging-port=0", "--remote-debugging-address=127.0.0.1",
            "--no-first-run", "--no-default-browser-check", "--disable-sync", "--lang=es",
            "--autoplay-policy=no-user-gesture-required",
            "--disable-background-timer-throttling", "--disable-renderer-backgrounding", "--disable-backgrounding-occluded-windows",
            "--disable-features=CalculateNativeWinOcclusion,Translate",
            "--window-position=-32000,-32000", "--window-size=1024,700", "about:blank",
        }) psi.ArgumentList.Add(a);
        browser = Process.Start(psi);
        if (browser == null) return null;
        _ = HideWindowsAsync(browser.Id);
        for (var i = 0; i < 60 && !ct.IsCancellationRequested; i++)
        {
            await Task.Delay(250, ct);
            if (await AttachAsync(portFile, ct) is { } cdp)
            {
                reaper ??= new System.Threading.Timer(_ => Reap(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
                return cdp;
            }
        }
        Stop();
        return null;
    }

    static async Task<Cdp?> AttachAsync(string portFile, CancellationToken ct)
    {
        try
        {
            if (!File.Exists(portFile)) return null;
            var lines = await File.ReadAllLinesAsync(portFile, ct);
            if (lines.Length < 1 || !int.TryParse(lines[0], out var port)) return null;
            var list = JsonNode.Parse(await Local.GetStringAsync($"http://127.0.0.1:{port}/json/list", ct))?.AsArray();
            var ws = list?.Select(x => x?.AsObject()).FirstOrDefault(x => x?["type"]?.ToString() == "page")?["webSocketDebuggerUrl"]?.ToString();
            if (ws == null)
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, $"http://127.0.0.1:{port}/json/new?about:blank");
                using var res = await Local.SendAsync(req, ct);
                ws = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))?["webSocketDebuggerUrl"]?.ToString();
            }
            if (ws == null) return null;
            var cdp = new Cdp();
            await cdp.ConnectAsync(new Uri(ws), ct);
            return cdp;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Oculta cada ventana que abra el navegador (Chrome a veces la muestra un instante).</summary>
    static async Task HideWindowsAsync(int pid)
    {
        for (var i = 0; i < 100; i++)
        {
            foreach (var h in Native.WinUi.TopLevel())
                if (GetWindowThreadProcessId(h, out var owner) != 0 && owner == pid) Native.Win32.ShowWindow(h, 0 /* SW_HIDE */);
            await Task.Delay(i < 40 ? 50 : 300);
        }
    }

    static void KillProfileProcesses()
    {
        try
        {
            using var q = new System.Management.ManagementObjectSearcher("SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name='chrome.exe' OR Name='msedge.exe'");
            foreach (var o in q.Get())
            {
                if (o["CommandLine"] is not string cmd || !cmd.Contains(Profile, StringComparison.OrdinalIgnoreCase)) continue;
                try { Process.GetProcessById(Convert.ToInt32(o["ProcessId"])).Kill(entireProcessTree: true); } catch { }
            }
        }
        catch (Exception) { }
    }

    /// <summary>Tras 20 minutos sin sonar, se cierra para no ocupar memoria.</summary>
    static void Reap()
    {
        if (!Running) return;
        var st = StateAsync().GetAwaiter().GetResult();
        if (st is { playing: true }) { lastActive = DateTime.UtcNow; return; }
        if (DateTime.UtcNow - lastActive > TimeSpan.FromMinutes(20)) { Log.Write("Música oculta: cerrada tras 20 min en pausa"); Stop(); }
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint hWnd, out int pid);

    const string StateJs = "(()=>{const v=document.querySelector('video');if(!v)return 'none';return (!v.paused&&v.currentTime>0)?'playing':'paused'})()";
    const string PlayJs = "(()=>{const v=document.querySelector('video');if(!v)return false;v.play().catch(()=>{});const b=document.querySelector('#play-pause-button');if(v.paused&&b)b.click();return true})()";
    const string InfoJs = "(()=>{const v=document.querySelector('video');const m=navigator.mediaSession&&navigator.mediaSession.metadata;" +
        "const t=m?m.title:((document.querySelector('ytmusic-player-bar .title')||{}).textContent||'');" +
        "return {playing:!!v&&!v.paused,title:t||'',artist:m?(m.artist||''):''}})()";

    /// <summary>Cliente mínimo del protocolo de depuración de Chrome (una pestaña).</summary>
    sealed class Cdp : IDisposable
    {
        readonly ClientWebSocket ws = new();
        readonly SemaphoreSlim sending = new(1, 1);
        readonly ConcurrentDictionary<int, TaskCompletionSource<JsonNode?>> pending = new();
        int next;

        public bool IsOpen => ws.State == WebSocketState.Open;

        public async Task ConnectAsync(Uri uri, CancellationToken ct)
        {
            await ws.ConnectAsync(uri, ct);
            _ = Task.Run(ReceiveLoop);
        }

        public async Task<JsonNode?> SendAsync(string method, JsonObject? args, CancellationToken ct)
        {
            var id = Interlocked.Increment(ref next);
            var tcs = new TaskCompletionSource<JsonNode?>(TaskCreationOptions.RunContinuationsAsynchronously);
            pending[id] = tcs;
            var msg = new JsonObject { ["id"] = id, ["method"] = method, ["params"] = args ?? new JsonObject() };
            var bytes = Encoding.UTF8.GetBytes(msg.ToJsonString());
            await sending.WaitAsync(ct);
            try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct); }
            finally { sending.Release(); }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            await using var _ = timeout.Token.Register(() => tcs.TrySetCanceled());
            try { return await tcs.Task; }
            finally { pending.TryRemove(id, out _); }
        }

        public async Task<JsonNode?> EvalAsync(string js, CancellationToken ct)
        {
            var r = await SendAsync("Runtime.evaluate", new JsonObject { ["expression"] = js, ["returnByValue"] = true, ["awaitPromise"] = true }, ct);
            return r?["result"]?["value"]?.DeepClone();
        }

        async Task ReceiveLoop()
        {
            var buf = new byte[64 * 1024];
            var sb = new MemoryStream();
            try
            {
                while (ws.State == WebSocketState.Open)
                {
                    var r = await ws.ReceiveAsync(buf, CancellationToken.None);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    sb.Write(buf, 0, r.Count);
                    if (!r.EndOfMessage) continue;
                    var node = JsonNode.Parse(sb.ToArray());
                    sb.SetLength(0);
                    if (node?["id"] is { } idNode && pending.TryGetValue(idNode.GetValue<int>(), out var tcs))
                    {
                        if (node["error"] is { } err) tcs.TrySetException(new Exception(err["message"]?.ToString() ?? "error"));
                        else tcs.TrySetResult(node["result"]);
                    }
                }
            }
            catch (Exception) { }
            foreach (var t in pending.Values) t.TrySetCanceled();
        }

        public void Dispose()
        {
            try { ws.Abort(); } catch { }
            ws.Dispose();
        }
    }
}
