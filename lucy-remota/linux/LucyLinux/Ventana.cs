using System.Text.Json;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Link;
using LucyRemota.Core.Security;
using LucyRemota.Linux;
using LucyRemota.Modules;
using Photino.NET;
using QRCoder;
using UserError = LucyRemota.UI.UserError;

namespace LucyRemota;

/// <summary>
/// La ventana de Lucy Remota en Linux: la MISMA página que en Windows (visuales/panel.html, diseño de
/// Jarvis con los colores de Lucy) en una ventana nativa con el motor web del sistema (WebKitGTK), los
/// mismos pedidos y avisos, el ícono en la bandeja y el globito flotante. Al cerrarla queda en la bandeja.
/// </summary>
sealed class Ventana
{
    const string Titulo = "Lucy Remota";
    readonly PcLink link;
    readonly IPcStore store;
    readonly History history;
    readonly AppsModule apps;
    readonly CommandRegistry registry;
    readonly bool startHidden;
    static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    PhotinoWindow win = null!;
    IntPtr gtkWin;
    volatile bool ready, visible = true, exiting;
    LiveLucy? live;
    Updater.Release? pendingUpdate;
    bool installing;
    readonly Dictionary<int, TaskCompletionSource<bool>> confirms = new();
    int confirmIds;
    long lastLevelPush;
    readonly List<Timer> timers = [];

    public Ventana(PcLink link, IPcStore store, History history, AppsModule apps, CommandRegistry registry, bool startHidden)
    {
        this.link = link;
        this.store = store;
        this.history = history;
        this.apps = apps;
        this.registry = registry;
        this.startHidden = startHidden || AppSettings.Current.HideApp;
    }

    // ------------------------------------------------------------------ ventana

    public void Run()
    {
        var page = Extraer();
        var (sw, sh) = Gtk.ScreenSize();
        win = new PhotinoWindow()
            .SetTitle(Titulo)
            .SetIconFile(Plataforma.IconoPath)
            .SetUseOsDefaultSize(false)
            .SetSize(Math.Min(1320, Math.Max(960, sw - 40)), Math.Min(820, Math.Max(600, sh - 80)))
            .SetMinSize(960, 600)
            .SetContextMenuEnabled(false)
            .SetDevToolsEnabled(false)
            .SetLogVerbosity(0)
            .Center();
        win.RegisterWebMessageReceivedHandler((_, json) => _ = OnMessageAsync(json));
        // La X no cierra: esconde (queda en la bandeja). «Salir» cierra del todo.
        win.RegisterWindowClosingHandler((_, _) =>
        {
            if (exiting) return false;
            Esconder();
            return true;
        });
        win.RegisterWindowCreatedHandler((_, _) =>
        {
            gtkWin = Gtk.FindWindow(Titulo);
            ArmarBandeja();
            Globito.Create();
            Globito.OpenRequested = Mostrar;
            if (startHidden) Esconder();
            Arrancar();
        });
        win.RegisterFocusInHandler((_, _) => UpdateMini());
        win.RegisterFocusOutHandler((_, _) => UpdateMini());
        win.RegisterMinimizedHandler((_, _) => UpdateMini());
        win.RegisterRestoredHandler((_, _) => UpdateMini());
        var clean = new string((AppSettings.Current.Visual ?? "").Where(char.IsLetterOrDigit).ToArray());
        win.Load(new Uri("file://" + page + "?visual=" + clean));
        win.WaitForClose();
        foreach (var t in timers) t.Dispose();
    }

