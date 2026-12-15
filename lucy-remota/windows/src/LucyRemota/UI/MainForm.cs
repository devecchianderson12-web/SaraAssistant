using System.Runtime.InteropServices;
using System.Text.Json;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Link;
using LucyRemota.Core.Security;
using QRCoder;

namespace LucyRemota.UI;

/// <summary>
/// Ventana de Lucy Remota. Con WebView2 (Windows 10/11) es la de Jarvis con los colores de Lucy
/// (visuales/panel.html, ver <see cref="PanelView"/>): pestañas arriba (Inicio, Conexión, Lucy PC,
/// Programas, Historial) y el engranaje de ajustes. Sin WebView2 queda la ventana clásica con barra
/// lateral. Al cerrarla queda en la bandeja; «Salir» la cierra del todo. Se puede ocultar del todo
/// (sin ícono ni barra de tareas): vuelve a verse abriendo el .exe otra vez o con Ctrl+Alt+Shift+L.
/// </summary>
sealed class MainForm : LucyForm, IMessageFilter
{
    readonly PcLink link;
    readonly IPcStore store;
    readonly History history;
    readonly Modules.AppsModule apps;
    readonly LocalLucy local;
    readonly NotifyIcon tray;
    readonly bool startHidden;
    bool exiting;
    bool toldTray;
    PairDialog? pairDialog;
    Updater.Release? pendingUpdate;
    bool installing;
    PanelView? panel;
    bool classicBuilt;
    LiveLucy? live;
    readonly Dictionary<int, TaskCompletionSource<bool>> confirms = new();
    Integracion? integracion;
    int confirmIds;
    long lastLevelPush;

    /// <summary>Las órdenes (para la escucha continua: usa las mismas que manda el teléfono).</summary>
    public CommandRegistry? Registry { get; init; }
    readonly System.Windows.Forms.Timer statusTimer = new() { Interval = 10_000 };

    // Navegación
    readonly List<(NavButton nav, Page page, Action? onShow)> pages = [];
    readonly ContentHost host = new() { Dock = DockStyle.Fill };
    readonly PillButton sideUpdate = new("Actualizar") { Primary = true };
    NavButton? updatesNav;
    Page? current;

    // Inicio
    readonly SphereView sphere = new() { Size = new Size(150, 150), Backdrop = Theme.Card };
    VisualView? visual;
    readonly Label status = Flow.Text("", 17f, style: FontStyle.Bold);
    readonly Label detail = Flow.Text("", 10.5f, Theme.Muted);
    readonly Label lastOrder = Flow.Text("", 10.5f);
    readonly Label lastOrderDetail = Flow.Caption("");

    // Lucy en esta PC (resumen en Inicio y página propia)
    readonly Label localStatus = Flow.Text("", 11.5f, style: FontStyle.Bold);
    readonly Label localDetail = Flow.Caption("");
    readonly PillButton localToggle = new("Activar") { Primary = true };
    readonly Label localStatus2 = Flow.Text("", 14f, style: FontStyle.Bold);
    readonly Label localDetail2 = Flow.Text("", 10.5f, Theme.Muted);
    readonly PillButton localToggle2 = new("Activar") { Primary = true };
    readonly ComboBox micBox = Flow.Combo(280);
    bool micsLoaded;

    // Buscador de programas (Inicio): filtra mientras se escribe, como el de Windows
    readonly TextBox programQuery = Flow.Field(0);
    readonly VBox programResults = new();
    readonly System.Windows.Forms.Timer programTimer = new() { Interval = 120 };
    List<Core.Commands.ProgramHit> programHits = [];

    // Teléfonos e historial (se arman al mostrarse)
    readonly VBox devicesBox = new();
    readonly Card historyCard = new() { Padding = new Padding(8, 6, 8, 6) };
    bool historyDirty = true;

    // Actualizaciones
    readonly Label versionLabel = Flow.Text($"Versión instalada: V{Updater.CurrentName}", 11f, style: FontStyle.Bold);
    readonly Label updateStatus = Flow.Caption("Tocá «Buscar actualizaciones» para ver si hay una versión nueva.");
    readonly PillButton updateNow = new("Actualizar") { Primary = true };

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

    internal static readonly Dictionary<string, (string text, Color color)> StatusText = new()
    {
        [Status.Success] = ("Hecho", Theme.Ok), [Status.Error] = ("Error", Theme.Bad), [Status.Unsupported] = ("No disponible", Theme.Bad),
        [Status.Invalid] = ("Inválida", Theme.Bad), [Status.Expired] = ("Llegó tarde", Theme.Warn), [Status.NeedsConfirmation] = ("Pidió confirmar", Theme.Warn),
        [Status.Unauthorized] = ("No autorizado", Theme.Bad), [Status.Busy] = ("Ocupada", Theme.Warn),
    };

    public MainForm(PcLink link, IPcStore store, History history, Modules.AppsModule apps, LocalLucy local, bool startHidden)
    {
        this.apps = apps;
        this.local = local;
        this.link = link;
        this.store = store;
        this.history = history;
        this.startHidden = startHidden || AppSettings.Current.HideApp;
        Text = $"Lucy Remota · V{Updater.CurrentName}";
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        MinimumSize = new Size(780, 540);
        Size = new Size(1000, 700);
        StartPosition = FormStartPosition.CenterScreen;

        if (PanelView.Available()) StartWeb(); else { BuildClassic(); _ = InstallWebViewAsync(); }
        Application.AddMessageFilter(this);

        // ---- Bandeja
        tray = new NotifyIcon { Icon = Icon, Text = "Lucy Remota", Visible = !AppSettings.Current.HideApp };
        var menu = Menus.Dark();
        menu.Items.Add("Abrir", null, (_, _) => ShowFromTray());
        menu.Items.Add("Vincular teléfono", null, (_, _) => { ShowFromTray(); OpenPairing(); });
        menu.Items.Add("Ajustes", null, (_, _) => { ShowFromTray(); if (panel != null) panel.Push(new { evento = "ajustes" }); else ShowPage(5); });
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Lucy en esta PC: abrir", null, async (_, _) => { if (local.IsRunning) local.Show(); else await local.StartAsync(showWindow: true); });
        menu.Items.Add("Lucy en esta PC: hablar", null, (_, _) => local.Talk());
        menu.Items.Add("Ver registro", null, (_, _) => Modules.M.ShellOpen(Paths.File("registro.txt")));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Salir", null, (_, _) => ExitApp());
        tray.ContextMenuStrip = menu;
        tray.DoubleClick += (_, _) => ShowFromTray();

        link.ConnectionsChanged += () => Ui(() => { RefreshStatus(); PushPhones(); if (On(1)) RefreshDevices(); });
        link.DevicesChanged += () => Ui(() => { RefreshStatus(); PushPhones(); if (On(1)) RefreshDevices(); });
        link.Paired += d => Ui(() =>
        {
            pairDialog?.Close();
            panel?.Push(new { evento = "vinculado", nombre = d.Name });
            sphere.Pulse();
            Notify("Lucy Remota", $"Vinculada con {d.Name}.");
            RefreshStatus();
        });
        // Avisos del teléfono («Te llama Mamá»): pasan por el mismo interruptor estricto.
        Modules.PcNotices.Shown += (title, text) => Ui(() => Notify(title, text, 6000));
        history.Added += r => Ui(() =>
        {
            visual?.Order(r.Intent, r.Status == Status.Success);
            panel?.Push(new { evento = "orden", orden = Item(r) });
            historyDirty = true;
            RefreshStatus();
            if (On(2)) RefreshHistory();
            if (AppSettings.Current.NotifyOrders)
                Notify($"Lucy Remota · {Friendly.GetValueOrDefault(r.Intent, r.Intent)}", r.Message, 2500, r.Status == Status.Success ? ToolTipIcon.Info : ToolTipIcon.Warning);
        });
        local.Changed += () => Ui(() => { RefreshLocal(); if (local.Current == LocalLucy.State.Running && On(3)) _ = LoadMicrophonesAsync(); });
        RefreshStatus();
        RefreshLocal();
        statusTimer.Tick += (_, _) => RefreshStatus();
        statusTimer.Start();

        // Versiones nuevas: al rato de abrir y después cada media hora (si está activado).
        var updates = new System.Windows.Forms.Timer { Interval = 15_000 };
        updates.Tick += async (_, _) =>
        {
            updates.Interval = (int)TimeSpan.FromMinutes(30).TotalMilliseconds;
            if (AppSettings.Current.CheckUpdates) await local.UpdateIfNeededAsync();
            if (AppSettings.Current.CheckUpdates) await CheckUpdatesAsync();
        };
        updates.Start();
        // Recién actualizada sola: un aviso (si las notificaciones están prendidas).
        // Escucha continua (como Jarvis): se arma cuando ya están las órdenes.
        var liveStart = new System.Windows.Forms.Timer { Interval = 1200 };
        liveStart.Tick += (_, _) => { liveStart.Stop(); SetupLive(); };
        liveStart.Start();
        var announce = new System.Windows.Forms.Timer { Interval = 3000 };
        announce.Tick += (_, _) => { announce.Stop(); AnnounceUpdate(); };
        announce.Start();
    }

