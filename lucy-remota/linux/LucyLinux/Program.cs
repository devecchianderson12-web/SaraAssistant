using System.Runtime.InteropServices;
using System.Net;
using System.Reflection;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Core.Link;
using LucyRemota.Core.Protocol;

namespace LucyLinux;

/// <summary>
/// Lucy Remota para Linux: recibe las órdenes del teléfono (como en Windows), escucha siempre con
/// Gemini Live y se maneja desde una página en el navegador (http://127.0.0.1:47811).
///   lucy-remota            abre Lucy (y la página de ajustes)
///   lucy-remota --fondo    abre Lucy sin la página (al iniciar la sesión)
///   lucy-remota --autoprueba carpeta   prueba completa sin teléfono (la usa la compilación en la nube)
/// </summary>
static class Program
{
    public static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "1.0.0";
    public static string IconPath => new[] { Path.Combine(AppContext.BaseDirectory, "lucy-remota.png"), "/usr/share/icons/hicolor/256x256/apps/lucy-remota.png" }.FirstOrDefault(File.Exists) ?? "";

    static async Task<int> Main(string[] args)
    {
        if (args.Contains("--version")) { Console.WriteLine(Version); return 0; }
        var test = Array.IndexOf(args, "--autoprueba");
        if (test >= 0) return await SelfTest.RunAsync(args.Length > test + 1 ? args[test + 1] : "autoprueba");

        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Write("Error grave: " + e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log.Write("Error en segundo plano: " + e.Exception.GetBaseException().Message); e.SetObserved(); };

        var store = new PcStore();
        var (registry, apps) = Build();
        var live = new Live(registry);
        var link = new PcLink(store, registry, Log.Write);
        void ApplyRelay()
        {
            var s = Settings.Current;
            link.RelayUrl = s.UseRelay && Uri.TryCreate(s.RelayUrl, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" ? s.RelayUrl : null;
        }
        ApplyRelay();
        Settings.Changed += ApplyRelay;
        void SetListening(bool on)
        {
            Settings.Update(x => x.Listen = on);
            if (on) live.Start(); else _ = live.StopAsync();
            Log.Write(on ? "Escucha continua: prendida" : "Escucha continua: apagada");
        }
        using var ui = new WebUi(link, store, live, SetListening);
        registry.Logged += ui.Remember;
        // Una sola Lucy: si ya está abierta, se muestra su página y listo.
        if (!ui.TryStart())
        {
            if (!args.Contains("--fondo")) Sh.Open(WebUi.Address);
            Console.WriteLine("Lucy ya está abierta: " + WebUi.Address);
            return 0;
        }
        Log.Write($"Lucy Remota para Linux {Version} — datos en {Paths.Data} — ajustes en {WebUi.Address}");
        apps.Preload();
        link.Start();
        if (Settings.Current.Listen) live.Start();
        if (!args.Contains("--fondo")) Sh.Open(WebUi.Address);

        var quit = new TaskCompletionSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.TrySetResult(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => quit.TrySetResult();
        PosixSignalRegistration.Create(PosixSignal.SIGTERM, _ => quit.TrySetResult());
        await quit.Task;
        Log.Write("Lucy se cierra");
        await live.StopAsync();
        await link.DisposeAsync();
        return 0;
    }

    public static (CommandRegistry registry, AppsModule apps) Build()
    {
        var apps = new AppsModule();
        var registry = new CommandRegistry([new AudioModule(), new MediaModule(), apps, new SystemModule(), new InfoModule(), new FilesModule()]);
        return (registry, apps);
    }
}

/// <summary>Prueba sin teléfono: un teléfono simulado se vincula y manda órdenes de verdad; también la página y la voz.</summary>
static class SelfTest
{
    public static async Task<int> RunAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        Paths.Use(Path.Combine(Path.GetFullPath(dir), "datos"));
        var fails = 0;
        void Ok(string what, string detail = "") => Console.WriteLine($"OK   {what} {detail}");
        void Fail(string what, string detail = "") { fails++; Console.WriteLine($"FAIL {what} {detail}"); }
        void Info(string what, string detail = "") => Console.WriteLine($"INFO {what} {detail}");

        Info("versión", Program.Version);
        var (registry, apps) = Program.Build();
        var names = registry.Catalog.Select(c => c.Name).ToHashSet();
        foreach (var need in new[] { "SET_VOLUME", "MEDIA_PLAY", "OPEN_APPLICATION", "CLOSE_APPLICATION", "LOCK_SESSION", "GET_TIME", "WEB_SEARCH", "CREATE_TEXT_FILE", "SHUTDOWN" })
            if (names.Contains(need)) Ok("orden disponible", need); else Fail("orden disponible", need);
        Info("programas encontrados", apps.All().Count + " · " + string.Join(", ", apps.All().Take(8).Select(a => a.Name)));

        // Teléfono simulado: se vincula con el QR y manda órdenes.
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

        async Task<JsonObject> Cmd(string intent, JsonObject? p = null, bool confirmed = false)
        {
            var st = await phone.CommandAsync(intent, p, confirmed: confirmed);
            return st[^1];
        }
        var time = await Cmd("GET_TIME");
        if (time.Str("status") == "success") Ok("hora desde el teléfono", time.Str("message") ?? ""); else Fail("hora desde el teléfono", time.ToJsonString());
        var info = await Cmd("GET_SYSTEM_INFO");
        Info("datos de la computadora", info.Str("message") ?? "");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var file = await Cmd("CREATE_TEXT_FILE", new JsonObject { ["path"] = "documentos/prueba de lucy.txt", ["content"] = "hola desde el teléfono" });
        var created = Directory.EnumerateFiles(home, "prueba de lucy*.txt", SearchOption.AllDirectories).FirstOrDefault();
        if (file.Str("status") == "success" && created != null) { Ok("archivo de texto", created); File.Delete(created); }
        else Fail("archivo de texto", file.ToJsonString());
        var outside = await Cmd("CREATE_TEXT_FILE", new JsonObject { ["path"] = "../../etc/lucy.txt", ["content"] = "x" });
        if (outside.Str("status") != "success") Ok("no escribe fuera de tu carpeta", outside.Str("message") ?? ""); else Fail("no escribe fuera de tu carpeta");
        var shut = await Cmd("SHUTDOWN");
        if (shut.Str("status") == "needs_confirmation") Ok("apagar pide confirmación"); else Fail("apagar pide confirmación", shut.ToJsonString());
        var vol = await Cmd("SET_VOLUME", new JsonObject { ["level"] = 35 });
        Info("volumen", $"{vol.Str("status")} «{vol.Str("message")}»");
        var open = await Cmd("OPEN_APPLICATION", new JsonObject { ["name"] = "programa que no existe xyz" });
        if (open.Str("status") != "success") Ok("programa inexistente", open.Str("message") ?? ""); else Fail("programa inexistente");

        // La página de ajustes.
        var live = new Live(registry);
        using var ui = new WebUi(link, store, live, _ => { });
        if (ui.TryStart())
        {
            using var http = new HttpClient();
            var page = await http.GetStringAsync(WebUi.Address);
            var state = JsonNode.Parse(await http.GetStringAsync(WebUi.Address + "api/estado"))!;
            if (page.Contains("L U C Y") && state["phones"]!.AsArray().Count == 1) Ok("página de ajustes", $"{page.Length} letras, 1 teléfono");
            else Fail("página de ajustes");
            using var bad = new HttpRequestMessage(HttpMethod.Post, WebUi.Address + "api/vincular") { Content = new StringContent("{}") };
            var r = await http.SendAsync(bad);
            if (r.StatusCode == HttpStatusCode.Forbidden) Ok("la página no acepta órdenes de otros sitios"); else Fail("la página no acepta órdenes de otros sitios", r.StatusCode.ToString());
        }
        else Fail("página de ajustes", "puerto ocupado");

        // La voz (si hay clave): conecta con Gemini Live.
        if (Secrets.Get(Secrets.Google).Length > 0)
        {
            Settings.Update(s => s.Listen = true);
            Info("escucha", "conectando con Gemini Live (sin micrófono real puede fallar)");
            live.Start();
            await Task.Delay(8000);
            Info("escucha", "estado: " + live.State + " · " + Log.Tail(3).Replace('\n', ' '));
            await live.StopAsync();
        }
        Console.WriteLine(fails == 0 ? "RESULTADO: todo OK" : $"RESULTADO: {fails} fallas");
        return fails == 0 ? 0 : 1;
    }
}
