using System.Diagnostics;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Native;

namespace LucyRemota.Modules;

/// <summary>
/// Un programa del menú Inicio (o del escritorio): nombre visible e identificador para abrirlo.
/// [Shortcut]: su acceso directo. [WebId]: si es una app web instalada desde Chrome/Edge (como
/// YouTube Music), su id de Chrome (32 letras) o «app:» + la dirección.
/// </summary>
sealed record InstalledApp(string Name, string AppId, string? Shortcut = null, string? WebId = null, string Kind = "inicio")
{
    public bool IsWebApp => WebId != null;
}

/// <summary>
/// Aplicaciones de Windows: abrir, cerrar y traer al frente. Sólo se abren programas que están en
/// el menú Inicio (la lista la arma Windows); nunca se ejecuta un nombre como comando.
/// </summary>
sealed class AppsModule : ISkillModule
{
    List<InstalledApp>? cache;
    DateTime cachedAt;
    readonly SemaphoreSlim cacheLock = new(1, 1);

    public string Name => "apps";

    /// <summary>Programas fuera del menú Inicio (registro, portables).</summary>
    public ProgramIndex Index { get; } = new();
    static readonly string UsageFile = Paths.File("programas-uso.json");
    readonly Dictionary<string, int> usage = LoadUsage();

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("OPEN_APPLICATION", "apps", "Abre un programa o juego (menú Inicio y sus carpetas, tienda, Steam, portables o cualquier disco). El nombre no tiene que ser exacto.", Risk.Change,
            M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)), ("id", new(ParamType.String, MaxLength: 400)))),
        new("SEARCH_APPLICATIONS", "apps", "Busca programas mientras se escribe o se dicta (como el buscador de Windows).", Risk.Info,
            M.P(("query", new(ParamType.String, Required: true, MaxLength: 80)), ("limit", new(ParamType.Int, Min: 1, Max: 20))), Quiet: true),
        new("CLOSE_APPLICATION", "apps", "Cierra un programa abierto (como si tocaras la X).", Risk.Change, M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)))),
        new("FOCUS_APPLICATION", "apps", "Trae al frente un programa abierto.", Risk.Change, M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)))),
        new("LIST_APPLICATIONS", "apps", "Lista los programas instalados.", Risk.Info),
    ];

    /// <summary>Lee la lista de apps en segundo plano al arrancar (así la primera orden es rápida).</summary>
    public void Preload() { _ = Apps(); Index.Refresh(); }

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        var blocked = FilePermissions.Check(intent);
        if (blocked != null) return Outcome.Fail(blocked, "permission");
        if (intent == "LIST_APPLICATIONS")
        {
            var list = await Apps();
            return Outcome.Ok($"Hay {list.Count} programas.", new JsonObject { ["apps"] = new JsonArray(list.Select(a => (JsonNode)a.Name).ToArray()) });
        }
        if (intent == "SEARCH_APPLICATIONS")
        {
            var hits = await SearchAsync(p.Str("query")!, p.Int("limit") ?? 8);
            return Outcome.Ok("", new JsonObject { ["apps"] = Json(hits) });
        }
        var name = p.Str("name")!;
        switch (intent)
        {
            case "OPEN_APPLICATION":
            {
                var all = await AllAsync();
                InstalledApp? app = null;
                if (p.Str("id") is { Length: > 0 } wanted) app = all.FirstOrDefault(a => a.AppId.Equals(wanted, StringComparison.OrdinalIgnoreCase));
                if (app == null)
                {
                    var hits = Rank(name, all, 5);
                    if (hits.Count == 0 || hits[0].Score < ProgramSearch.OpenThreshold)
                    {
                        // No está en la lista: se busca en los discos (juegos y portables guardados en cualquier carpeta).
                        // Tope corto: el teléfono espera la respuesta unos 10 s.
                        if (await Task.Run(() => Index.DeepFind(name, TimeSpan.FromSeconds(6), ct), CancellationToken.None) is { Count: > 0 } && !ct.IsCancellationRequested)
                        {
                            all = await AllAsync();
                            hits = Rank(name, all, 5);
                        }
                    }
                    if (hits.Count == 0 || hits[0].Score < ProgramSearch.OpenThreshold)
                    {
                        var maybe = hits.Where(h => h.Score >= 250).Take(3).ToList();
                        var msg = maybe.Count == 0 ? $"No encontré {name} en la computadora."
                            : $"No encontré {name}. ¿Quisiste decir {string.Join(", ", maybe.Take(maybe.Count - 1).Select(h => h.Name))}{(maybe.Count > 1 ? " o " : "")}{maybe[^1].Name}?";
                        return new Outcome(Status.Error, msg, new JsonObject { ["suggestions"] = Json(maybe) }, "not_installed");
                    }
                    app = all.First(a => a.AppId == hits[0].Id);
                }
                // Una app web (YouTube Music de Chrome, por ejemplo) ya abierta: se trae su ventana en lugar de abrir otra.
                if (app.IsWebApp && WebMusic.FindWindow(app) is var open and not 0)
                {
                    Win32.BringToFront(open);
                    return Outcome.Ok($"{app.Name} ya estaba abierto: te lo muestro.", new JsonObject { ["app"] = app.Name });
                }
                Launch(app);
                Used(app);
                return Outcome.Ok($"Abriendo {app.Name} en tu computadora.", new JsonObject { ["app"] = app.Name, ["kind"] = app.Kind });
            }
            case "CLOSE_APPLICATION":
            {
                // YouTube Music de Chrome: se cierra su ventana (no tiene programa propio).
                if (await WebWindowAsync(name) is { } web)
                {
                    Native.WinUi.Close(web.h);
                    return Outcome.Ok($"Listo, cerré {web.label}.", new JsonObject { ["app"] = web.label, ["windows"] = 1 });
                }
                var procs = await WindowsOf(name);
                if (procs.Count == 0) return new Outcome(Status.Error, $"{name} no está abierto.", null, "not_running");
                var label = procs[0].label;
                foreach (var (proc, _) in procs) { try { proc.CloseMainWindow(); } catch { } }
                return Outcome.Ok($"Listo, cerré {label}.", new JsonObject { ["app"] = label, ["windows"] = procs.Count });
            }
            default:
            {
                // Una app web (YouTube Music de Chrome): su ventana es de Chrome, no tiene programa propio.
                if (await WebWindowAsync(name) is { } web)
                {
                    Win32.BringToFront(web.h);
                    return Outcome.Ok($"Listo, te muestro {web.label}.");
                }
                var procs = await WindowsOf(name);
                if (procs.Count == 0) return new Outcome(Status.Error, $"{name} no está abierto.", null, "not_running");
                Win32.BringToFront(procs[0].proc.MainWindowHandle);
                return Outcome.Ok($"Listo, te muestro {procs[0].label}.");
            }
        }
    }

    /// <summary>La ventana abierta de una app web con ese nombre («YouTube Music»), o null.</summary>
    async Task<(nint h, string label)?> WebWindowAsync(string name)
    {
        var all = await AllAsync();
        var hits = Rank(name, all, 1);
        var app = hits.Count > 0 && hits[0].Score >= ProgramSearch.OpenThreshold ? all.FirstOrDefault(a => a.AppId == hits[0].Id) : null;
        if (app is not { IsWebApp: true } && NameMatcher.Normalize(name).Contains("youtube music")) app = MusicApp("youtube");
        if (app is not { IsWebApp: true }) return null;
        var h = WebMusic.FindWindow(app);
        return h == 0 ? null : (h, app.Name);
    }

    public InstalledApp? Find(string name) => cache == null ? null : NameMatcher.Best(name, cache, a => a.Name, 0.8);

    /// <summary>Apps de música, en orden de preferencia: la de YouTube Music instalada (Chrome/Edge), Spotify, las demás y el reproductor de Windows.</summary>
    static readonly string[][] MusicPriority =
    [
        ["youtube music"], ["spotify"], ["deezer"], ["amazon music"], ["apple music"], ["tidal"], ["soundcloud"],
    ];

    /// <summary>Reproductores de Windows: sólo si los elegís en Ajustes (solos no ponen nada sin canciones guardadas).</summary>
    static readonly string[] LocalPlayers = ["media player", "reproductor multimedia", "groove"];

    /// <summary>
    /// Sin app de música instalada: YouTube Music en una ventana de app del navegador (Chrome o Edge,
    /// con tu sesión), sin pestañas. Se maneja igual que la instalada.
    /// </summary>
    public static readonly InstalledApp BrowserMusic = new("YouTube Music", "web:youtube-music", WebId: "app:https://music.youtube.com/");

    /// <summary>
    /// La app de música a usar: la pedida («spotify»/«youtube»), la elegida en Ajustes o la mejor
    /// instalada (YouTube Music de Chrome/Edge, Spotify, …).
    /// </summary>
    public InstalledApp? MusicApp(string? wanted)
    {
        var list = cache ?? Apps().GetAwaiter().GetResult();
        InstalledApp? Match(string[] names) => list.FirstOrDefault(a => names.Any(n => NameMatcher.Normalize(a.Name).Contains(n)));
        // «YouTube Music» que no se reconoce como app web (otro tipo de acceso directo): igual se usa
        // YouTube Music en una ventana de app, nunca YouTube común ni una carpeta.
        InstalledApp? Fix(InstalledApp? a) => a != null && !a.IsWebApp && NameMatcher.Normalize(a.Name).Contains("youtube") ? BrowserMusic : a;
        if (wanted == "spotify") return Match(["spotify"]);
        if (wanted == "youtube") return Fix(Match(["youtube music"])) ?? BrowserMusic;
        if (AppSettings.Current.MusicApp is { Length: > 0 } chosen && list.FirstOrDefault(a => a.Name == chosen) is { } picked) return Fix(picked);
        return Fix(MusicPriority.Select(Match).FirstOrDefault(a => a != null)) ?? BrowserMusic;
    }

    /// <summary>Las apps de música instaladas (para elegir en Ajustes).</summary>
    public async Task<List<InstalledApp>> MusicAppsAsync()
    {
        var list = await Apps();
        return MusicPriority.Append(LocalPlayers).SelectMany(names => list.Where(a => names.Any(n => NameMatcher.Normalize(a.Name).Contains(n))))
            .DistinctBy(a => a.Name).ToList();
    }

    /// <summary>Abre el programa como desde su ícono (el acceso directo, si lo hay: así la app web abre con su perfil de Chrome).</summary>
    public void Launch(InstalledApp app)
    {
        if (app.Shortcut != null && File.Exists(app.Shortcut)) M.ShellOpen(app.Shortcut);
        else if (app.WebId is { } w && w.StartsWith("app:https://", StringComparison.Ordinal) && !File.Exists(app.AppId))
        {
            // Ventana de app del navegador (sin barra ni pestañas), con el perfil de siempre.
            var browser = BrowserPath("chrome.exe") ?? BrowserPath("msedge.exe");
            if (browser != null) { using var _ = Process.Start(new ProcessStartInfo(browser) { UseShellExecute = false, ArgumentList = { "--app=" + w[4..] } }); }
            else M.ShellOpen(w[4..]);
        }
        else if (app.AppId.StartsWith("steam://rungameid/", StringComparison.Ordinal) || app.AppId.StartsWith("com.epicgames.launcher://apps/", StringComparison.Ordinal))
            M.ShellOpen(app.AppId); // Steam / Epic abren el juego (con su sesión y actualizaciones).
        else if (Path.IsPathRooted(app.AppId) && File.Exists(app.AppId)) M.ShellOpen(app.AppId);
        else if (ResolveKnownFolder(app.AppId) is { } path) M.ShellOpen(path);
        // Un id de Windows de verdad (no una ruta): si no, el Explorador abriría Documentos.
        else if (!app.AppId.Contains('\\') && !app.AppId.Contains(':')) M.ShellOpen("explorer.exe", "shell:AppsFolder\\" + app.AppId);
        else throw new InvalidOperationException($"no sé cómo abrir {app.Name}");
    }

    /// <summary>«{6D809377-…}\Google\Chrome\chrome.exe» (así lista Windows algunos programas) → la ruta real.</summary>
    static string? ResolveKnownFolder(string id)
    {
        var m = System.Text.RegularExpressions.Regex.Match(id, @"^\{([0-9A-Fa-f-]{36})\}\\(.+)$");
        if (!m.Success) return null;
        try
        {
            var guid = Guid.Parse(m.Groups[1].Value);
            if (Native.KnownFolders.Path(guid) is not { } root) return null;
            var full = Path.Combine(root, m.Groups[2].Value);
            return File.Exists(full) ? full : null;
        }
        catch (Exception) { return null; }
    }

    static string? BrowserPath(string exe)
    {
        foreach (var root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
        {
            using var k = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + exe);
            if (k?.GetValue(null) is string path && File.Exists(path)) return path;
        }
        var guess = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", exe);
        return File.Exists(guess) ? guess : null;
    }

    /// <summary>
    /// Abre la app web directo en [url] (YouTube Music en la búsqueda): con su acceso directo (mismo
    /// perfil de Chrome) y el pedido de abrirla en esa dirección. false si no se pudo (se usa la vía normal).
    /// </summary>
    public bool LaunchAt(InstalledApp app, string url)
    {
        if (!url.StartsWith("https://", StringComparison.Ordinal) || app.WebId == null) return false;
        try
        {
            if (app.WebId.StartsWith("app:https://", StringComparison.Ordinal) && !File.Exists(app.AppId) && app.Shortcut == null)
            {
                var browser = BrowserPath("chrome.exe") ?? BrowserPath("msedge.exe");
                if (browser == null) return false;
                using var _ = Process.Start(new ProcessStartInfo(browser) { UseShellExecute = false, ArgumentList = { "--app=" + url } });
                return true;
            }
            if (app.WebId.Length != 32 || app.Shortcut == null || !File.Exists(app.Shortcut)) return false;
            var (target, args) = Sta.Run(() =>
            {
                dynamic wsh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
                dynamic sc = wsh.CreateShortcut(app.Shortcut);
                return ((string)sc.TargetPath, (string)sc.Arguments);
            }).GetAwaiter().GetResult();
            if (!File.Exists(target)) return false;
            using var p = Process.Start(new ProcessStartInfo(target, args + " --app-launch-url-for-shortcuts-menu-item=" + url) { UseShellExecute = false });
            return true;
        }
        catch (Exception) { return false; }
    }

    // ------------------------------------------------------------------ buscador

    /// <summary>Todo lo que se puede abrir: menú Inicio y tienda, más registro y portables (sin repetir).</summary>
    public async Task<List<InstalledApp>> AllAsync()
    {
        var start = await Apps();
        await Index.WaitFirstAsync(TimeSpan.FromSeconds(3));
        var known = new HashSet<string>(start.Select(a => NameMatcher.Normalize(a.Name)));
        var paths = new HashSet<string>(start.Select(a => ResolveKnownFolder(a.AppId) ?? a.AppId), StringComparer.OrdinalIgnoreCase);
        var list = new List<InstalledApp>(start);
        foreach (var e in Index.Entries)
        {
            if (paths.Contains(e.Path) || !known.Add(NameMatcher.Normalize(e.Name))) continue;
            list.Add(new InstalledApp(e.Name, e.Path, Kind: e.Kind));
        }
        return list;
    }

    public async Task<List<ProgramHit>> SearchAsync(string query, int limit = 8) => Rank(query, await AllAsync(), limit);

    List<ProgramHit> Rank(string query, List<InstalledApp> all, int limit)
    {
        lock (usage)
            return ProgramSearch.Search(query, all, a => a.Name, a => a.AppId, a => a.Kind,
                file: a => a.AppId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? a.AppId : null,
                boost: a => (a.Kind == "inicio" ? 100 : a.Kind == "portable" ? 0 : 40) + Math.Min(120, 15 * usage.GetValueOrDefault(a.AppId)),
                limit: limit);
    }

    static JsonArray Json(IEnumerable<ProgramHit> hits) =>
        new(hits.Select(h => (JsonNode)new JsonObject { ["name"] = h.Name, ["id"] = h.Id, ["kind"] = h.Kind }).ToArray());

    /// <summary>Los que más se abren aparecen primero (como en el buscador de Windows).</summary>
    void Used(InstalledApp app)
    {
        lock (usage)
        {
            usage[app.AppId] = usage.GetValueOrDefault(app.AppId) + 1;
            try { File.WriteAllText(UsageFile, System.Text.Json.JsonSerializer.Serialize(usage)); } catch (Exception) { }
        }
    }

    static Dictionary<string, int> LoadUsage()
    {
        try { if (File.Exists(UsageFile)) return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(UsageFile)) ?? new(); }
        catch (Exception) { }
        return new();
    }

    /// <summary>Abre lo elegido en el buscador (y lo cuenta como usado).</summary>
    public async Task<bool> OpenAsync(string id)
    {
        var app = (await AllAsync()).FirstOrDefault(a => a.AppId == id);
        if (app == null) return false;
        if (app.IsWebApp && WebMusic.FindWindow(app) is var open and not 0) Win32.BringToFront(open);
        else Launch(app);
        Used(app);
        return true;
    }

    /// <summary>Vuelve a leer la lista de programas (por ejemplo, después de instalar uno).</summary>
    public void Refresh() { cache = null; Index.Refresh(force: true); }

    static readonly string[] Browsers = ["chrome.exe", "chrome_proxy.exe", "msedge.exe", "msedge_proxy.exe", "brave.exe", "brave_proxy.exe"];

    /// <summary>
    /// Accesos directos de apps web (los que crea Chrome/Edge al «instalar» una página, como YouTube
    /// Music): en el menú Inicio y en el escritorio. Se leen sus argumentos (--app-id=…).
    /// </summary>
    static List<InstalledApp> WebAppShortcuts()
    {
        var found = new List<InstalledApp>();
        var dirs = new[]
        {
            Environment.SpecialFolder.StartMenu, Environment.SpecialFolder.CommonStartMenu,
            Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
        }.Select(Environment.GetFolderPath).Where(d => d.Length > 0 && Directory.Exists(d)).Distinct();
        dynamic? wsh = null;
        try { wsh = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!); } catch { return found; }
        foreach (var dir in dirs)
        {
            IEnumerable<string> links;
            try { links = Directory.EnumerateFiles(dir, "*.lnk", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3, IgnoreInaccessible = true }).ToList(); }
            catch (Exception) { continue; }
            foreach (var lnk in links)
            {
                try
                {
                    dynamic sc = wsh!.CreateShortcut(lnk);
                    string target = sc.TargetPath ?? "";
                    string args = sc.Arguments ?? "";
                    if (!Browsers.Contains(Path.GetFileName(target), StringComparer.OrdinalIgnoreCase)) continue;
                    var id = System.Text.RegularExpressions.Regex.Match(args, @"--app-id=([a-p]{32})");
                    var url = System.Text.RegularExpressions.Regex.Match(args, @"--app=(\S+)");
                    var webId = id.Success ? id.Groups[1].Value : url.Success ? "app:" + url.Groups[1].Value.Trim('"') : null;
                    if (webId != null) found.Add(new InstalledApp(Path.GetFileNameWithoutExtension(lnk), lnk, lnk, webId));
                }
                catch (Exception) { }
            }
        }
        return found;
    }

    public async Task<List<InstalledApp>> Apps()
    {
        await cacheLock.WaitAsync();
        try
        {
            if (cache != null && DateTime.UtcNow - cachedAt < TimeSpan.FromMinutes(10)) return cache;
            cache = await Sta.Run(() =>
            {
                var list = new List<InstalledApp>();
                var shellType = Type.GetTypeFromProgID("Shell.Application")!;
                dynamic shell = Activator.CreateInstance(shellType)!;
                dynamic folder = shell.NameSpace("shell:AppsFolder");
                foreach (var item in folder.Items())
                {
                    string n = item.Name;
                    string id = item.Path;
                    if (string.IsNullOrWhiteSpace(n) || string.IsNullOrWhiteSpace(id)) continue;
                    // Desinstaladores, ayudas y documentación no son «programas» que alguien pida abrir.
                    var low = n.ToLowerInvariant();
                    if (low.Contains("uninstall") || low.Contains("desinstalar") || low.EndsWith(" help") || low.Contains("readme")
                        || low.Contains("website") || low.Contains("documentation") || low.Contains("release notes") || low.Contains("installation notes")
                        || low.EndsWith(" manual") || low.EndsWith(" manuals") || low.Contains("manuals (") || low.Contains("sitio web")) continue;
                    list.Add(new InstalledApp(n, id, WebId: WebMusic.WebAppId(id)));
                }
                // Apps web (YouTube Music de Chrome…): se completan con su acceso directo, y se suman las
                // que sólo están en el escritorio.
                foreach (var web in WebAppShortcuts())
                {
                    var i = list.FindIndex(a => a.Name.Equals(web.Name, StringComparison.OrdinalIgnoreCase));
                    if (i >= 0) list[i] = list[i] with { Shortcut = list[i].Shortcut ?? web.Shortcut, WebId = list[i].WebId ?? web.WebId };
                    else list.Add(web);
                }
                return list;
            });
            cachedAt = DateTime.UtcNow;
            return cache;
        }
        finally { cacheLock.Release(); }
    }

    /// <summary>Ventanas abiertas del programa pedido (por nombre de proceso o título de la ventana).</summary>
    async Task<List<(Process proc, string label)>> WindowsOf(string name)
    {
        var installed = NameMatcher.Best(name, await Apps(), a => a.Name);
        var exe = installed?.AppId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) == true ? Path.GetFileNameWithoutExtension(installed.AppId) : null;
        var me = Environment.ProcessId;
        var result = new List<(Process, string)>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == me || p.MainWindowHandle == 0 || p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase)) continue;
                var byExe = exe != null && p.ProcessName.Equals(exe, StringComparison.OrdinalIgnoreCase);
                var byName = NameMatcher.Score(name, p.ProcessName) >= 0.8 || (installed != null && NameMatcher.Score(installed.Name, p.MainWindowTitle) >= 0.8);
                var byTitle = p.MainWindowTitle.Length > 0 && NameMatcher.Normalize(p.MainWindowTitle).Contains(NameMatcher.Normalize(name));
                if (byExe || byName || byTitle) result.Add((p, installed?.Name ?? p.ProcessName));
            }
            catch { }
        }
        return result;
    }
}