    // ------------------------------------------------------------------ Escucha continua

    void SetupLive()
    {
        if (Registry == null || live != null || IsDisposed) return;
        live = new LiveLucy(Registry);
        live.StateChanged += st => Ui(() => { panel?.Push(new { evento = "voz", estado = st }); PushLive(); });
        live.Line += (who, text) => Ui(() => panel?.Push(new { evento = "linea", quien = who, texto = text }));
        live.Latency += sec => Ui(() => panel?.Push(new { evento = "latencia", s = sec }));
        live.Level += v =>
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref lastLevelPush) < 50) return;
            Interlocked.Exchange(ref lastLevelPush, now);
            Ui(() => panel?.Push(new { evento = "nivel", v }));
        };
        live.AwakeChanged += _ => Ui(() => { PushLive(); UpdateMini(); });
        // Globito flotante: cuando la ventana está minimizada o en la bandeja, Lucy sigue a la vista.
        mini = new MiniLucy();
        mini.OpenRequested += ShowFromTray;
        live.StateChanged += _ => Ui(UpdateMini);
        live.Line += (who, text) => Ui(() => mini?.SetLine(who, text));
        live.Level += v => mini?.SetLevel(v);
        Resize += (_, _) => UpdateMini();
        VisibleChanged += (_, _) => UpdateMini();
        Activated += (_, _) => UpdateMini();
        Deactivate += (_, _) => UpdateMini();
        AppSettings.Changed += () => Ui(UpdateMini);
        live.ReminderFired += r => Ui(() =>
        {
            panel?.Push(new { evento = "linea", quien = "sistema", texto = "⏰ " + r.Text });
            mini?.SetLine("sistema", "⏰ " + r.Text);
            try { tray.ShowBalloonTip(10_000, "Recordatorio de Lucy", r.Text, ToolTipIcon.Info); } catch (Exception) { }
        });
        live.Confirm = AskAsync;
        // Integración completa: cuando Lucy abre algo que le pediste, se corre para que lo uses.
        live.Tool += (intent, ok) => { if (ok && OpensSomething(intent)) Ui(() => integracion?.StepAside()); };
        if (AppSettings.Current.LocalMode && Secrets.Get(Secrets.Google).Length > 0)
        {
            // La Lucy de antes también escucha «Lucy»: con las dos prendidas respondería dos veces.
            if (AppSettings.Current.LocalLucy) Change(x => x.LocalLucy = false);
            _ = local.ShutdownOldAsync();
            live.Start();
        }
        PushLive();
    }

    MiniLucy? mini;

    // ------------------------------------------------------------------ Integración completa

    static readonly HashSet<string> Openers =
    [
        "OPEN_APPLICATION", "FOCUS_APPLICATION", "OPEN_FILE", "OPEN_WEBSITE", "WEB_SEARCH", "OPEN_SYSTEM_PAGE",
        "DRAFT_EMAIL", "WRITE_WORD_DOCUMENT", "RESTORE_WINDOWS",
    ];

    static bool OpensSomething(string intent) =>
        Openers.Contains(intent) || intent == "MEDIA_PLAY" && !AppSettings.Current.HiddenMusic;

    /// <summary>
    /// Lucy ocupa toda la pantalla (como un juego) y sólo se sale con Ctrl+Alt+Supr. Prende la escucha
    /// (es una compañera por voz): sin la clave de Google no se puede.
    /// </summary>
    async Task EnterIntegrationAsync()
    {
        if (panel == null) throw new UserError("La integración completa necesita la ventana nueva de Lucy (WebView2).");
        if (Secrets.Get(Secrets.Google).Length == 0) throw new UserError("Primero pegá tu clave de Google en el engranaje › Clave de Google: en integración completa le hablás a Lucy por voz.");
        if (!AppSettings.Current.LocalMode)
        {
            Change(x => x.LocalMode = true);
            SetupLive();
            if (AppSettings.Current.LocalLucy) Change(x => x.LocalLucy = false);
            await local.ShutdownOldAsync();
            live?.Start();
            PushLive();
        }
        if (integracion == null)
        {
            integracion = new Integracion(this);
            integracion.Changed += (on, why) =>
            {
                panel?.Push(new { evento = "integracion", activa = on });
                if (!on && why.Length > 0) panel?.Push(new { evento = "aviso", texto = "Salí de la integración completa: " + why + "." });
                UpdateMini();
            };
        }
        ShowFromTray();
        panel.Push(new { evento = "pestana", id = "inicio" });
        integracion.Enter();
    }

    void UpdateMini()
    {
        if (mini == null || mini.IsDisposed || live == null) return;
        var st = live.State;
        var text = st switch
        {
            "listening" => live.InConversation ? "Te escucho…" : "Decile «Lucy»",
            "thinking" => "Pensando…", "speaking" => "Hablando…",
            _ => AppSettings.Current.LocalMode ? "Conectando…" : "Apagada",
        };
        mini.SetState(st, text);
        mini.Opacity = Math.Clamp(AppSettings.Current.MiniOpacity, 30, 100) / 100.0;
        // Aparece cuando Lucy te responde o espera tu respuesta (así sabés que te escucha). Se va
        // cuando la charla se cierra sola, o enseguida si te despediste («nada Lucy, gracias»).
        var talking = st is "thinking" or "speaking";
        if (talking) miniUntil = DateTime.Now.AddSeconds(live.Dismissed ? 0.5 : 4);
        else if (live.Dismissed && miniUntil > DateTime.Now.AddSeconds(0.5)) miniUntil = DateTime.Now.AddSeconds(0.5);
        var allowed = AppSettings.Current.MiniWidget && AppSettings.Current.LocalMode && live.Running
            && (WindowState == FormWindowState.Minimized || !Visible || ActiveForm != this);
        var show = allowed && (talking || live.InConversation || DateTime.Now < miniUntil);
        if (show && !mini.Visible) mini.Show();
        else if (!show && mini.Visible) mini.Hide();
        if (show && !talking)
        {
            miniHide ??= new System.Windows.Forms.Timer { Interval = 500 };
            miniHide.Tick -= MiniTick; miniHide.Tick += MiniTick;
            miniHide.Start();
        }
        else miniHide?.Stop();
    }

    DateTime miniUntil;
    System.Windows.Forms.Timer? miniHide;
    void MiniTick(object? sender, EventArgs e)
    {
        // Revisa seguido: la charla se cierra sola a los 30 s sin que le hables.
        UpdateMini();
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

    void PushLive() => panel?.Push(LiveEvent());

    async Task RestartLiveAsync()
    {
        if (live == null || !AppSettings.Current.LocalMode) return;
        await live.StopAsync();
        live.Start();
        PushLive();
    }

    /// <summary>Una pregunta con clic (apagar, papelera…) que pidió la escucha continua.</summary>
    Task<bool> AskAsync(string question)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Ui(() =>
        {
            ShowFromTray();
            integracion?.ComeBack();
            if (panel is { IsReady: true })
            {
                var id = ++confirmIds;
                confirms[id] = tcs;
                panel.Push(new { evento = "confirmar", id, texto = question });
            }
            else tcs.TrySetResult(MessageBox.Show(this, question, "Lucy", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes);
        });
        // Sin respuesta en 60 s: no se hace.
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

    // ------------------------------------------------------------------ Ventana de Jarvis (WebView2)

    /// <summary>Falta WebView2 (algunos Windows 10): lo instala solo y cambia a la ventana nueva sin reiniciar.</summary>
    async Task InstallWebViewAsync()
    {
        Log.Write("WebView2 no está instalado: lo instalo (gratis, de Microsoft) para la ventana nueva de Lucy");
        Ui(() => Notify("Lucy Remota", "Estoy instalando el motor de la ventana nueva de Lucy (WebView2, de Microsoft). Tarda un minuto.", 5000));
        bool ok;
        try { ok = await PanelView.InstallAsync(); }
        catch (Exception e) { Log.Write("WebView2: no pude instalarlo: " + e.Message); ok = false; }
        Log.Write("WebView2: " + (ok ? "instalado" : "sigue sin estar"));
        Ui(() =>
        {
            if (!ok)
            {
                Notify("Lucy Remota", "No pude instalar WebView2 solo. Bajalo gratis de Microsoft (WebView2 Runtime) y abrí Lucy de nuevo.", 8000, ToolTipIcon.Warning);
                return;
            }
            if (panel != null || IsDisposed) return;
            SuspendLayout();
            Controls.Clear();
            classicBuilt = false;
            ResumeLayout();
            StartWeb();
            RefreshStatus();
            RefreshLocal();
        });
    }

    bool On(int page) => pages.Count > page && current == pages[page].page;

    void StartWeb()
    {
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1366, 768);
        Size = new Size(Math.Min(1320, area.Width - 40), Math.Min(820, area.Height - 40));
        MinimumSize = new Size(960, 600);
        BackColor = Color.FromArgb(7, 4, 14);
        panel = new PanelView(HandleAsync);
        Controls.Add(panel);
        statusTimer.Interval = 3000; // la latencia del teléfono se dibuja en vivo
        panel.Failed += () => Ui(() =>
        {
            if (panel == null) return;
            Controls.Remove(panel);
            panel.Dispose();
            panel = null;
            statusTimer.Interval = 10_000;
            BuildClassic();
            RefreshStatus();
            RefreshLocal();
        });
        if (AppSettings.Current.IntegrationAtStartup)
            panel.Ready += () => Ui(() => _ = EnterIntegrationAsync().ContinueWith(t => Log.Write("Integración completa al iniciar: " + t.Exception?.InnerException?.Message), TaskContinuationOptions.OnlyOnFaulted));
        _ = panel.StartAsync(AppSettings.Current.Visual);
    }

    static string Str(JsonElement a, string key) => a.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    static readonly Dictionary<string, Action<AppSettings, bool>> Switches = new()
    {
        ["StartMinimized"] = (s, v) => s.StartMinimized = v, ["AllowEmail"] = (s, v) => s.AllowEmail = v, ["AllowWeb"] = (s, v) => s.AllowWeb = v,
        ["HiddenMusic"] = (s, v) => s.HiddenMusic = v, ["UseRelay"] = (s, v) => s.UseRelay = v, ["SaveHistory"] = (s, v) => s.SaveHistory = v,
        ["NotifyOrders"] = (s, v) => s.NotifyOrders = v, ["ShowNotifications"] = (s, v) => s.ShowNotifications = v,
        ["MiniWidget"] = (s, v) => s.MiniWidget = v, ["AllowControl"] = (s, v) => s.AllowControl = v, ["CheckUpdates"] = (s, v) => s.CheckUpdates = v, ["AutoUpdate"] = (s, v) => s.AutoUpdate = v, ["AllowApps"] = (s, v) => s.AllowApps = v,
        ["IntegrationAtStartup"] = (s, v) => s.IntegrationAtStartup = v,
    };

    /// <summary>Lo que pide la página (botones, interruptores, buscador…).</summary>
    async Task<object?> HandleAsync(string cmd, JsonElement a)
    {
        switch (cmd)
        {
            case "inicio": return Snapshot();
            case "visual":
                var id = new string(Str(a, "id").Where(char.IsLetterOrDigit).ToArray());
                if (id.Length > 0) Change(x => x.Visual = id);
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
            case "local":
                switch (Str(a, "accion"))
                {
                    case "alternar": await ToggleLocalAsync(); break;
                    case "abrir": if (local.IsRunning) local.Show(); else await local.StartAsync(showWindow: true); break;
                    case "ajustes": if (!local.IsRunning) await local.StartAsync(); local.OpenSettings(); break;
                    case "hablar": local.Talk(); break;
                }
                return null;
            case "microfonos":
            {
                var list = new List<string> { DefaultMic };
                if (LocalLucy.Installed() != null) list.AddRange(await local.MicrophonesAsync());
                var mic = LocalLucy.Installed() != null ? LocalLucy.CurrentMicrophone() : "";
                return new { lista = list, actual = mic.Length > 0 && list.Contains(mic) ? mic : DefaultMic };
            }
            case "microfono":
            {
                var name = Str(a, "nombre");
                if (LocalLucy.Installed() == null) throw new UserError("Primero activá Lucy en esta PC.");
                await local.SetMicrophoneAsync(name == DefaultMic ? "" : name);
                RefreshLocal();
                return null;
            }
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
            case "borrar-historial": history.Clear(); historyDirty = true; return null;
            case "apps-musica": return (await apps.MusicAppsAsync()).Select(x => x.Name).ToList();
            case "buscar-actualizacion": return await CheckNowAsync();
            case "instalar-actualizacion":
                if (pendingUpdate == null) throw new UserError("No hay una versión nueva.");
                _ = InstallUpdateAsync(pendingUpdate);
                return null;
            case "permisos-usb":
                try { return await Task.Run(() => PhoneSetup.GrantAllAsync(m => Log.Write("Permisos: " + m))); }
                catch (Exception e) { Log.Write("Permisos: " + e); throw new UserError("No pude terminar: " + e.Message); }
            case "abrir-registro": Modules.M.ShellOpen(Paths.File("registro.txt")); return null;
            case "abrir-carpeta": Modules.M.ShellOpen(Paths.Data); return null;
            case "salir": BeginInvoke(new Action(ExitApp)); return null;
            case "integracion":
            {
                var on = !a.TryGetProperty("on", out var io) || io.ValueKind != JsonValueKind.False;
                if (on) await EnterIntegrationAsync(); else integracion?.Exit("lo apagaste");
                return null;
            }
            case "confirmacion":
            {
                var cid = a.TryGetProperty("id", out var ce) && ce.TryGetInt32(out var n) ? n : 0;
                if (confirms.Remove(cid, out var tcs)) tcs.TrySetResult(a.TryGetProperty("si", out var si) && si.ValueKind == JsonValueKind.True);
                return null;
            }
            case "escucha":
            {
                var on = a.TryGetProperty("on", out var o) && o.ValueKind == JsonValueKind.True;
                if (on && Secrets.Get(Secrets.Google).Length == 0) throw new UserError("Primero pegá tu clave de Google en el engranaje › Clave de Google (es gratis).");
                Change(x => x.LocalMode = on);
                SetupLive();
                if (on)
                {
                    // La Lucy de antes (palabra «Lucy») usaría el mismo micrófono: se apaga.
                    if (AppSettings.Current.LocalLucy) Change(x => x.LocalLucy = false);
                    await local.ShutdownOldAsync();
                    live?.Start();
                }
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
                if (Links.TryGetValue(Str(a, "que"), out var link0)) Modules.M.ShellOpen(link0);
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
                return voices.Select(v => new { id = v.Id, nombre = v.Name }).ToList();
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
        switch (key)
        {
            case "PcName":
                var name = (value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "").Trim();
                if (name.Length > 40 || name.Any(char.IsControl)) throw new UserError("Ese nombre no sirve (máximo 40 letras).");
                Change(x => x.PcName = name);
                break;
            case "Autostart":
                try { if (Autostart.Enabled != B()) Autostart.Enabled = B(); }
                catch (Exception e) { Log.Write("Inicio automático: " + e.Message); throw new UserError("No pude cambiar el inicio con Windows."); }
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
                Ui(UpdateMini);
                break;
            case "MusicApp":
                var app = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                Change(x => x.MusicApp = app);
                break;
            case "Personality":
                var per = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                if (per is not ("formal" or "formal-senora" or "informal")) throw new UserError("Personalidad desconocida.");
                Change(x => x.Personality = per);
                _ = RestartLiveAsync();
                break;
            case "Estetica":
                var est = value.ValueKind == JsonValueKind.String && value.GetString() == "jarvis" ? "jarvis" : "lucy";
                Change(x => { x.Estetica = est; x.EsteticaV = 1; });
                break;
            case "UserName":
                var user = (value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "").Trim();
                if (user.Length > 40 || user.Any(char.IsControl)) throw new UserError("Ese nombre no sirve (máximo 40 letras).");
                Change(x => x.UserName = user);
                _ = RestartLiveAsync();
                break;
            case "GoogleVoice":
                var voice = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                if (!LiveLucy.Voices.Any(v => v.Id == voice)) throw new UserError("Esa voz no existe.");
                Change(x => x.GoogleVoice = voice);
                _ = RestartLiveAsync();
                break;
            case "VoiceSource":
                var src = value.ValueKind == JsonValueKind.String && value.GetString() == "elevenlabs" && AppSettings.Current.ElevenVoiceId.Length > 0 ? "elevenlabs" : "google";
                Change(x => x.VoiceSource = src);
                _ = RestartLiveAsync();
                break;
            case "OnlyWhenCalled":
                Change(x => x.OnlyWhenCalled = B());
                _ = RestartLiveAsync();
                break;
            case "Headphones":
                Change(x => x.Headphones = B());
                _ = RestartLiveAsync();
                break;
            case "LiveMicrophone":
                var micName = value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
                if (micName.Length > 0 && !LiveLucy.Microphones().Contains(micName)) throw new UserError("Ese micrófono no está.");
                Change(x => x.LiveMicrophone = micName);
                _ = RestartLiveAsync();
                break;
            case "HideApp":
                Change(x => x.HideApp = B());
                tray.Visible = !B();
                if (B()) BeginInvoke(new Action(Hide));
                break;
            default:
                if (!Switches.TryGetValue(key, out var set)) throw new UserError("Ajuste desconocido.");
                Change(x => set(x, B()));
                break;
        }
    }

    /// <summary>PCM 16 bits mono → WAV.</summary>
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

    static string Where(ProgramHit h) => h.Kind switch { "portable" => "Portable · " + h.Id, "registro" or "instalado" => "Instalado · " + h.Id, _ => "Menú Inicio" };

    static object Item(CommandRecord r)
    {
        var (text, color) = StatusText.GetValueOrDefault(r.Status, (text: r.Status, color: Theme.Muted));
        return new { hora = r.At.ToString("o"), orden = Friendly.GetValueOrDefault(r.Intent, r.Intent), intent = r.Intent, mensaje = r.Message, estado = text, ok = r.Status == Status.Success, espera = color == Theme.Warn, voz = r.Device == "Lucy PC (voz)" };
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
                s.AllowApps, s.Estetica, s.UserName, s.VoiceSource, s.GoogleVoice, s.Headphones, s.OnlyWhenCalled, s.MiniWidget, s.MiniOpacity, s.AllowControl, s.Personality, s.IntegrationAtStartup,
            },
            integrada = integracion?.Active ?? false,
            voces = LiveLucy.Voices.Select(v => new { id = v.Id, desc = v.Desc }).ToList(),
            claveGoogle = Secrets.Hint(Secrets.Google),
            claveEleven = Secrets.Hint(Secrets.ElevenLabs),
            elevenVoz = s.ElevenVoiceId.Length > 0 ? s.ElevenVoiceName : "",
            vivo = LiveEvent(),
            niveles = Modules.FilePermissions.Levels,
            estado = StatusEvent(),
            telefonos = Phones(),
            local = LocalEvent(),
            historial = history.Items.Reverse().Take(100).Select(Item).ToList(),
            actualizacion = pendingUpdate is { } u ? new { label = u.Label } : null,
        };
    }

    string DeviceCaption(PairedDevice d, ConnectedPhone? c) => c != null
        ? (c.ViaRelay ? "Conectado por Internet" : $"Conectado en tu red · {c.Address}") + (c.LatencyMs > 0 ? $" · {c.LatencyMs} ms" : "")
        : $"Desconectado · visto {(d.LastSeen is { } s ? Ago(s) : "nunca")}";

    List<object> Phones()
    {
        var connected = link.Connected.ToDictionary(c => c.Id);
        return store.Devices.OrderBy(d => d.Name).Select(d =>
        {
            var c = connected.GetValueOrDefault(d.Id);
            return (object)new { id = d.Id, nombre = d.Name, conectado = c != null, detalle = DeviceCaption(d, c) };
        }).ToList();
    }

    void PushPhones() => panel?.Push(new { evento = "telefonos", lista = Phones() });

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

    object LocalEvent()
    {
        var (text, _, more) = LocalTexts();
        var on = AppSettings.Current.LocalLucy;
        var level = local.Current switch { LocalLucy.State.Running => "ok", LocalLucy.State.Failed => "mal", _ => "espera" };
        return new { evento = "local", activa = on, texto = text, detalle = more, nivel = level };
    }

    /// <summary>Para la autoprueba: ¿se ve la ventana de Jarvis? Espera a que cargue.</summary>
    internal async Task<bool> WaitWebAsync(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (panel != null && !panel.IsReady && Environment.TickCount64 < until) await Task.Delay(100);
        return panel is { IsReady: true };
    }

    /// <summary>Para la autoprueba: corre algo en la página.</summary>
    internal Task<string> WebAsync(string js) => panel?.RunAsync(js) ?? Task.FromResult("null");

    /// <summary>Para la autoprueba: cierra la ventana sin cerrar el programa.</summary>
    internal void DisposeForTest()
    {
        tray.Visible = false;
        statusTimer.Stop();
        Application.RemoveMessageFilter(this);
        Dispose();
    }

    // ------------------------------------------------------------------ Páginas

    /// <summary>La ventana clásica (barra lateral y páginas): sólo si no hay WebView2.</summary>
    void BuildClassic()
    {
        if (classicBuilt) return;
        classicBuilt = true;
        SuspendLayout();
        // ---- Barra lateral
        var side = new Panel { Dock = DockStyle.Left, Width = 236, BackColor = Color.Transparent, Padding = new Padding(10, 6, 10, 12) };
        var nav = new VBox { Dock = DockStyle.Fill };
        var logo = new PictureBox { Size = new Size(30, 30), SizeMode = PictureBoxSizeMode.Zoom, BackColor = Color.Transparent };
        try { logo.Image = new Icon(Icon, 32, 32).ToBitmap(); } catch (Exception) { }
        var brandText = new VBox();
        brandText.Add(Flow.Text("Lucy Remota", 12f, style: FontStyle.Bold), Flow.Caption($"Receptor · V{Updater.CurrentName}"));
        nav.Add(new Columns(logo, brandText, null) { Padding = new Padding(6, 8, 6, 16) });
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 50, BackColor = Color.Transparent };
        sideUpdate.Visible = false;
        sideUpdate.Click += async (_, _) => { if (pendingUpdate != null) await InstallUpdateAsync(pendingUpdate); };
        bottom.Controls.Add(sideUpdate);
        bottom.Resize += (_, _) => sideUpdate.SetBounds(4, 6, bottom.Width - 8, 38);
        side.Controls.Add(nav);
        side.Controls.Add(bottom);

        Controls.Add(host);
        Controls.Add(side);

        void AddPage(string glyph, string name, Page page, Action? onShow = null)
        {
            var b = new NavButton(glyph, name);
            var index = pages.Count;
            b.Click += (_, _) => ShowPage(index);
            nav.Add(b);
            page.Visible = false;
            host.Controls.Add(page);
            pages.Add((b, page, onShow));
            if (name == "Actualizaciones") updatesNav = b;
        }
        AddPage(Glyphs.Home, "Inicio", BuildHome());
        AddPage(Glyphs.Phone, "Teléfonos", BuildPhones(), RefreshDevices);
        AddPage(Glyphs.History, "Historial", BuildHistory(), RefreshHistory);
        AddPage(Glyphs.Mic, "Lucy en esta PC", BuildLocal(), () => { RefreshLocal(); _ = LoadMicrophonesAsync(); });
        AddPage(Glyphs.Update, "Actualizaciones", BuildUpdates());
        AddPage(Glyphs.Settings, "Configuración", BuildSettings());
        ShowPage(0);
        ResumeLayout();
    }


    Page BuildHome()
    {
        var page = new Page("Inicio");
        var pair = new PillButton("Vincular teléfono") { Primary = true };
        pair.Click += (_, _) => OpenPairing();
        var phone = new Section(Glyphs.Phone, "Tu teléfono", "El teléfono manda, esta computadora hace");
        var text = new VBox();
        detail.Margin = new Padding(0, 6, 0, 0);
        text.Add(status, detail);
        phone.Body.Add(new Columns(null, text, pair) { Padding = new Padding(44, 4, 0, 6) });
        // Lucy a la vista: el visual elegido (por defecto el mapa mental, como en Jarvis).
        visual = new VisualView(sphere, AppSettings.Current.Visual);
        visual.VisualChosen += id => Change(x => x.Visual = id);
        visual.Data(Environment.MachineName);
        var look = new Card();
        var choose = new PillButton("Cambiar visual");
        choose.Click += (_, _) => visual.Choose();
        look.Add(visual, new Columns(null, Flow.Caption("Las ramas del mapa se encienden con lo que Lucy está haciendo."), choose) { Padding = new Padding(0, 6, 0, 0) });
        page.Add(look);
        page.Add(phone);

        var lucy = new Section(Glyphs.Mic, "Lucy en esta PC", "Lucy completa en esta computadora, sin teléfono");
        var talk = new PillButton("Hablar");
        talk.Click += (_, _) => local.Talk();
        localToggle.Click += async (_, _) => await ToggleLocalAsync();
        var localText = new VBox();
        localText.Add(localStatus, localDetail);
        lucy.Body.Add(new Columns(null, localText, new HBox(localToggle, talk)) { Padding = new Padding(44, 0, 0, 4) });
        page.Add(lucy);

        page.Add(Flow.Subtitle("Buscar y abrir programas"));
        var finder = new Card();
        programQuery.PlaceholderText = "Escribí el nombre de un programa (instalado, de la tienda o portable)…";
        programQuery.Font = Flow.Font(12f);
        programQuery.Height = 30;
        programQuery.Margin = new Padding(0, 0, 0, 8);
        programQuery.TextChanged += (_, _) => { programTimer.Stop(); programTimer.Start(); };
        programQuery.KeyDown += async (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            e.SuppressKeyPress = true;
            programTimer.Stop();
            await RefreshProgramsAsync();
            if (programHits.Count > 0) await OpenProgramAsync(programHits[0]);
        };
        programTimer.Tick += async (_, _) => { programTimer.Stop(); await RefreshProgramsAsync(); };
        finder.Add(programQuery, programResults);
        page.Add(finder);

        page.Add(Flow.Subtitle("Actividad"));
        var seeHistory = new PillButton("Ver historial");
        seeHistory.Click += (_, _) => ShowPage(2);
        var lastText = new VBox();
        lastText.Add(lastOrder, lastOrderDetail);
        page.Add(new Columns(Flow.Glyph(Glyphs.History), lastText, seeHistory) { Boxed = true, Margin = new Padding(0, 0, 0, 6) });
        var hidden = new ToggleSwitch { Checked = AppSettings.Current.HiddenMusic };
        hidden.CheckedChanged += (_, _) => Change(s => s.HiddenMusic = hidden.Checked);
        page.Add(Flow.Setting(Glyphs.Music, "Música a escondidas", "Cambia la canción de tu YouTube Music sin mostrar nada", hidden));
        return page;
    }

    async Task RefreshProgramsAsync()
    {
        var q = programQuery.Text.Trim();
        var hits = q.Length == 0 ? new List<Core.Commands.ProgramHit>() : await apps.SearchAsync(q, 6);
        if (programQuery.Text.Trim() != q) return; // ya escribió otra cosa
        programHits = hits;
        programResults.SuspendLayout();
        foreach (Control c in programResults.Controls.Cast<Control>().ToList()) c.Dispose();
        programResults.Controls.Clear();
        foreach (var h in hits)
        {
            var open = new PillButton("Abrir") { Primary = h == hits[0] };
            var hit = h;
            open.Click += async (_, _) => await OpenProgramAsync(hit);
            var where = h.Kind switch { "portable" => "Portable · " + h.Id, "registro" or "instalado" => "Instalado · " + h.Id, _ => "Menú Inicio" };
            programResults.Controls.Add(Flow.Setting(Glyphs.Pc, h.Name, where, open, boxed: false));
        }
        if (q.Length > 0 && hits.Count == 0) programResults.Controls.Add(Flow.Caption($"No encontré nada con «{q}»."));
        programResults.ResumeLayout();
        Flow.Relayout(programResults);
    }

    /// <summary>Para la autoprueba: escribe en el buscador y espera los resultados.</summary>
    internal async Task SearchProgramsForTestAsync(string text)
    {
        if (panel != null) { await WebAsync($"lucy.buscar({JsonSerializer.Serialize(text)})"); await Task.Delay(1500); return; }
        programQuery.Text = text;
        programTimer.Stop();
        await RefreshProgramsAsync();
    }

    async Task OpenProgramAsync(Core.Commands.ProgramHit hit)
    {
        try { if (await apps.OpenAsync(hit.Id)) { programQuery.Clear(); Log.Write($"Programas: abrí «{hit.Name}» desde el buscador"); } }
        catch (Exception e) { MessageBox.Show(this, $"No pude abrir {hit.Name}: {e.Message}", "Lucy Remota"); }
    }

    Page BuildPhones()
    {
        var page = new Page("Teléfonos");
        var pair = new PillButton("Vincular") { Primary = true };
        pair.Click += (_, _) => OpenPairing();
        page.Add(Flow.Setting(Glyphs.Link, "Vincular un teléfono", "En el teléfono abrí Lucy Remota, tocá «Escanear QR» y apuntá al código", pair));
        page.Add(Flow.Subtitle("Teléfonos vinculados"));
        page.Add(devicesBox);
        return page;
    }

    void RefreshDevices()
    {
        devicesBox.SuspendLayout();
        foreach (Control c in devicesBox.Controls.Cast<Control>().ToList()) c.Dispose();
        devicesBox.Controls.Clear();
        var connected = link.Connected.ToDictionary(c => c.Id);
        foreach (var d in store.Devices.OrderBy(d => d.Name))
        {
            var caption = DeviceCaption(d, connected.GetValueOrDefault(d.Id));
            var unpair = new PillButton("Desvincular");
            var device = d;
            unpair.Click += async (_, _) =>
            {
                if (MessageBox.Show(this, $"¿Desvinculo {device.Name}? Para volver a usarlo vas a tener que vincularlo de nuevo.", "Lucy Remota", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                await link.UnpairAsync(device.Id);
                RefreshDevices();
            };
            var row = Flow.Setting(Glyphs.Phone, d.Name, caption, unpair);
            devicesBox.Controls.Add(row);
        }
        if (devicesBox.Controls.Count == 0) devicesBox.Controls.Add(Flow.Caption("Todavía no hay teléfonos vinculados."));
        devicesBox.ResumeLayout();
        Flow.Relayout(devicesBox);
    }

    Page BuildHistory()
    {
        var page = new Page("Historial");
        var clear = new PillButton("Borrar historial");
        clear.Click += (_, _) => { history.Clear(); historyDirty = true; RefreshHistory(); };
        var top = new HBox(clear) { Margin = new Padding(0, 0, 0, 10) };
        page.Add(Flow.Caption("Las últimas órdenes que llegaron del teléfono, de la más nueva a la más vieja."), top, historyCard);
        page.Controls[1].Margin = new Padding(2, 0, 0, 10);
        return page;
    }

    void RefreshHistory()
    {
        if (!historyDirty) return;
        historyDirty = false;
        historyCard.SuspendLayout();
        foreach (Control c in historyCard.Controls.Cast<Control>().ToList()) c.Dispose();
        historyCard.Controls.Clear();
        foreach (var r in history.Items.Reverse().Take(100))
        {
            var (text, color) = StatusText.GetValueOrDefault(r.Status, (text: r.Status, color: Theme.Muted));
            var tag = Flow.Text(text, 9.5f, color, FontStyle.Bold);
            tag.Width = TextRenderer.MeasureText(text, tag.Font).Width + 8;
            tag.Height = 20;
            tag.TextAlign = ContentAlignment.MiddleRight;
            var body = new VBox();
            body.Add(Flow.Text($"{Friendly.GetValueOrDefault(r.Intent, r.Intent)} · {r.At.ToLocalTime():dd/MM HH:mm:ss}", 10.5f), Flow.Caption(r.Message));
            historyCard.Controls.Add(new Columns(null, body, tag) { Padding = new Padding(8, 8, 8, 8), MinHeight = 20 });
        }
        if (historyCard.Controls.Count == 0) historyCard.Controls.Add(Flow.Caption("Todavía no llegó ninguna orden."));
        historyCard.ResumeLayout();
        Flow.Relayout(historyCard);
    }

    Page BuildLocal()
    {
        var page = new Page("Lucy en esta PC");
        page.Add(Flow.Caption("La Lucy de Windows completa, sin teléfono: escucha «Lucy», habla, responde y hace todo lo de siempre en esta PC."));
        page.Controls[1].Margin = new Padding(2, 0, 0, 12);
        var card = new Card();
        localDetail2.Margin = new Padding(0, 4, 0, 12);
        var open = new PillButton("Abrir Lucy");
        open.Click += async (_, _) => { if (local.IsRunning) local.Show(); else await local.StartAsync(showWindow: true); };
        var settings = new PillButton("Ajustes de Lucy");
        settings.Click += async (_, _) => { if (!local.IsRunning) await local.StartAsync(); local.OpenSettings(); };
        var talk = new PillButton("Hablar");
        talk.Click += (_, _) => local.Talk();
        localToggle2.Click += async (_, _) => await ToggleLocalAsync();
        card.Add(localStatus2, localDetail2, new HBox(localToggle2, open, settings, talk));
        page.Add(card);
        var use = new PillButton("Usar");
        use.Click += async (_, _) =>
        {
            if (micBox.SelectedItem is not string choice) return;
            await local.SetMicrophoneAsync(choice == DefaultMic ? "" : choice);
            RefreshLocal();
        };
        page.Add(Flow.Setting(Glyphs.Mic, "Micrófono", "El que usa Lucy para escucharte", new HBox(micBox, use)));
        return page;
    }

    Page BuildUpdates()
    {
        var page = new Page("Actualizaciones");
        var check = new PillButton("Buscar actualizaciones");
        check.Click += async (_, _) => await CheckNowAsync();
        updateNow.Click += async (_, _) => { if (pendingUpdate != null) await InstallUpdateAsync(pendingUpdate); };
        Flow.SetShown(updateNow, false);
        var text = new VBox();
        updateStatus.Margin = new Padding(0, 4, 0, 0);
        text.Add(versionLabel, updateStatus);
        page.Add(new Columns(Flow.Glyph(Glyphs.Update), text, new HBox(check, updateNow)) { Boxed = true, Margin = new Padding(0, 0, 0, 6), Padding = new Padding(16, 16, 18, 16) });
        var auto = new ToggleSwitch { Checked = AppSettings.Current.CheckUpdates };
        auto.CheckedChanged += (_, _) => Change(s => s.CheckUpdates = auto.Checked);
        page.Add(Flow.Setting(Glyphs.Bell, "Buscar versiones nuevas sola", "Cada media hora, mientras Lucy Remota esté abierta (aunque sea en segundo plano)", auto));
        var install = new ToggleSwitch { Checked = AppSettings.Current.AutoUpdate };
        install.CheckedChanged += (_, _) => Change(s => s.AutoUpdate = install.Checked);
        page.Add(Flow.Setting(Glyphs.Update, "Instalarlas sola", "Apenas encuentra una versión nueva, a los 2 segundos se actualiza y vuelve a abrirse como estaba, sin que tengas que hacer nada. Apagado: aparece el botón «Actualizar»", install));
        return page;
    }

    Page BuildSettings()
    {
        var s = AppSettings.Current;
        var page = new Page("Configuración");

        page.Add(Flow.Subtitle("Esta computadora"));
        var name = Flow.Field(240);
        name.Text = s.PcName;
        name.PlaceholderText = Environment.MachineName;
        name.Leave += (_, _) => Change(x => x.PcName = name.Text.Trim());
        page.Add(Flow.Setting(Glyphs.Rename, "Nombre", "Con el que la ve el teléfono", name));
        var autostart = new ToggleSwitch { Checked = Autostart.Enabled };
        autostart.CheckedChanged += (_, _) =>
        {
            try { if (Autostart.Enabled != autostart.Checked) Autostart.Enabled = autostart.Checked; }
            catch (Exception e) { Log.Write("Inicio automático: " + e.Message); }
        };
        page.Add(Flow.Setting(Glyphs.Power, "Iniciar con Windows", "Lucy Remota se abre sola al prender la PC", autostart));
        var minimized = new ToggleSwitch { Checked = s.StartMinimized };
        minimized.CheckedChanged += (_, _) => Change(x => x.StartMinimized = minimized.Checked);
        page.Add(Flow.Setting(Glyphs.Pc, "Abrir minimizada en la bandeja", "Arranca sin mostrar la ventana", minimized));

        // Permisos (como en Jarvis): qué puede hacer Lucy con tus archivos, correos y sitios.
        page.Add(Flow.Subtitle("Permisos"));
        var files = Flow.Combo(240);
        files.Items.AddRange(Modules.FilePermissions.Levels);
        files.SelectedIndex = Math.Clamp(s.FilesLevel, 0, 3);
        files.SelectionChangeCommitted += (_, _) => Change(x => x.FilesLevel = files.SelectedIndex);
        page.Add(Flow.Setting(Glyphs.Rename, "Archivos y carpetas", "Buscar, leer, crear, mover y copiar. La papelera siempre pregunta en el teléfono antes", files));
        var mail = new ToggleSwitch { Checked = s.AllowEmail };
        mail.CheckedChanged += (_, _) => Change(x => x.AllowEmail = mail.Checked);
        page.Add(Flow.Setting(Glyphs.Phone, "Preparar correos", "Lucy deja el correo listo; lo mandás vos", mail));
        var web = new ToggleSwitch { Checked = s.AllowWeb };
        web.CheckedChanged += (_, _) => Change(x => x.AllowWeb = web.Checked);
        page.Add(Flow.Setting(Glyphs.Pc, "Abrir sitios web", "En el navegador de esta computadora", web));
        page.Add(Flow.Caption("Siempre bloqueado: Windows, Archivos de programas, ProgramData, AppData, la raíz de los discos, " +
            "la carpeta de Lucy, archivos de claves y contraseñas, carpetas de red, programas y scripts. Nunca se pisa ni se borra nada para siempre."));

        page.Add(Flow.Subtitle("Cómo se ve Lucy"));
        var look = Flow.Combo(240);
        look.Items.AddRange(VisualView.Options.Select(o => (object)o.Name).ToArray());
        look.SelectedIndex = Math.Max(0, Array.FindIndex(VisualView.Options, o => o.Id == s.Visual));
        look.SelectionChangeCommitted += (_, _) =>
        {
            var id = VisualView.Options[look.SelectedIndex].Id;
            Change(x => x.Visual = id);
            visual?.SetVisual(id);
        };
        page.Add(Flow.Setting(Glyphs.Home, "Visual", "Mapa mental, anillo, galaxia, cerebro… (en Inicio también: «Cambiar visual»)", look));

        page.Add(Flow.Subtitle("Música"));
        var music = Flow.Combo(280);
        music.Items.Add("Automática (YouTube Music, Spotify…)");
        music.SelectedIndex = 0;
        _ = FillMusicAppsAsync(music);
        music.SelectionChangeCommitted += (_, _) => Change(x => x.MusicApp = music.SelectedIndex <= 0 ? "" : music.SelectedItem?.ToString() ?? "");
        page.Add(Flow.Setting(Glyphs.Music, "App de música", "Para «poné música» y «poné …»", music));
        var hidden = new ToggleSwitch { Checked = s.HiddenMusic };
        hidden.CheckedChanged += (_, _) => Change(x => x.HiddenMusic = hidden.Checked);
        page.Add(Flow.Setting(Glyphs.Hidden, "Música a escondidas", "Si YouTube Music está detrás, minimizado o cerrado, Lucy pone la canción sin mostrar nada y lo deja como estaba", hidden));

        page.Add(Flow.Subtitle("Conexión"));
        var relayUrl = Flow.Field(300);
        relayUrl.Text = s.RelayUrl;
        relayUrl.Enabled = s.UseRelay;
        var relay = new ToggleSwitch { Checked = s.UseRelay };
        relay.CheckedChanged += (_, _) => { relayUrl.Enabled = relay.Checked; Change(x => x.UseRelay = relay.Checked); };
        page.Add(Flow.Setting(Glyphs.Globe, "Conectarme por Internet", "Si el teléfono está en otra red, por el relé de Cloudflare (cifrado de punta a punta)", relay));
        relayUrl.Leave += (_, _) =>
        {
            var url = relayUrl.Text.Trim();
            if (url.Length == 0) url = RelayClient.DefaultUrl;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http"))
            {
                MessageBox.Show(this, "La dirección del relé tiene que empezar con https://", "Lucy Remota");
                relayUrl.Text = AppSettings.Current.RelayUrl;
                return;
            }
            relayUrl.Text = url;
            if (url != AppSettings.Current.RelayUrl) Change(x => x.RelayUrl = url);
        };
        page.Add(Flow.Setting(Glyphs.Link, "Dirección del relé", null, relayUrl));

        page.Add(Flow.Subtitle("Órdenes"));
        var save = new ToggleSwitch { Checked = s.SaveHistory };
        save.CheckedChanged += (_, _) => Change(x => x.SaveHistory = save.Checked);
        page.Add(Flow.Setting(Glyphs.Save, "Guardar el historial de órdenes", null, save));
        var orders = new ToggleSwitch { Checked = s.NotifyOrders };
        orders.CheckedChanged += (_, _) => Change(x => x.NotifyOrders = orders.Checked);
        page.Add(Flow.Setting(Glyphs.Bell, "Avisar cada orden que llega", "Un aviso por orden (si las notificaciones están prendidas)", orders));

        page.Add(Flow.Subtitle("Privacidad y acceso"));
        var notify = new ToggleSwitch { Checked = s.ShowNotifications };
        notify.CheckedChanged += (_, _) => Change(x => x.ShowNotifications = notify.Checked);
        page.Add(Flow.Setting(Glyphs.Bell, "Mostrar notificaciones en esta PC", "Apagado: Lucy Remota no muestra ningún aviso (ni órdenes, ni llamadas, ni actualizaciones)", notify));
        var hide = new ToggleSwitch { Checked = s.HideApp };
        hide.CheckedChanged += (_, _) => SetHidden(hide);
        page.Add(Flow.Setting(Glyphs.Eye, "Ocultar aplicación", "Sin ícono en la bandeja, sin barra de tareas ni Alt+Tab; sigue funcionando. Vuelve a verse abriendo Lucy Remota otra vez o con Ctrl+Alt+Shift+L", hide));

        page.Add(Flow.Subtitle("Teléfono por USB"));
        var grant = new PillButton("Dar permisos");
        grant.Click += async (_, _) =>
        {
            grant.Enabled = false;
            string result;
            try { result = await Task.Run(() => PhoneSetup.GrantAllAsync(m => Log.Write("Permisos: " + m))); }
            catch (Exception e) { result = "No pude terminar: " + e.Message; Log.Write("Permisos: " + e); }
            grant.Enabled = true;
            Log.Write("Permisos: " + result.Replace('\n', ' '));
            MessageBox.Show(this, result, "Permisos para Sara y Lucy", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        page.Add(Flow.Setting(Glyphs.Usb, "Dar todos los permisos al teléfono", "Con el teléfono conectado por USB: todos los permisos para Sara y Lucy de una vez", grant));

        page.Add(Flow.Subtitle("Diagnóstico"));
        var log = new PillButton("Ver registro");
        log.Click += (_, _) => Modules.M.ShellOpen(Paths.File("registro.txt"));
        page.Add(Flow.Setting(Glyphs.Document, "Registro", "Lo que hizo Lucy Remota (sirve para encontrar fallas)", log));
        var folder = new PillButton("Abrir");
        folder.Click += (_, _) => Modules.M.ShellOpen(Paths.Data);
        page.Add(Flow.Setting(Glyphs.Folder, "Carpeta de datos", Paths.Data, folder));
        var exit = new PillButton("Salir");
        exit.Click += (_, _) => ExitApp();
        page.Add(Flow.Setting(Glyphs.Exit, "Salir de Lucy Remota", "Deja de recibir órdenes hasta que la vuelvas a abrir", exit));
        return page;
    }

    async Task FillMusicAppsAsync(ComboBox music)
    {
        try
        {
            var list = await apps.MusicAppsAsync();
            if (IsDisposed) return;
            foreach (var a in list) music.Items.Add(a.Name);
            var chosen = AppSettings.Current.MusicApp;
            if (chosen.Length > 0)
            {
                var i = music.Items.IndexOf(chosen);
                if (i < 0) i = music.Items.Add(chosen);
                music.SelectedIndex = i;
            }
        }
        catch (Exception e) { Log.Write("Lista de apps de música: " + e.Message); }
    }

    static void Change(Action<AppSettings> edit)
    {
        var s = AppSettings.Current.Copy();
        edit(s);
        AppSettings.Save(s);
    }

    void SetHidden(ToggleSwitch toggle)
    {
        if (toggle.Checked == AppSettings.Current.HideApp) return;
        if (toggle.Checked && MessageBox.Show(this,
                "Lucy Remota va a seguir funcionando, pero sin ícono en la bandeja, sin barra de tareas ni Alt+Tab.\n\n" +
                "Para volver a verla: abrí Lucy Remota otra vez (no abre otra copia) o apretá Ctrl+Alt+Shift+L. Para dejar de ocultarla, apagá este interruptor.",
                "Ocultar aplicación", MessageBoxButtons.OKCancel, MessageBoxIcon.Information) != DialogResult.OK)
        {
            toggle.Checked = false;
            return;
        }
        Change(x => x.HideApp = toggle.Checked);
        tray.Visible = !toggle.Checked;
        if (toggle.Checked) Hide();
    }

    // ------------------------------------------------------------------ Navegación

    /// <summary>
    /// La rueda del mouse mueve la página aunque el puntero esté sobre una tarjeta o un texto (salvo
    /// sobre una lista desplegable abierta).
    /// </summary>
    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != 0x020A || current == null || !Visible || IsDisposed) return false;
        var target = FromHandle(m.HWnd);
        if (target is ComboBox { DroppedDown: true }) return false;
        var inPage = false;
        for (var c = target; c != null; c = c.Parent)
            if (c == current) { inPage = true; break; }
        if (!inPage) return false;
        var delta = (short)((long)m.WParam >> 16 & 0xFFFF);
        current.ScrollBy(-delta * 72 / 120);
        return true;
    }

    internal int PageCount => pages.Count;

    /// <summary>Para la autoprueba: la página que se ve, con scroll.</summary>
    internal Page? CurrentPage => current;

    internal void ShowPage(int index)
    {
        if (index < 0 || index >= pages.Count) return;
        var (_, page, onShow) = pages[index];
        onShow?.Invoke();
        for (var i = 0; i < pages.Count; i++)
        {
            pages[i].nav.Selected = i == index;
            pages[i].page.Visible = i == index;
        }
        current = page;
        page.PerformLayout();
    }

    // ------------------------------------------------------------------ Avisos (estrictos)

    /// <summary>
    /// Todos los avisos pasan por acá: con «Mostrar notificaciones» apagado, o con la aplicación oculta
    /// (sin ícono), no se muestra ninguno.
    /// </summary>
    void Notify(string title, string text, int ms = 3000, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (!AppSettings.Current.ShowNotifications || AppSettings.Current.HideApp || !tray.Visible) return;
        tray.ShowBalloonTip(ms, title, text, icon);
    }

    // ------------------------------------------------------------------ Lucy en esta PC

    const string DefaultMic = "El predeterminado de Windows";

    async Task ToggleLocalAsync()
    {
        var on = !AppSettings.Current.LocalLucy;
        Change(s => s.LocalLucy = on);
        if (on) await local.StartAsync(); else await local.StopAsync();
        RefreshLocal();
    }

    void RefreshLocal()
    {
        var on = AppSettings.Current.LocalLucy;
        foreach (var t in new[] { localToggle, localToggle2 })
        {
            t.Text = on ? "Desactivar" : "Activar";
            t.Primary = !on;
            t.Invalidate();
        }
        var (text, color, more) = LocalTexts();
        panel?.Push(LocalEvent());
        localStatus.Text = localStatus2.Text = text;
        localStatus.ForeColor = localStatus2.ForeColor = color;
        localDetail.Text = localDetail2.Text = more;
        Flow.Relayout(localStatus);
        Flow.Relayout(localStatus2);
    }

    (string text, Color color, string more) LocalTexts()
    {
        var on = AppSettings.Current.LocalLucy;
        var (text, color) = local.Current switch
        {
            LocalLucy.State.Running => ("Lucy está escuchando en esta PC", Theme.Ok),
            LocalLucy.State.Downloading or LocalLucy.State.Starting => ("Preparando Lucy…", Theme.Text),
            LocalLucy.State.Failed => ("No se pudo abrir Lucy", Theme.Bad),
            _ => (on ? "Activada" : "Lucy en esta PC está apagada", on ? Theme.Text : Theme.Warn),
        };
        var more = local.Detail.Length > 0 && local.Current != LocalLucy.State.Off
            ? local.Detail
            : on ? "Decí «Lucy» cerca de la PC." : "Activala para usar a Lucy sin el teléfono: escucha «Lucy» y hace todo en esta PC.";
        return (text, color, more);
    }

    async Task LoadMicrophonesAsync()
    {
        if (micsLoaded || LocalLucy.Installed() == null) return;
        micsLoaded = true;
        var mics = await local.MicrophonesAsync();
        if (IsDisposed) return;
        micBox.Items.Clear();
        micBox.Items.Add(DefaultMic);
        foreach (var m in mics) micBox.Items.Add(m);
        var currentMic = LocalLucy.CurrentMicrophone();
        micBox.SelectedItem = currentMic.Length > 0 && micBox.Items.Contains(currentMic) ? currentMic : DefaultMic;
    }

    // ------------------------------------------------------------------ Actualizaciones

    async Task<string> CheckNowAsync()
    {
        updateStatus.Text = "Buscando…";
        var latest = await Updater.LatestAsync();
        if (IsDisposed) return "";
        if (latest == null) updateStatus.Text = "No pude buscar actualizaciones. Revisá la conexión a Internet.";
        else if (latest.Version <= Updater.CurrentVersion) updateStatus.Text = $"Está al día (la última es la V{latest.Label}).";
        else Offer(latest);
        Flow.Relayout(updateStatus);
        return updateStatus.Text;
    }

    async Task CheckUpdatesAsync()
    {
        var release = await Updater.AvailableAsync();
        if (release == null || IsDisposed || pendingUpdate?.Version == release.Version) return;
        Offer(release);
        if (AppSettings.Current.AutoUpdate && !Environment.GetCommandLineArgs().Contains("--autoprueba"))
        {
            // Sola: a los 2 segundos se baja, se instala y se vuelve a abrir como estaba.
            Log.Write($"Versión nueva V{release.Label}: se instala sola");
            await Task.Delay(2000);
            if (!IsDisposed && !installing) await InstallUpdateAsync(release, ask: false);
            return;
        }
        Notify("Lucy Remota", $"Hay una versión nueva (V{release.Label}). Abrí Lucy Remota y tocá «Actualizar».", 5000);
    }

    /// <summary>La abrió la versión anterior al actualizarse.</summary>
    public bool JustUpdated { get; init; }

    bool announced;

    void AnnounceUpdate()
    {
        if (!JustUpdated || announced) return;
        announced = true;
        Notify("Lucy Remota", $"Se actualizó sola a la V{Updater.CurrentName}.", 4000);
    }

    void Offer(Updater.Release release)
    {
        pendingUpdate = release;
        sideUpdate.Text = updateNow.Text = $"Actualizar a V{release.Label}";
        sideUpdate.Visible = true;
        Flow.SetShown(updateNow, true);
        updateStatus.Text = $"Hay una versión nueva: V{release.Label}.";
        if (updatesNav != null) { updatesNav.Badge = true; updatesNav.Invalidate(); }
        panel?.Push(new { evento = "actualizacion", label = release.Label });
        sideUpdate.Invalidate();
        Flow.Relayout(updateNow);
    }

    /// <summary>Baja la versión nueva, la abre y cierra ésta. false si no se pudo (avisa por qué).</summary>
    internal async Task<bool> InstallUpdateAsync(Updater.Release release, bool ask = true)
    {
        if (installing) return false;
        if (ask && panel == null && MessageBox.Show(this, $"¿Actualizo Lucy Remota a la V{release.Label}? Se cierra un momento y se vuelve a abrir sola; los teléfonos vinculados se mantienen.",
                "Lucy Remota", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return false;
        installing = true;
        // Sola y en segundo plano: no se muestra nada; la nueva arranca también en segundo plano.
        var background = !ask && !Visible;
        if (ask) ShowFromTray();
        void Say(string t) { status.Text = updateStatus.Text = t; Flow.Relayout(status); Flow.Relayout(updateStatus); panel?.Push(new { evento = "progreso", texto = t }); }
        status.ForeColor = Theme.Text;
        Say("Bajando la actualización…");
        // Sólo cuando cambia el porcentaje (antes se redibujaba la ventana en cada pedacito y quedaba «No responde»).
        var shown = -1;
        var progress = new Progress<int>(p => { if (p == shown) return; shown = p; Say($"Bajando la actualización… {p} %"); });
        var error = await Updater.InstallAsync(release, progress, background);
        installing = false;
        if (error == null)
        {
            ExitApp();
            return true;
        }
        RefreshStatus();
        updateStatus.Text = error;
        // Sola: no se molesta con ventanas; queda el botón «Actualizar» y se reintenta en la próxima búsqueda.
        if (ask && panel != null) panel.Push(new { evento = "progreso", texto = error });
        else if (ask) MessageBox.Show(this, error, "Lucy Remota", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else pendingUpdate = null;
        return false;
    }

    // ------------------------------------------------------------------ Ventana y bandeja

    void Ui(Action a)
    {
        if (IsDisposed) return;
        if (InvokeRequired) BeginInvoke(a); else a();
    }

    protected override void SetVisibleCore(bool value)
    {
        if (startHidden && !IsHandleCreated) { CreateHandle(); value = false; }
        base.SetVisibleCore(value);
    }

    [DllImport("user32.dll")] static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, uint vk);
    [DllImport("user32.dll")] static extern bool UnregisterHotKey(nint hWnd, int id);
    const int HotkeyId = 0x4C52;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Ctrl+Alt+Shift+L: muestra Lucy Remota aunque esté oculta.
        if (!RegisterHotKey(Handle, HotkeyId, 0x0001 | 0x0002 | 0x0004 | 0x4000, (uint)Keys.L)) Log.Write("No se pudo registrar Ctrl+Alt+Shift+L (otro programa lo usa)");
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHotKey(Handle, HotkeyId);
        base.OnHandleDestroyed(e);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam == HotkeyId) { ShowFromTray(); return; }
        base.WndProc(ref m);
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing && integracion?.Active == true) { e.Cancel = true; return; }
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            if (!toldTray && tray.Visible)
            {
                toldTray = true;
                Notify("Lucy Remota sigue activa", "Recibe órdenes desde la bandeja. Para cerrarla: clic derecho › Salir.", 2500);
            }
            return;
        }
        tray.Visible = false;
        base.OnFormClosing(e);
    }

    void ExitApp()
    {
        exiting = true;
        integracion?.Dispose();
        Application.RemoveMessageFilter(this);
        try { local.StopAsync().Wait(5000); } catch { }
        try { live?.StopAsync().Wait(3000); } catch { }
        tray.Visible = false;
        Close();
        Application.Exit();
    }

    void OpenPairing()
    {
        if (pairDialog is { IsDisposed: false }) { pairDialog.Activate(); return; }
        ShowFromTray();
        if (panel != null) { panel.Push(new { evento = "pestana", id = "conexion" }); panel.Push(new { evento = "vincular" }); return; }
        var window = link.StartPairing();
        pairDialog = new PairDialog(window, store);
        pairDialog.FormClosed += (_, _) => { if (link.Pairing == window) link.CancelPairing(); };
        pairDialog.Show(this);
    }

    void RefreshStatus()
    {
        if (installing) return;
        var connected = link.Connected;
        var devices = store.Devices;
        if (devices.Count == 0)
        {
            status.Text = "Ningún teléfono vinculado";
            status.ForeColor = Theme.Warn;
            sphere.Energy = 0.25f;
            visual?.Idle(false);
        }
        else if (connected.Count > 0)
        {
            status.Text = "● Conectada con " + string.Join(", ", connected.Select(x => x.ViaRelay ? x.Name + " (por Internet)" : x.Name));
            status.ForeColor = Theme.Ok;
            sphere.Energy = 0.65f;
            visual?.Idle(true);
        }
        else
        {
            status.Text = "Esperando al teléfono…";
            status.ForeColor = Theme.Text;
            sphere.Energy = 0.3f;
            visual?.Idle(false);
        }
        detail.Text = devices.Count == 0
            ? "Tocá «Vincular teléfono» y escaneá el código con Lucy Remota en el teléfono."
            : connected.Count > 0 ? "Decile «Lucy» al teléfono para darle una orden." : "Abrí Lucy Remota en el teléfono (en la misma red Wi-Fi o por Internet).";
        var last = history.Items.LastOrDefault();
        if (last == null)
        {
            lastOrder.Text = "Todavía no llegó ninguna orden";
            lastOrderDetail.Text = "Las órdenes del teléfono aparecen acá.";
        }
        else
        {
            lastOrder.Text = $"Última orden: {Friendly.GetValueOrDefault(last.Intent, last.Intent)} · {StatusText.GetValueOrDefault(last.Status, (text: last.Status, color: Theme.Muted)).text} · {Ago(last.At)}";
            lastOrderDetail.Text = last.Message;
        }
        tray.Text = connected.Count > 0 ? "Lucy Remota · conectada" : "Lucy Remota · esperando al teléfono";
        panel?.Push(StatusEvent());
        Flow.Relayout(status);
        Flow.Relayout(lastOrder);
    }

    internal static string Ago(DateTimeOffset at)
    {
        var s = DateTimeOffset.UtcNow - at;
        return s.TotalSeconds < 60 ? "recién" : s.TotalMinutes < 60 ? $"hace {(int)s.TotalMinutes} min" : at.ToLocalTime().ToString("dd/MM HH:mm");
    }
}