    /// <summary>Saca la página y sus dibujos a la carpeta de datos, con el puente de mensajes de Linux.</summary>
    static string Extraer()
    {
        var dir = Path.Combine(Paths.Data, "visuales");
        Directory.CreateDirectory(dir);
        var asm = typeof(Ventana).Assembly;
        foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("visuales/", StringComparison.Ordinal)))
        {
            using var s = asm.GetManifestResourceStream(name)!;
            using var r = new StreamReader(s);
            var text = r.ReadToEnd();
            if (name == "visuales/panel.html") text = ParaLinux(text);
            File.WriteAllText(Path.Combine(dir, name["visuales/".Length..]), text);
        }
        return Path.Combine(dir, "panel.html");
    }

    /// <summary>
    /// La página habla con «chrome.webview» (WebView2). Acá el puente es el de la ventana nativa
    /// (window.external): se agrega uno igual por delante, y los textos que nombran Windows se adaptan.
    /// </summary>
    static string ParaLinux(string html)
    {
        const string shim = """
            <script>
            (function () {
              var oyentes = [];
              window.chrome = window.chrome || {};
              window.chrome.webview = {
                postMessage: function (o) { window.external.sendMessage(JSON.stringify(o)); },
                addEventListener: function (t, cb) { if (t === "message") oyentes.push(cb); }
              };
              window.external.receiveMessage(function (s) {
                var d; try { d = JSON.parse(s); } catch (e) { return; }
                oyentes.forEach(function (cb) { cb({ data: d }); });
              });
            })();
            </script>
            """;
        var i = html.IndexOf("<head>", StringComparison.OrdinalIgnoreCase);
        html = i >= 0 ? html.Insert(i + 6, shim) : shim + html;
        foreach (var (a, b) in new[]
        {
            ("El predeterminado de Windows", "El predeterminado del sistema"),
            ("Iniciar con Windows", "Iniciar al entrar a la sesión"),
            ("Windows y Archivos de programas", "el sistema (/usr, /etc y demás)"),
            ("cifrada para tu usuario de Windows.", "guardada en tu carpeta, que sólo tu usuario puede leer."),
            ("Menú Inicio", "Menú de aplicaciones"),
        })
            html = html.Replace(a, b);
        return html;
    }

    void Gui(Action a)
    {
        try { win.Invoke(() => Gtk.Safe(a)); } catch (Exception e) { Log.Write("Ventana: " + e.Message); }
    }

    public void Mostrar() => Gui(() =>
    {
        if (gtkWin == IntPtr.Zero) gtkWin = Gtk.FindWindow(Titulo);
        if (gtkWin == IntPtr.Zero) return;
        Gtk.gtk_widget_show_all(gtkWin);
        Gtk.gtk_window_deiconify(gtkWin);
        Gtk.gtk_window_present(gtkWin);
        visible = true;
        UpdateMini();
    });

    void Esconder()
    {
        void Hide()
        {
            if (gtkWin == IntPtr.Zero) gtkWin = Gtk.FindWindow(Titulo);
            if (gtkWin != IntPtr.Zero) Gtk.gtk_widget_hide(gtkWin);
            visible = false;
            UpdateMini();
        }
        Gui(Hide);
    }

    void ArmarBandeja()
    {
        var menu = Gtk.Menu(
            ("Abrir", Mostrar),
            ("Vincular teléfono", () => { Mostrar(); Push(new { evento = "pestana", id = "conexion" }); Push(new { evento = "vincular" }); }),
            ("Ajustes", () => { Mostrar(); Push(new { evento = "ajustes" }); }),
            (null, null),
            ("Ver registro", () => Sh.Open(Paths.File("registro.txt"))),
            (null, null),
            ("Salir", Salir));
        Gtk.Tray(Plataforma.IconoPath, Mostrar, menu);
        Gtk.TrayVisible(!AppSettings.Current.HideApp);
    }

    public void Salir()
    {
        exiting = true;
        try { live?.StopAsync().Wait(3000); } catch (Exception) { }
        Gui(() => { Gtk.TrayVisible(false); Globito.Hide(); });
        try { win.Invoke(win.Close); } catch (Exception) { }
    }

    // ------------------------------------------------------------------ mensajes con la página

    async Task OnMessageAsync(string json)
    {
        int id = 0;
        object reply;
        try
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out id)) return;
            var cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "";
            var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
            if (cmd == "inicio") ready = true;
            var data = await HandleAsync(cmd, args);
            reply = new { id, ok = true, data };
        }
        catch (JsonException) { return; }
        catch (Exception e)
        {
            Log.Write($"Ventana: {e.GetType().Name}: {e.Message}");
            reply = new { id, ok = false, error = e is UserError or FileGuard.Refused ? e.Message : "No se pudo: " + e.Message };
        }
        Send(reply);
    }

    void Send(object message)
    {
        try { win.SendWebMessage(JsonSerializer.Serialize(message, Json)); }
        catch (Exception e) { Log.Write("Ventana: no pude avisar a la página: " + e.Message); }
    }

    /// <summary>Un aviso para la página ({evento: "...", ...}). Antes de cargar no hace falta.</summary>
    void Push(object message) { if (ready && !exiting) Send(message); }

    // ------------------------------------------------------------------ arranque

    void Arrancar()
    {
        link.ConnectionsChanged += () => { RefreshStatus(); PushPhones(); };
        link.DevicesChanged += () => { RefreshStatus(); PushPhones(); };
        link.Paired += d =>
        {
            Push(new { evento = "vinculado", nombre = d.Name });
            Notify("Lucy Remota", $"Vinculada con {d.Name}.");
            RefreshStatus();
        };
        PcNotices.Shown += (title, text) => Notify(title, text);
        history.Added += r =>
        {
            Push(new { evento = "orden", orden = Item(r) });
            RefreshStatus();
            if (AppSettings.Current.NotifyOrders) Notify($"Lucy Remota · {Friendly.GetValueOrDefault(r.Intent, r.Intent)}", r.Message);
        };
        Every(TimeSpan.FromSeconds(3), RefreshStatus);
        // Versiones nuevas: al rato de abrir y después cada media hora (si está activado).
        timers.Add(new Timer(async _ => { if (AppSettings.Current.CheckUpdates) await CheckUpdatesAsync(); }, null, TimeSpan.FromSeconds(15), TimeSpan.FromMinutes(30)));
        timers.Add(new Timer(_ => SetupLive(), null, TimeSpan.FromMilliseconds(1200), Timeout.InfiniteTimeSpan));
        Every(TimeSpan.FromMilliseconds(500), UpdateMini);
    }

    void Every(TimeSpan each, Action a) => timers.Add(new Timer(_ => { try { a(); } catch (Exception e) { Log.Write("Ventana: " + e.Message); } }, null, each, each));

    void Notify(string title, string text)
    {
        if (!AppSettings.Current.ShowNotifications || AppSettings.Current.HideApp) return;
        Plataforma.Notificar(title, text);
    }

    // ------------------------------------------------------------------ escucha continua

    readonly object liveGate = new();

    void SetupLive()
    {
        lock (liveGate)
        {
            if (live != null) return;
            live = new LiveLucy(registry);
        }
        live.StateChanged += st => { Push(new { evento = "voz", estado = st }); PushLive(); UpdateMini(); };
        live.Line += (who, text) => { Push(new { evento = "linea", quien = who, texto = text }); Gui(() => Globito.SetLine(who, text)); };
        live.Latency += sec => Push(new { evento = "latencia", s = sec });
        live.Level += v =>
        {
            Globito.SetLevel(v);
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastLevelPush) < 50) return;
            Interlocked.Exchange(ref lastLevelPush, now);
            Push(new { evento = "nivel", v });
        };
        live.AwakeChanged += _ => { PushLive(); UpdateMini(); };
        live.ReminderFired += r =>
        {
            Push(new { evento = "linea", quien = "sistema", texto = "⏰ " + r.Text });
            Gui(() => Globito.SetLine("sistema", "⏰ " + r.Text));
            Plataforma.Notificar("Recordatorio de Lucy", r.Text);
        };
        live.Confirm = AskAsync;
        if (AppSettings.Current.LocalMode && Secrets.Get(Secrets.Google).Length > 0) live.Start();
        PushLive();
    }

    DateTime miniUntil;

    /// <summary>Las mismas reglas que en Windows: el globito aparece cuando Lucy te habla o espera tu respuesta y la ventana no está al frente.</summary>
    void UpdateMini()
    {
        if (live == null || exiting) return;
        var st = live.State;
        var text = st switch
        {
            "listening" => live.InConversation ? "Te escucho…" : "Decile «Lucy»",
            "thinking" => "Pensando…", "speaking" => "Hablando…",
            _ => AppSettings.Current.LocalMode ? "Conectando…" : "Apagada",
        };
        var talking = st is "thinking" or "speaking";
        if (talking) miniUntil = DateTime.Now.AddSeconds(live.Dismissed ? 0.5 : 4);
        else if (live.Dismissed && miniUntil > DateTime.Now.AddSeconds(0.5)) miniUntil = DateTime.Now.AddSeconds(0.5);
        var opacity = Math.Clamp(AppSettings.Current.MiniOpacity, 30, 100) / 100.0;
        Gui(() =>
        {
            Globito.SetState(st, text);
            Globito.Opacity(opacity);
            var active = gtkWin != IntPtr.Zero && visible && Gtk.gtk_window_is_active(gtkWin) != 0;
            var allowed = AppSettings.Current.MiniWidget && AppSettings.Current.LocalMode && live.Running && !active;
            var show = allowed && (talking || live.InConversation || DateTime.Now < miniUntil);
            if (show && !Globito.Visible) Globito.Show();
            else if (!show && Globito.Visible) Globito.Hide();
        });
    }

    object LiveEvent()
    {
        var on = AppSettings.Current.LocalMode;
        var text = !on ? "Apagada: Lucy PC recibe las órdenes de Lucy de Android" : Secrets.Get(Secrets.Google).Length == 0 ? "Falta la clave de Google" : live?.State switch
        {
            "listening" => live.Awake ? (AppSettings.Current.OnlyWhenCalled ? "En charla con vos" : "Escuchando") : "Atenta: decile «Lucy»",
            "thinking" => "Pensando", "speaking" => "Hablando", _ => "Conectando…",
        };
        return new { evento = "vivo", activa = on, texto = text, despierta = live?.Awake ?? false, llamado = AppSettings.Current.OnlyWhenCalled };
    }

    void PushLive() => Push(LiveEvent());

    async Task RestartLiveAsync()
    {
        if (live == null || !AppSettings.Current.LocalMode) return;
        await live.StopAsync();
        live.Start();
        PushLive();
    }

    Task<bool> AskAsync(string question)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Mostrar();
        if (ready)
        {
            int id;
            lock (confirms) { id = ++confirmIds; confirms[id] = tcs; }
            Push(new { evento = "confirmar", id, texto = question });
        }
        else tcs.TrySetResult(false);
        _ = Task.Delay(60_000).ContinueWith(_ => tcs.TrySetResult(false), TaskScheduler.Default);
        return tcs.Task;
    }

    static readonly Dictionary<string, string> Links = new()
    {
        ["clave"] = "https://aistudio.google.com/apikey",
        ["elevenlabs"] = "https://elevenlabs.io/app/settings/api-keys",
    };

    static async Task<string> TestGoogleKeyAsync(string key)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://generativelanguage.googleapis.com/v1beta/models?pageSize=1");
        req.Headers.Add("x-goog-api-key", key);
        HttpResponseMessage res;
        try { res = await http.SendAsync(req); }
        catch (Exception) { throw new UserError("No pude llegar a Google. Revisá la conexión a Internet."); }
        using (res)
        {
            if (res.IsSuccessStatusCode) return "La clave anda.";
            if ((int)res.StatusCode is 400 or 401 or 403) throw new UserError("Google rechazó la clave: está mal copiada, se borró o la bloquearon.");
            if ((int)res.StatusCode == 429) throw new UserError("La clave anda, pero Google pidió esperar (límite de uso).");
            throw new UserError($"Google respondió {(int)res.StatusCode}. Probá de nuevo en un rato.");
        }
    }

    // ------------------------------------------------------------------ pedidos de la página

    static string Str(JsonElement a, string key) => a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static readonly Dictionary<string, Action<AppSettings, bool>> Switches = new()
    {
        ["StartMinimized"] = (s, v) => s.StartMinimized = v, ["AllowEmail"] = (s, v) => s.AllowEmail = v, ["AllowWeb"] = (s, v) => s.AllowWeb = v,
        ["HiddenMusic"] = (s, v) => s.HiddenMusic = v, ["UseRelay"] = (s, v) => s.UseRelay = v, ["SaveHistory"] = (s, v) => s.SaveHistory = v,
        ["NotifyOrders"] = (s, v) => s.NotifyOrders = v, ["ShowNotifications"] = (s, v) => s.ShowNotifications = v,
        ["MiniWidget"] = (s, v) => s.MiniWidget = v, ["AllowControl"] = (s, v) => s.AllowControl = v, ["CheckUpdates"] = (s, v) => s.CheckUpdates = v, ["AutoUpdate"] = (s, v) => s.AutoUpdate = v, ["AllowApps"] = (s, v) => s.AllowApps = v,
    };

    static void Change(Action<AppSettings> a) => AppSettings.Update(a);

    internal async Task<object?> HandleAsync(string cmd, JsonElement a)
    {
        switch (cmd)
        {
            case "inicio": return Snapshot();
            case "visual":
                var vid0 = new string(Str(a, "id").Where(char.IsLetterOrDigit).ToArray());
                if (vid0.Length > 0) Change(x => x.Visual = vid0);
                return null;
            case "vincular":
            {
                var w = link.StartPairing();
                using var gen = new QRCodeGenerator();
                var data = gen.CreateQrCode(w.QrPayload(store.PcId, store.PcName, store.Key.PublicSpki), QRCodeGenerator.ECCLevel.M);
                var png = new PngByteQRCode(data).GetGraphic(8, [0x0E, 0x0A, 0x1E], [0xFF, 0xFF, 0xFF], true);
                return new { qr = "data:image/png;base64," + Convert.ToBase64String(png), codigo = PairingCodes.Pretty(w.ManualCode), segundos = Math.Max(1, (int)(w.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds) };
            }
            case "cancelar-vinculo":
                if (link.Pairing != null) link.CancelPairing();
                return null;
            case "desvincular":
                await link.UnpairAsync(Str(a, "id"));
                PushPhones();
                RefreshStatus();
                return null;
            case "relay":
            {
                var url = Str(a, "url").Trim();
                if (url.Length == 0) url = RelayClient.DefaultUrl;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) throw new UserError("La dirección del relé tiene que empezar con https://");
                if (url != AppSettings.Current.RelayUrl) Change(x => x.RelayUrl = url);
                return url;
            }
            case "ajuste": SetFromPage(Str(a, "clave"), a.TryGetProperty("valor", out var v) ? v : default); return null;
            // La «Lucy local» de antes era un programa aparte de Windows: en Linux la escucha va por dentro («Escuchar siempre»).
            case "local": throw new UserError("En Linux, Lucy escucha por dentro: prendé «Escuchar siempre».");
            case "microfonos":
            {
                var list = new List<string> { "El predeterminado del sistema" };
                list.AddRange(LiveLucy.Microphones());
                return new { lista = list, actual = "El predeterminado del sistema" };
            }
            case "microfono": throw new UserError("Elegí el micrófono en el engranaje › Escucha.");
            case "programas":
            {
                var q = Str(a, "q").Trim();
                if (q.Length == 0) return Array.Empty<object>();
                var hits = await apps.SearchAsync(q, 6);
                return hits.Select(h => new { id = h.Id, nombre = h.Name, donde = Where(h) }).ToList();
            }
            case "abrir-programa":
            {
                var name = Str(a, "nombre");
                if (!await apps.OpenAsync(Str(a, "id"))) throw new UserError($"No pude abrir {name}.");
                Log.Write($"Programas: abrí «{name}» desde el buscador");
                return null;
            }
            case "borrar-historial": history.Clear(); return null;
            case "apps-musica": return (await apps.MusicAppsAsync()).Select(x => x.Name).ToList();
            case "buscar-actualizacion": return await CheckNowAsync();
            case "instalar-actualizacion":
                if (pendingUpdate == null) throw new UserError("No hay una versión nueva.");
                _ = InstallUpdateAsync(pendingUpdate);
                return null;
            case "permisos-usb":
                try { return await Task.Run(() => PhoneSetup.GrantAllAsync(m => Log.Write("Permisos: " + m))); }
                catch (Exception e) { Log.Write("Permisos: " + e); throw new UserError("No pude terminar: " + e.Message); }
            case "abrir-registro": Sh.Open(Paths.File("registro.txt")); return null;
            case "abrir-carpeta": Sh.Open(Paths.Data); return null;
            case "salir": _ = Task.Run(Salir); return null;
            case "confirmacion":
            {
                var cid = a.TryGetProperty("id", out var ce) && ce.TryGetInt32(out var n) ? n : 0;
                TaskCompletionSource<bool>? tcs;
                lock (confirms) confirms.Remove(cid, out tcs);
                tcs?.TrySetResult(a.TryGetProperty("si", out var si) && si.ValueKind == JsonValueKind.True);
                return null;
            }
            case "escucha":
            {
                var on = a.TryGetProperty("on", out var o) && o.ValueKind == JsonValueKind.True;
                if (on && Secrets.Get(Secrets.Google).Length == 0) throw new UserError("Primero pegá tu clave de Google en el engranaje › Clave de Google (es gratis).");
                Change(x => x.LocalMode = on);
                SetupLive();
                if (on) live?.Start();
                else if (live != null) await live.StopAsync();
                PushLive();
                return null;
            }
            case "despertar":
                if (live is not { Running: true }) throw new UserError("Prendé «Escuchar siempre» primero.");
                live.Wake();
                PushLive();
                return null;
            case "microfonos-vivo":
            {
                var list = new List<string> { "" };
                list.AddRange(LiveLucy.Microphones());
                var cur = AppSettings.Current.LiveMicrophone;
                return new { lista = list, actual = list.Contains(cur) ? cur : "" };
            }
            case "escuchar-voz": return LiveLucy.Sample(Str(a, "id"));
            case "abrir-web":
                if (Links.TryGetValue(Str(a, "que"), out var link0)) Sh.Open(link0);
                return null;
            case "clave-probar":
            {
                var k = Str(a, "valor").Trim();
                if (k.Length == 0) k = Secrets.Get(Secrets.Google);
                if (k.Length == 0) throw new UserError("Todavía no hay ninguna clave guardada.");
                return await TestGoogleKeyAsync(k);
            }
            case "clave-guardar":
            {
                var k = Str(a, "valor").Trim();
                if (k.Length < 20 || k.Length > 200 || k.Any(char.IsWhiteSpace)) throw new UserError("Eso no parece una clave de Google (empieza con «AIza…»).");
                await TestGoogleKeyAsync(k);
                Secrets.Set(Secrets.Google, k);
                await RestartLiveAsync();
                return "Clave guardada y probada: anda.";
            }
            case "el-voces":
            {
                var k = Str(a, "clave").Trim();
                if (k.Length == 0) k = Secrets.Get(Secrets.ElevenLabs);
                if (k.Length == 0) throw new UserError("Pegá tu clave de ElevenLabs.");
                List<(string Id, string Name)> voices;
                try { voices = await ElevenLabsVoice.VoicesAsync(k); }
                catch (UserError) { throw; }
                catch (Exception) { throw new UserError("No pude llegar a ElevenLabs. Revisá la clave y la conexión."); }
                Secrets.Set(Secrets.ElevenLabs, k);
                return voices.Select(x => new { id = x.Id, nombre = x.Name }).ToList();
            }
            case "el-elegir":
            {
                var k = Str(a, "clave").Trim();
                if (k.Length > 0) Secrets.Set(Secrets.ElevenLabs, k);
                if (Secrets.Get(Secrets.ElevenLabs).Length == 0) throw new UserError("Pegá tu clave de ElevenLabs.");
                var vid = Str(a, "id").Trim();
                if (vid.Length is 0 or > 64 || !vid.All(char.IsLetterOrDigit)) throw new UserError("Ese ID de voz no es válido.");
                var vname = Str(a, "nombre").Trim();
                Change(x => { x.ElevenVoiceId = vid; x.ElevenVoiceName = vname.Length > 0 ? vname[..Math.Min(40, vname.Length)] : vid; x.VoiceSource = "elevenlabs"; });
                await RestartLiveAsync();
                return null;
            }
            case "el-probar":
            {
                var s = AppSettings.Current;
                if (s.ElevenVoiceId.Length == 0) throw new UserError("Primero elegí una voz.");
                var pcm = await new ElevenLabsVoice(Secrets.Get(Secrets.ElevenLabs), s.ElevenVoiceId).SampleAsync("Hola, soy Lucy. Así sueno con esta voz.");
                if (pcm == null) throw new UserError("ElevenLabs no devolvió audio (¿créditos, clave o permiso «Text to Speech»?).");
                LiveLucy.PlayWav(Wav(pcm, 24_000));
                return "¿Se escuchó bien?";
            }
            case "el-apagar":
                Change(x => { x.VoiceSource = "google"; x.ElevenVoiceId = ""; x.ElevenVoiceName = ""; });
                await RestartLiveAsync();
                return null;
            default: throw new UserError("Pedido desconocido.");
        }
    }

    void SetFromPage(string key, JsonElement value)
    {
        bool B() => value.ValueKind == JsonValueKind.True;
        string S() => value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
        switch (key)
        {
            case "PcName":
                var name = S().Trim();
                if (name.Length > 40 || name.Any(char.IsControl)) throw new UserError("Ese nombre no sirve (máximo 40 letras).");
                Change(x => x.PcName = name);
                break;
            case "Autostart":
                try { if (Autostart.Enabled != B()) Autostart.Enabled = B(); }
                catch (Exception e) { Log.Write("Inicio automático: " + e.Message); throw new UserError("No pude cambiar el inicio automático."); }
                break;
            case "FilesLevel":
                if (value.ValueKind != JsonValueKind.Number) throw new UserError("Nivel inválido.");
                var level = Math.Clamp(value.GetInt32(), 0, 3);
                Change(x => x.FilesLevel = level);
                break;
            case "MiniOpacity":
                if (value.ValueKind != JsonValueKind.Number) throw new UserError("Opacidad inválida.");
                var op = Math.Clamp(value.GetInt32(), 30, 100);
                Change(x => x.MiniOpacity = op);
                UpdateMini();
                break;
            case "MusicApp": var app = S(); Change(x => x.MusicApp = app); break;
            case "Personality":
                var per = S();
                if (per is not ("formal" or "formal-senora" or "informal")) throw new UserError("Personalidad desconocida.");
                Change(x => x.Personality = per);
                _ = RestartLiveAsync();
                break;
            case "Estetica":
                var est = S() == "jarvis" ? "jarvis" : "lucy";
                Change(x => { x.Estetica = est; x.EsteticaV = 1; });
                break;
            case "UserName":
                var user = S().Trim();
                if (user.Length > 40 || user.Any(char.IsControl)) throw new UserError("Ese nombre no sirve (máximo 40 letras).");
                Change(x => x.UserName = user);
                _ = RestartLiveAsync();
                break;
            case "GoogleVoice":
                var voice = S();
                if (!LiveLucy.Voices.Any(x => x.Id == voice)) throw new UserError("Esa voz no existe.");
                Change(x => x.GoogleVoice = voice);
                _ = RestartLiveAsync();
                break;
            case "VoiceSource":
                var src = S() == "elevenlabs" && AppSettings.Current.ElevenVoiceId.Length > 0 ? "elevenlabs" : "google";
                Change(x => x.VoiceSource = src);
                _ = RestartLiveAsync();
                break;
            case "OnlyWhenCalled": Change(x => x.OnlyWhenCalled = B()); _ = RestartLiveAsync(); break;
            case "Headphones": Change(x => x.Headphones = B()); _ = RestartLiveAsync(); break;
            case "LiveMicrophone":
                var mic = S();
                if (mic.Length > 0 && !LiveLucy.Microphones().Contains(mic)) throw new UserError("Ese micrófono no está.");
                Change(x => x.LiveMicrophone = mic);
                _ = RestartLiveAsync();
                break;
            case "HideApp":
                var hide = B();
                Change(x => x.HideApp = hide);
                Gui(() => Gtk.TrayVisible(!hide));
                if (hide) Esconder();
                break;
            default:
                if (!Switches.TryGetValue(key, out var set)) throw new UserError("Ajuste desconocido.");
                Change(x => set(x, B()));
                break;
        }
    }

    static byte[] Wav(byte[] pcm, int rate)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        w.Write("RIFF"u8); w.Write(36 + pcm.Length); w.Write("WAVE"u8);
        w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16);
        w.Write("data"u8); w.Write(pcm.Length); w.Write(pcm);
        w.Flush();
        return ms.ToArray();
    }

    // ------------------------------------------------------------------ datos para la página

    internal static readonly Dictionary<string, string> Friendly = new()
    {
        ["SET_VOLUME"] = "Volumen", ["MUTE_AUDIO"] = "Silencio", ["GET_VOLUME"] = "Consultar volumen",
        ["MEDIA_PLAY"] = "Poner música", ["MEDIA_PAUSE"] = "Pausar", ["MEDIA_RESUME"] = "Seguir música", ["MEDIA_NEXT"] = "Siguiente canción",
        ["MEDIA_PREVIOUS"] = "Canción anterior", ["MEDIA_NOW_PLAYING"] = "Qué suena", ["OPEN_APPLICATION"] = "Abrir programa",
        ["CLOSE_APPLICATION"] = "Cerrar programa", ["FOCUS_APPLICATION"] = "Mostrar programa", ["LIST_APPLICATIONS"] = "Lista de programas",
        ["OPEN_SYSTEM_PAGE"] = "Abrir", ["LOCK_SESSION"] = "Bloquear", ["SCREEN_OFF"] = "Apagar pantalla", ["SET_BRIGHTNESS"] = "Brillo",
        ["MINIMIZE_WINDOWS"] = "Minimizar todo", ["RESTORE_WINDOWS"] = "Mostrar ventanas", ["SLEEP"] = "Suspender", ["SHUTDOWN"] = "Apagar",
        ["RESTART"] = "Reiniciar", ["CANCEL_SHUTDOWN"] = "Cancelar apagado", ["GET_TIME"] = "Hora", ["GET_SYSTEM_INFO"] = "Estado de la PC",
        ["TAKE_SCREENSHOT"] = "Captura", ["GET_SCREEN"] = "Pantalla al teléfono", ["NOTIFY"] = "Aviso del teléfono", ["WEB_SEARCH"] = "Buscar en Google",
        ["LIST_FOLDER"] = "Ver carpeta", ["FIND_FILE"] = "Buscar archivo", ["OPEN_FILE"] = "Abrir archivo", ["READ_FILE"] = "Leer archivo",
        ["CREATE_FOLDER"] = "Crear carpeta", ["MOVE_ITEM"] = "Mover o renombrar", ["COPY_ITEM"] = "Copiar", ["CREATE_TEXT_FILE"] = "Crear texto",
        ["WRITE_WORD_DOCUMENT"] = "Documento de Word", ["DELETE_TO_TRASH"] = "A la papelera", ["DRAFT_EMAIL"] = "Correo listo", ["OPEN_WEBSITE"] = "Abrir sitio",
    };

    static readonly Dictionary<string, (string text, string kind)> StatusText = new()
    {
        [Status.Success] = ("Hecho", "ok"), [Status.Error] = ("Error", "mal"), [Status.Unsupported] = ("No disponible", "mal"),
        [Status.Invalid] = ("Inválida", "mal"), [Status.Expired] = ("Llegó tarde", "espera"), [Status.NeedsConfirmation] = ("Pidió confirmar", "espera"),
        [Status.Unauthorized] = ("No autorizado", "mal"), [Status.Busy] = ("Ocupada", "espera"),
    };

    static string Where(ProgramHit h) => h.Kind switch
    {
        "portable" => "Programa suelto · " + h.Id, "steam" => "Juego de Steam", "flatpak" => "Flatpak", "snap" => "Snap", _ => "Menú de aplicaciones",
    };

    static object Item(CommandRecord r)
    {
        var (text, kind) = StatusText.GetValueOrDefault(r.Status, (text: r.Status, kind: ""));
        return new { hora = r.At.ToString("o"), orden = Friendly.GetValueOrDefault(r.Intent, r.Intent), intent = r.Intent, mensaje = r.Message, estado = text, ok = r.Status == Status.Success, espera = kind == "espera", voz = r.Device == "Lucy PC (voz)" };
    }

    object Snapshot()
    {
        var s = AppSettings.Current;
        bool autostart;
        try { autostart = Autostart.Enabled; } catch (Exception) { autostart = false; }
        return new
        {
            version = Updater.CurrentName,
            visual = s.Visual,
            pc = Environment.MachineName,
            carpeta = Paths.Data,
            ajustes = new
            {
                s.PcName, Autostart = autostart, s.StartMinimized, s.FilesLevel, s.AllowEmail, s.AllowWeb, s.MusicApp, s.HiddenMusic,
                s.UseRelay, s.RelayUrl, s.SaveHistory, s.NotifyOrders, s.ShowNotifications, s.HideApp, s.CheckUpdates, s.AutoUpdate,
                s.AllowApps, s.Estetica, s.UserName, s.VoiceSource, s.GoogleVoice, s.Headphones, s.OnlyWhenCalled, s.MiniWidget, s.MiniOpacity, s.AllowControl, s.Personality,
            },
            voces = LiveLucy.Voices.Select(x => new { id = x.Id, desc = x.Desc }).ToList(),
            claveGoogle = Secrets.Hint(Secrets.Google),
            claveEleven = Secrets.Hint(Secrets.ElevenLabs),
            elevenVoz = s.ElevenVoiceId.Length > 0 ? s.ElevenVoiceName : "",
            vivo = LiveEvent(),
            niveles = FilePermissions.Levels,
            estado = StatusEvent(),
            telefonos = Phones(),
            local = new { evento = "local", activa = false, texto = "Lucy escucha por dentro", detalle = "Prendé «Escuchar siempre» para usarla sin el teléfono.", nivel = "espera" },
            historial = history.Items.Reverse().Take(100).Select(Item).ToList(),
            actualizacion = pendingUpdate is { } u ? new { label = u.Label } : null,
        };
    }

    static string Ago(DateTimeOffset at)
    {
        var s = DateTimeOffset.UtcNow - at;
        return s.TotalSeconds < 60 ? "recién" : s.TotalMinutes < 60 ? $"hace {(int)s.TotalMinutes} min" : at.ToLocalTime().ToString("dd/MM HH:mm");
    }

    List<object> Phones()
    {
        var connected = link.Connected.ToDictionary(c => c.Id);
        return store.Devices.OrderBy(d => d.Name).Select(d =>
        {
            var c = connected.GetValueOrDefault(d.Id);
            var detalle = c != null
                ? (c.ViaRelay ? "Conectado por Internet" : $"Conectado en tu red · {c.Address}") + (c.LatencyMs > 0 ? $" · {c.LatencyMs} ms" : "")
                : $"Desconectado · visto {(d.LastSeen is { } seen ? Ago(seen) : "nunca")}";
            return (object)new { id = d.Id, nombre = d.Name, conectado = c != null, detalle };
        }).ToList();
    }

    void PushPhones() => Push(new { evento = "telefonos", lista = Phones() });

    object StatusEvent()
    {
        var connected = link.Connected;
        var count = store.Devices.Count;
        var first = connected.FirstOrDefault();
        return new
        {
            evento = "estado",
            conectados = connected.Count,
            vinculados = count,
            telefono = first?.Name ?? "",
            via = first == null ? "sin conexión" : first.ViaRelay ? "por Internet" : "Wi-Fi · " + first.Address,
            ping = first?.LatencyMs ?? 0,
            texto = count == 0 ? "Ningún teléfono vinculado" : connected.Count > 0 ? "Conectada con " + string.Join(", ", connected.Select(x => x.ViaRelay ? x.Name + " (por Internet)" : x.Name)) : "Esperando al teléfono…",
            detalle = count == 0
                ? "Tocá «Vincular teléfono» y escaneá el código con Lucy Remota en el teléfono."
                : connected.Count > 0 ? "Decile «Lucy» al teléfono para darle una orden." : "Abrí Lucy Remota en el teléfono (en la misma red Wi-Fi o por Internet).",
            nivel = count == 0 ? "sin" : connected.Count > 0 ? "ok" : "espera",
        };
    }

    void RefreshStatus() { if (!installing) Push(StatusEvent()); }

    // ------------------------------------------------------------------ actualizaciones

    async Task<string> CheckNowAsync()
    {
        var latest = await Updater.LatestAsync();
        if (latest == null) return "No pude buscar actualizaciones. Revisá la conexión a Internet.";
        if (latest.Version <= Updater.CurrentVersion) return $"Está al día (la última es la V{latest.Label}).";
        Offer(latest);
        return $"Hay una versión nueva: V{latest.Label}.";
    }

    async Task CheckUpdatesAsync()
    {
        var release = await Updater.AvailableAsync();
        if (release == null || pendingUpdate?.Version == release.Version) return;
        Offer(release);
        Notify("Lucy Remota", $"Hay una versión nueva (V{release.Label}). Abrí Lucy Remota y tocá «Actualizar».");
    }

    void Offer(Updater.Release release)
    {
        pendingUpdate = release;
        Push(new { evento = "actualizacion", label = release.Label });
    }

    async Task InstallUpdateAsync(Updater.Release release)
    {
        if (installing) return;
        installing = true;
        var shown = -1;
        var progress = new Progress<int>(p => { if (p == shown) return; shown = p; Push(new { evento = "progreso", texto = $"Bajando la actualización… {p} %" }); });
        var error = await Updater.InstallAsync(release, progress);
        installing = false;
        if (error == null) { Salir(); return; }
        RefreshStatus();
        Push(new { evento = "progreso", texto = error });
    }
}
