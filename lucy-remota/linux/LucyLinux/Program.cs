using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Link;
using LucyRemota.Core.Protocol;
using LucyRemota.Linux;
using LucyRemota.Modules;

namespace LucyRemota;

/// <summary>
/// Lucy Remota para Linux: el mismo programa que en Windows.
///   lucy-remota                 abre Lucy con su ventana
///   lucy-remota --minimizada    abre Lucy escondida en la bandeja (al entrar a la sesión)
///   lucy-remota --version
///   lucy-remota --autoprueba carpeta   prueba completa sin teléfono (la usa la compilación en la nube)
/// </summary>
static class Program
{
    static int Main(string[] args)
    {
        if (args.Contains("--version")) { Console.WriteLine(Updater.CurrentName); return 0; }
        var test = Array.IndexOf(args, "--autoprueba");
        if (test >= 0) return SelfTest.RunAsync(args.Length > test + 1 ? args[test + 1] : "autoprueba", args.Contains("--ventana")).GetAwaiter().GetResult();

        // Una sola Lucy por usuario: si ya está abierta, se le pide que se muestre.
        var socketPath = Paths.File("lucy.sock");
        if (TryShowOther(socketPath)) { Console.WriteLine("Lucy ya está abierta: la muestro."); return 0; }

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Error grave: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Error en segundo plano: " + e.Exception.GetBaseException().Message); e.SetObserved(); };
        if (Environment.GetEnvironmentVariable("DISPLAY") is not { Length: > 0 } && Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is not { Length: > 0 })
        {
            Console.Error.WriteLine("Lucy Remota necesita el escritorio (no encontré DISPLAY ni WAYLAND_DISPLAY).");
            return 1;
        }
        // WebKitGTK en Wayland con XWayland: la ventana y el globito usan X11 (mueven, quedan arriba y la captura anda).
        if (Plataforma.EsWayland && Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 }) Environment.SetEnvironmentVariable("GDK_BACKEND", "x11");
        // Algunas placas de video viejas dejan la página en blanco con la aceleración de WebKit.
        Environment.SetEnvironmentVariable("WEBKIT_DISABLE_COMPOSITING_MODE", "1");
        // Wayland: el servicio de ydotool (mouse y teclado) tiene que estar corriendo; lo arranca Lucy.
        if (Plataforma.EsWayland && Sh.Has("ydotoold") && !Sh.Run("pgrep", "-u", Environment.UserName, "-x", "ydotoold").ok)
            Sh.Start("ydotoold");

        Log.Write($"Lucy Remota para Linux {Updater.CurrentName} · {Plataforma.NombreSistema} · {(Plataforma.EsWayland ? "Wayland" : "X11")} · sonido {(Sonido.HayPulse ? "PulseAudio/PipeWire" : "ALSA")} — datos en {Paths.Data}");
        var store = new PcStore();
        var history = new History();
        var (registry, apps) = Build();
        registry.Logged += history.Add;
        MusicTaste.Start();
        var link = new PcLink(store, registry, Log.Write);
        void ApplyRelay()
        {
            var s = AppSettings.Current;
            link.RelayUrl = s.UseRelay && Uri.TryCreate(s.RelayUrl, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? s.RelayUrl : null;
            Log.Write(link.RelayUrl != null ? "Relé para redes distintas: " + link.RelayUrl : "Relé desactivado (sólo red local)");
        }
        ApplyRelay();
        AppSettings.Changed += ApplyRelay;
        registry.PhoneOrdersBlocked = () => AppSettings.Current.LocalMode;
        apps.Preload();
        link.Start();

        var hidden = args.Contains("--minimizada") || args.Contains("--fondo") || AppSettings.Current.StartMinimized;
        var ventana = new Ventana(link, store, history, apps, registry, hidden);
        using var listener = Listen(socketPath, ventana.Mostrar);
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => ventana.Salir());
        ventana.Run();
        Log.Write("Lucy se cierra");
        try { link.DisposeAsync().AsTask().Wait(2000); } catch (Exception) { }
        try { File.Delete(socketPath); } catch (Exception) { }
        return 0;
    }

    public static (CommandRegistry registry, AppsModule apps) Build()
    {
        var apps = new AppsModule();
        var registry = new CommandRegistry([new AudioModule(), new MediaModule(apps), apps, new SystemModule(), new InfoModule(), new RemoteScreenModule(), new FilesModule()]);
        return (registry, apps);
    }

    static bool TryShowOther(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            s.Connect(new UnixDomainSocketEndPoint(path));
            s.Send("mostrar\n"u8);
            return true;
        }
        catch (Exception) { try { File.Delete(path); } catch (Exception) { } return false; }
    }

    /// <summary>Escucha a otras copias que se abren («mostrar»): sólo tu usuario puede usar el enchufe.</summary>
    static IDisposable Listen(string path, Action show)
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            s.Bind(new UnixDomainSocketEndPoint(path));
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            s.Listen(4);
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        using var c = await s.AcceptAsync();
                        var buf = new byte[16];
                        var n = await c.ReceiveAsync(buf);
                        if (System.Text.Encoding.ASCII.GetString(buf, 0, n).StartsWith("mostrar")) show();
                    }
                    catch (ObjectDisposedException) { return; }
                    catch (Exception) { }
                }
            });
        }
        catch (Exception e) { Log.Write("Una sola copia: " + e.Message); }
        return s;
    }
}

/// <summary>Prueba sin teléfono: un teléfono simulado se vincula y manda órdenes de verdad; también la página y la ventana.</summary>
static class SelfTest
{
    public static async Task<int> RunAsync(string dir, bool ventana)
    {
        Directory.CreateDirectory(dir);
        var fails = 0;
        var report = new System.Text.StringBuilder();
        void Line(string s) { Console.WriteLine(s); report.AppendLine(s); }
        void Ok(string what, string detail = "") => Line($"OK   {what} {detail}");
        void Fail(string what, string detail = "") { fails++; Line($"FAIL {what} {detail}"); }
        void Info(string what, string detail = "") => Line($"INFO {what} {detail}");

        Info("versión", Updater.CurrentName + " · " + Plataforma.NombreSistema);
        Info("datos", Paths.Data);
        Info("sonido", Sonido.HayPulse ? "PulseAudio/PipeWire" : "ALSA");
        var (registry, apps) = Program.Build();
        var names = registry.Catalog.Select(c => c.Name).ToHashSet();
        foreach (var need in new[] { "SET_VOLUME", "MEDIA_PLAY", "OPEN_APPLICATION", "CLOSE_APPLICATION", "LOCK_SESSION", "GET_TIME", "WEB_SEARCH", "CREATE_TEXT_FILE", "SHUTDOWN", "FIND_FILE", "SCREEN_FRAME", "TAKE_SCREENSHOT", "OPEN_SYSTEM_PAGE" })
            if (names.Contains(need)) Ok("orden disponible", need); else Fail("orden disponible", need);
        var all = await apps.AllAsync();
        Info("programas encontrados", all.Count + " · " + string.Join(", ", all.Take(8).Select(a => a.Name)));

        var store = new PcStore();
        await using var phone = new PhoneSimulator();
        await using var link = new PcLink(store, registry, s => Info("enlace", s), discoveryPort: phone.UdpPort) { BeaconInterval = TimeSpan.FromMilliseconds(100), RelayUrl = null };
        link.ExtraTargets.Add(new IPEndPoint(IPAddress.Loopback, phone.UdpPort));
        var w = link.StartPairing();
        var uri = new Uri(w.QrPayload(store.PcId, store.PcName, store.Key.PublicSpki));
        var q = uri.Query.TrimStart('?').Split('&').Select(x => x.Split('=', 2)).ToDictionary(x => x[0], x => Uri.UnescapeDataString(x[1]));
        phone.PendingQr = (q["pc"], J.FromB64Url(q["f"]), J.FromB64Url(q["t"]));
        link.Start();
        if (await phone.WaitConnectedAsync(TimeSpan.FromSeconds(10))) Ok("teléfono vinculado y conectado", store.Devices.FirstOrDefault()?.Name ?? "");
        else { Fail("teléfono vinculado y conectado"); return 1; }

        async Task<JsonObject> Cmd(string intent, JsonObject? p = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var st = await phone.CommandAsync(intent, p);
            Info("  " + intent, $"{st[^1].Str("status")} «{st[^1].Str("message")}» ({sw.ElapsedMilliseconds} ms)");
            return st[^1];
        }
        var time = await Cmd("GET_TIME");
        if (time.Str("status") == "success") Ok("hora desde el teléfono"); else Fail("hora desde el teléfono", time.ToJsonString());
        await Cmd("GET_SYSTEM_INFO");
        var docs = FileGuard.Folders["documentos"];
        Directory.CreateDirectory(docs);
        var file = await Cmd("CREATE_TEXT_FILE", new JsonObject { ["path"] = "documentos/prueba de lucy.txt", ["content"] = "hola desde el teléfono" });
        var created = Directory.EnumerateFiles(docs, "prueba de lucy*.txt").FirstOrDefault();
        if (file.Str("status") == "success" && created != null) Ok("archivo de texto", created); else Fail("archivo de texto", file.ToJsonString());
        var found = await Cmd("FIND_FILE", new JsonObject { ["name"] = "prueba lucy" });
        if (found.Str("status") == "success") Ok("buscar archivo en todos lados"); else Fail("buscar archivo en todos lados", found.ToJsonString());
        var guessed = await Cmd("OPEN_FILE", new JsonObject { ["path"] = "documentos/prueba-de-lucy.txt" });
        Info("ruta dicha con el nombre no exacto", guessed.Str("message") ?? "");
        if (created != null) File.Delete(created);
        var outside = await Cmd("CREATE_TEXT_FILE", new JsonObject { ["path"] = "/etc/lucy.txt", ["content"] = "x" });
        if (outside.Str("status") != "success") Ok("no escribe en el sistema"); else Fail("no escribe en el sistema");
        var secret = await Cmd("READ_FILE", new JsonObject { ["path"] = "~/.ssh/id_rsa" });
        if (secret.Str("status") != "success") Ok("no lee claves"); else Fail("no lee claves");
        var shut = await Cmd("SHUTDOWN");
        if (shut.Str("status") == "needs_confirmation") Ok("apagar pide confirmación"); else Fail("apagar pide confirmación", shut.ToJsonString());
        await Cmd("SET_VOLUME", new JsonObject { ["level"] = 35 });
        await Cmd("GET_VOLUME");

        // Un juego suelto en otra carpeta: «abrí Gladius Mori» tiene que encontrar «Gladio.Mori v1.0.82».
        var game = Path.Combine(Plataforma.Inicio, "JuegosPrueba", "Gladio.Mori v1.0.82");
        Directory.CreateDirectory(game);
        var exe = Path.Combine(game, "GladioMori.x86_64");
        File.WriteAllText(exe, "#!/bin/sh\necho jugando > \"$(dirname \"$0\")/abierto.txt\"\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var open = await Cmd("OPEN_APPLICATION", new JsonObject { ["name"] = "Gladius Mori" });
        await Task.Delay(1500);
        if (open.Str("status") == "success" && File.Exists(Path.Combine(game, "abierto.txt"))) Ok("juego por nombre parecido", open.Str("message") ?? "");
        else Fail("juego por nombre parecido", open.ToJsonString());
        Directory.Delete(Path.Combine(Plataforma.Inicio, "JuegosPrueba"), true);
        var none = await Cmd("OPEN_APPLICATION", new JsonObject { ["name"] = "programa que no existe xyz" });
        if (none.Str("status") != "success") Ok("programa inexistente"); else Fail("programa inexistente");

        // «Abrí el bloc de notas» y «cerralo» con el editor que traiga esta distro (si trae alguno).
        var bloc = await Cmd("OPEN_APPLICATION", new JsonObject { ["name"] = "bloc de notas" });
        if (bloc.Str("status") == "success")
        {
            Ok("bloc de notas abierto", bloc.Str("message") ?? "");
            await Task.Delay(4000);
            // Con el nombre de Windows («notepad»), como a veces lo pide el cerebro: tiene que ser el mismo.
            var close = await Cmd("CLOSE_APPLICATION", new JsonObject { ["name"] = "notepad" });
            if (close.Str("status") == "success") Ok("bloc de notas cerrado (pedido como «notepad»)"); else Fail("bloc de notas cerrado", close.ToJsonString());
        }
        else Info("bloc de notas", "esta distro no trae editor de texto: no se prueba");

        if (X11.Available)
        {
            var screen = await Cmd("SCREEN_FRAME", new JsonObject { ["width"] = 640 });
            if (screen.Str("status") == "success" && screen["result"]?["image"] != null) Ok("pantalla en vivo"); else Fail("pantalla en vivo", screen.Str("message") ?? "");
            try { var jpg = ScreenEye.Capture(800); Ok("Lucy ve la pantalla", $"{jpg.Length / 1024} KB"); }
            catch (Exception e) { Fail("Lucy ve la pantalla", e.Message); }
        }
        else Info("pantalla", "sin DISPLAY: no se prueba");

        // La página: los mismos pedidos que en Windows.
        var v = new Ventana(link, store, history: new History(), apps, registry, startHidden: true);
        using var doc = JsonDocument.Parse("{}");
        var snap = JsonSerializer.Serialize(await v.HandleAsync("inicio", doc.RootElement));
        if (snap.Contains("\"ajustes\"") && snap.Contains("\"telefonos\"") && snap.Contains("\"voces\"")) Ok("datos de la ventana", $"{snap.Length} letras");
        else Fail("datos de la ventana", snap);
        using var qr = JsonDocument.Parse("{}");
        var pair = JsonSerializer.Serialize(await v.HandleAsync("vincular", qr.RootElement));
        if (pair.Contains("data:image/png;base64,")) Ok("código QR para vincular"); else Fail("código QR para vincular", pair);
        await v.HandleAsync("cancelar-vinculo", qr.RootElement);

        // La voz con la clave de Google (si está, en la compilación de la nube).
        var key = Secrets.Get(Secrets.Google);
        if (key.Length > 0)
        {
            try
            {
                var voice = await new LiveLucy(registry).ProbeVoiceAsync(key, Path.Combine(dir, "voz"), CancellationToken.None);
                if (voice.Contains('✘'))
                {
                    // La voz la entiende un modelo en la nube con audios sintéticos: a veces oye mal.
                    // Se repite una vez (queda anotado el primer intento); si vuelve a fallar, es falla.
                    Info("voz, primer intento", voice);
                    voice = await new LiveLucy(registry).ProbeVoiceAsync(key, Path.Combine(dir, "voz"), CancellationToken.None);
                }
                Line(voice);
                if (voice.Contains('✘')) fails++;
            }
            catch (Exception e) { Info("voz", "no se pudo probar: " + e.Message); }
        }
        else Info("voz", "sin clave de Google: no se prueba");

        File.WriteAllText(Path.Combine(dir, "informe.txt"), report.ToString());
        Line(fails == 0 ? "RESULTADO: todo OK" : $"RESULTADO: {fails} fallas");
        if (ventana) return fails;
        return fails == 0 ? 0 : 1;
    }
}
