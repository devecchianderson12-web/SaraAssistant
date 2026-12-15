using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LucyRemota.Core.Commands;

namespace LucyLinux;

static class M
{
    public static Dictionary<string, ParamSpec> P(params (string name, ParamSpec spec)[] ps) => ps.ToDictionary(p => p.name, p => p.spec);
}

// ---------------------------------------------------------------------------------------- volumen

/// <summary>Volumen con PipeWire (wpctl) o PulseAudio (pactl).</summary>
sealed class AudioModule : ISkillModule
{
    public string Name => "audio";
    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("SET_VOLUME", "audio", "Cambia el volumen general: a un nivel (0–100) o sube/baja puntos.", Risk.Change,
            M.P(("level", new(ParamType.Int, Min: 0, Max: 100)), ("delta", new(ParamType.Int, Min: -100, Max: 100))), OneOf: ["level", "delta"]),
        new("MUTE_AUDIO", "audio", "Silencia o quita el silencio.", Risk.Change, M.P(("muted", new(ParamType.Bool, Required: true)))),
        new("GET_VOLUME", "audio", "Dice el volumen actual.", Risk.Info),
    ];

    public static async Task<int?> VolumeAsync()
    {
        if (Sh.Has("wpctl"))
        {
            var (code, o) = await Sh.RunAsync("wpctl", ["get-volume", "@DEFAULT_AUDIO_SINK@"]);
            var m = Regex.Match(o, @"Volume:\s*([0-9.]+)");
            if (code == 0 && m.Success) return (int)Math.Round(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 100);
        }
        if (Sh.Has("pactl"))
        {
            var (code, o) = await Sh.RunAsync("pactl", ["get-sink-volume", "@DEFAULT_SINK@"]);
            var m = Regex.Match(o, @"(\d+)%");
            if (code == 0 && m.Success) return int.Parse(m.Groups[1].Value);
        }
        return null;
    }

    static async Task<bool> SetAsync(int level)
    {
        level = Math.Clamp(level, 0, 100);
        if (Sh.Has("wpctl")) return (await Sh.RunAsync("wpctl", ["set-volume", "@DEFAULT_AUDIO_SINK@", $"{level}%"])).code == 0;
        if (Sh.Has("pactl")) return (await Sh.RunAsync("pactl", ["set-sink-volume", "@DEFAULT_SINK@", $"{level}%"])).code == 0;
        return false;
    }

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        if (!Sh.Has("wpctl") && !Sh.Has("pactl")) return Outcome.Fail("No encuentro cómo cambiar el volumen (falta pactl o wpctl).", "no_tool");
        switch (intent)
        {
            case "GET_VOLUME":
                return await VolumeAsync() is { } v ? Outcome.Ok($"El volumen está al {v} %.", new JsonObject { ["level"] = v }) : Outcome.Fail("No pude leer el volumen.");
            case "MUTE_AUDIO":
            {
                var mute = p.Bool("muted") == true;
                var ok = Sh.Has("wpctl")
                    ? (await Sh.RunAsync("wpctl", ["set-mute", "@DEFAULT_AUDIO_SINK@", mute ? "1" : "0"])).code == 0
                    : (await Sh.RunAsync("pactl", ["set-sink-mute", "@DEFAULT_SINK@", mute ? "1" : "0"])).code == 0;
                return ok ? Outcome.Ok(mute ? "Listo, silencié la computadora." : "Listo, volvió el sonido.") : Outcome.Fail("No pude cambiar el silencio.");
            }
            default:
            {
                var now = await VolumeAsync() ?? 50;
                var target = p.Int("level") ?? now + (p.Int("delta") ?? 0);
                target = Math.Clamp(target, 0, 100);
                return await SetAsync(target) ? Outcome.Ok($"Listo, volumen al {target} %.", new JsonObject { ["level"] = target }) : Outcome.Fail("No pude cambiar el volumen.");
            }
        }
    }
}

// ---------------------------------------------------------------------------------------- música

/// <summary>
/// Música: YouTube Music (en una ventana de app de Chrome/Chromium/Edge si hay, si no en el navegador)
/// y los controles de cualquier reproductor con playerctl (MPRIS).
/// </summary>
sealed class MediaModule : ISkillModule
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8) };
    public static readonly string[] Services = ["youtube_music", "youtube", "spotify", "soundcloud", "deezer", "apple_music", "amazon_music", "tidal"];

    public string Name => "media";
    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("MEDIA_PLAY", "media", "Pone música: lo que estaba sonando, o busca una canción/artista.", Risk.Change,
            M.P(("query", new(ParamType.String, MaxLength: 120, Description: "Canción, artista o lista")), ("app", new(ParamType.Enum, Options: Services)))),
        new("MEDIA_PAUSE", "media", "Pausa la música.", Risk.Change),
        new("MEDIA_RESUME", "media", "Sigue la música pausada.", Risk.Change),
        new("MEDIA_NEXT", "media", "Pasa a la siguiente canción.", Risk.Change),
        new("MEDIA_PREVIOUS", "media", "Vuelve a la canción anterior.", Risk.Change),
        new("MEDIA_NOW_PLAYING", "media", "Dice qué está sonando.", Risk.Info),
    ];

    static async Task<string?> Player(params string[] args)
    {
        if (!Sh.Has("playerctl")) return null;
        var (code, o) = await Sh.RunAsync("playerctl", args);
        return code == 0 ? o : null;
    }

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        switch (intent)
        {
            case "MEDIA_PLAY" when p.Str("query") is { Length: > 0 } q:
                return await PlayAsync(q, p.Str("app"), ct);
            case "MEDIA_PLAY" or "MEDIA_RESUME":
                if (await Player("play") != null) return Outcome.Ok("Listo, sigue la música.");
                if (intent == "MEDIA_PLAY") { OpenMusic("https://music.youtube.com/"); return Outcome.Ok("Abrí YouTube Music."); }
                return Outcome.Fail(Sh.Has("playerctl") ? "No hay música pausada." : "Para manejar la música instalá playerctl.", "no_player");
            case "MEDIA_PAUSE":
                return await Player("pause") != null ? Outcome.Ok("Listo, pausé la música.") : Outcome.Fail("No está sonando nada (o falta playerctl).");
            case "MEDIA_NEXT":
                if (await Player("next") == null) return Outcome.Fail("No pude pasar de canción.");
                await Task.Delay(800, ct);
                return Outcome.Ok("Siguiente canción" + (await NowAsync() is { } n ? $": {n}." : "."));
            case "MEDIA_PREVIOUS":
                if (await Player("previous") == null) return Outcome.Fail("No pude volver de canción.");
                await Task.Delay(800, ct);
                return Outcome.Ok("Canción anterior" + (await NowAsync() is { } b ? $": {b}." : "."));
            default:
                return await NowAsync() is { } now ? Outcome.Ok($"Está sonando {now}.") : Outcome.Fail("No está sonando nada en la computadora.", "nothing_playing");
        }
    }

    static async Task<string?> NowAsync()
    {
        var o = await Player("metadata", "--format", "«{{title}}» de {{artist}}");
        return string.IsNullOrWhiteSpace(o) || o.StartsWith("«» ") ? null : o.Replace(" de ", " de ").Trim();
    }

    async Task<Outcome> PlayAsync(string query, string? app, CancellationToken ct)
    {
        if (app == "spotify" && Sh.Has("spotify"))
        {
            Sh.Start("spotify", "--uri=spotify:search:" + query);
            return Outcome.Ok($"Busqué «{query}» en Spotify.");
        }
        var id = await FirstVideo(query, ct);
        var url = app == "youtube"
            ? (id != null ? "https://www.youtube.com/watch?v=" + id : "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query))
            : (id != null ? "https://music.youtube.com/watch?v=" + id : "https://music.youtube.com/search?q=" + Uri.EscapeDataString(query));
        // Si ya suena otra cosa en el navegador, se pausa (no suenan dos).
        await Player("--all-players", "pause");
        OpenMusic(url);
        return Outcome.Ok(id != null ? $"Listo, pongo «{query}» en YouTube Music." : $"Te busqué «{query}» en YouTube Music.");
    }

    /// <summary>Una ventana de app (sin pestañas) de Chrome/Chromium/Edge/Brave; si no hay, el navegador de siempre.</summary>
    static void OpenMusic(string url)
    {
        foreach (var b in new[] { "google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "microsoft-edge", "brave-browser" })
            if (Sh.Has(b) && Sh.Start(b, "--app=" + url)) return;
        Sh.Open(url);
    }

    static async Task<string?> FirstVideo(string query, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query));
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (X11; Linux x86_64)");
            req.Headers.TryAddWithoutValidation("Accept-Language", "es");
            using var res = await Http.SendAsync(req, ct);
            var html = await res.Content.ReadAsStringAsync(ct);
            var m = Regex.Match(html, "\"videoRenderer\":\\{\"videoId\":\"([A-Za-z0-9_-]{11})\"");
            if (!m.Success) m = Regex.Match(html, "\"videoId\":\"([A-Za-z0-9_-]{11})\"");
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (Exception) { return null; }
    }
}

// ---------------------------------------------------------------------------------------- programas

/// <summary>Un programa instalado (archivo .desktop del menú de aplicaciones).</summary>
sealed record LinuxApp(string Id, string Name, string File, string Exec, string? WmClass);

/// <summary>Programas: abre con gtk-launch/gio, cierra y trae al frente con wmctrl (si está).</summary>
sealed class AppsModule : ISkillModule
{
    List<LinuxApp>? cache;

    public string Name => "apps";
    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("OPEN_APPLICATION", "apps", "Abre un programa instalado.", Risk.Change,
            M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)), ("id", new(ParamType.String, MaxLength: 400)))),
        new("SEARCH_APPLICATIONS", "apps", "Busca programas mientras se escribe o se dicta.", Risk.Info,
            M.P(("query", new(ParamType.String, Required: true, MaxLength: 80)), ("limit", new(ParamType.Int, Min: 1, Max: 20))), Quiet: true),
        new("CLOSE_APPLICATION", "apps", "Cierra un programa abierto (como si tocaras la X).", Risk.Change, M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)))),
        new("FOCUS_APPLICATION", "apps", "Trae al frente un programa abierto.", Risk.Change, M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)))),
        new("LIST_APPLICATIONS", "apps", "Lista los programas instalados.", Risk.Info),
    ];

    static IEnumerable<string> Folders()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var dirs = (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } x ? x : "/usr/local/share:/usr/share").Split(':').ToList();
        dirs.Insert(0, Path.Combine(home, ".local", "share"));
        dirs.Add("/var/lib/flatpak/exports/share");
        dirs.Add(Path.Combine(home, ".local", "share", "flatpak", "exports", "share"));
        dirs.Add("/var/lib/snapd/desktop");
        return dirs.Select(d => Path.Combine(d, "applications")).Where(Directory.Exists).Distinct();
    }

    public List<LinuxApp> All()
    {
        if (cache != null) return cache;
        var list = new Dictionary<string, LinuxApp>();
        foreach (var dir in Folders())
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.desktop", SearchOption.AllDirectories); } catch (Exception) { continue; }
            foreach (var f in files)
            {
                var id = Path.GetFileName(f);
                if (list.ContainsKey(id)) continue;
                try
                {
                    string? name = null, exec = null, wm = null; var hidden = false; var inEntry = false; var isApp = true;
                    foreach (var raw in File.ReadLines(f))
                    {
                        var line = raw.Trim();
                        if (line.StartsWith('[')) { inEntry = line == "[Desktop Entry]"; continue; }
                        if (!inEntry) continue;
                        if (line.StartsWith("Name[es]=")) name = line[9..];
                        else if (line.StartsWith("Name=") && name == null) name = line[5..];
                        else if (line.StartsWith("Exec=")) exec = line[5..];
                        else if (line.StartsWith("StartupWMClass=")) wm = line[15..];
                        else if (line is "NoDisplay=true" or "Hidden=true") hidden = true;
                        else if (line.StartsWith("Type=") && line != "Type=Application") isApp = false;
                    }
                    if (name != null && exec != null && !hidden && isApp) list[id] = new LinuxApp(id, name, f, exec, wm);
                }
                catch (Exception) { }
            }
        }
        return cache = list.Values.OrderBy(a => a.Name).ToList();
    }

    public void Preload() => _ = Task.Run(() => { var n = All().Count; Log.Write($"Programas: {n} encontrados"); });

    List<(LinuxApp app, double score)> Rank(string query, int limit) =>
        All().Select(a => (a, Math.Max(NameMatcher.Score(query, a.Name), NameMatcher.Score(query, Path.GetFileNameWithoutExtension(a.Id)))))
            .Where(x => x.Item2 > 0).OrderByDescending(x => x.Item2).Take(limit).ToList();

    LinuxApp? Best(string name) => Rank(name, 1) is [var top] && top.score >= 0.66 ? top.app : null;

    /// <summary>El programa que se ejecuta («/usr/bin/firefox %u» → «firefox»).</summary>
    static string Binary(LinuxApp a)
    {
        var parts = a.Exec.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(x => !x.Contains('=') || x.StartsWith('/')).ToList();
        if (parts.Count > 0 && parts[0] is "env" or "/usr/bin/env") parts.RemoveAt(0);
        if (parts.Count > 1 && Path.GetFileName(parts[0]) is "flatpak") return parts.LastOrDefault(x => !x.StartsWith('-') && !x.StartsWith('%') && x.Contains('.')) ?? "flatpak";
        return parts.Count > 0 ? Path.GetFileName(parts[0].Trim('"')) : "";
    }

    static bool Launch(LinuxApp a)
    {
        if (Sh.Has("gtk-launch") && Sh.Start("gtk-launch", Path.GetFileNameWithoutExtension(a.Id))) return true;
        if (Sh.Has("gio") && Sh.Start("gio", "launch", a.File)) return true;
        // Sin ayudantes: se ejecuta el programa (sin los %u, %f del menú).
        var parts = a.Exec.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(x => !x.StartsWith('%')).Select(x => x.Trim('"')).ToArray();
        return parts.Length > 0 && Sh.Start(parts[0], parts[1..]);
    }

    /// <summary>Ventanas abiertas (wmctrl): id y título.</summary>
    static async Task<List<(string id, string cls, string title)>> WindowsAsync()
    {
        if (!Sh.Has("wmctrl")) return [];
        var (code, o) = await Sh.RunAsync("wmctrl", ["-lx"]);
        if (code != 0) return [];
        var list = new List<(string, string, string)>();
        foreach (var line in o.Split('\n'))
        {
            var p = line.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
            if (p.Length >= 5) list.Add((p[0], p[2], p[4]));
            else if (p.Length == 4) list.Add((p[0], p[2], ""));
        }
        return list;
    }

    async Task<(string id, string title)?> FindWindowAsync(string name)
    {
        var app = Best(name);
        var words = new[] { NameMatcher.Normalize(name), app != null ? NameMatcher.Normalize(app.Name) : null, app?.WmClass?.ToLowerInvariant(), app != null ? Binary(app).ToLowerInvariant() : null }
            .Where(w => !string.IsNullOrEmpty(w)).Distinct().ToList();
        foreach (var (id, cls, title) in await WindowsAsync())
        {
            var c = cls.ToLowerInvariant(); var t = NameMatcher.Normalize(title);
            if (words.Any(w => c.Contains(w!) || t.Contains(w!))) return (id, title);
        }
        return null;
    }

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        switch (intent)
        {
            case "LIST_APPLICATIONS":
                return Outcome.Ok($"Tenés {All().Count} programas.", new JsonObject { ["apps"] = new JsonArray(All().Select(a => (JsonNode)new JsonObject { ["name"] = a.Name, ["id"] = a.Id }).ToArray()) });
            case "SEARCH_APPLICATIONS":
                return Outcome.Ok("", new JsonObject { ["apps"] = new JsonArray(Rank(p.Str("query")!, p.Int("limit") ?? 8).Select(x => (JsonNode)new JsonObject { ["name"] = x.app.Name, ["id"] = x.app.Id }).ToArray()) });
        }
        var name = p.Str("name")!;
        switch (intent)
        {
            case "OPEN_APPLICATION":
            {
                var app = p.Str("id") is { Length: > 0 } id ? All().FirstOrDefault(a => a.Id == id) : null;
                app ??= Best(name);
                if (app == null)
                {
                    if (NameMatcher.Normalize(name).Contains("youtube music")) { await new MediaModule().ExecuteAsync("MEDIA_PLAY", Params.Empty, ct); return Outcome.Ok("Abrí YouTube Music."); }
                    var maybe = Rank(name, 3).Where(x => x.score >= 0.35).Select(x => x.app.Name).ToList();
                    return Outcome.Fail(maybe.Count == 0 ? $"No encontré {name} en la computadora." : $"No encontré {name}. ¿Quisiste decir {string.Join(" o ", maybe)}?", "not_installed");
                }
                if (await FindWindowAsync(app.Name) is { } open && Sh.Has("wmctrl"))
                {
                    await Sh.RunAsync("wmctrl", ["-i", "-a", open.id]);
                    return Outcome.Ok($"{app.Name} ya estaba abierto: te lo muestro.");
                }
                return Launch(app) ? Outcome.Ok($"Abriendo {app.Name}.", new JsonObject { ["app"] = app.Name }) : Outcome.Fail($"No pude abrir {app.Name}.");
            }
            case "FOCUS_APPLICATION":
            {
                if (!Sh.Has("wmctrl")) return Outcome.Fail("Para traer ventanas al frente instalá wmctrl.", "no_tool");
                if (await FindWindowAsync(name) is not { } w) return new Outcome(Status.Error, $"{name} no está abierto.", null, "not_running");
                await Sh.RunAsync("wmctrl", ["-i", "-a", w.id]);
                return Outcome.Ok($"Listo, te muestro {name}.");
            }
            default: // CLOSE_APPLICATION
            {
                if (Sh.Has("wmctrl") && await FindWindowAsync(name) is { } w)
                {
                    await Sh.RunAsync("wmctrl", ["-i", "-c", w.id]);
                    return Outcome.Ok($"Listo, cerré {name}.");
                }
                // Sin wmctrl (Wayland): se le pide al programa que se cierre (como cerrar la ventana).
                var app = Best(name);
                var bin = app != null ? Binary(app) : "";
                if (bin.Length > 1 && bin is not ("flatpak" or "sh" or "bash" or "env") && (await Sh.RunAsync("pkill", ["-TERM", "-x", bin])).code == 0)
                    return Outcome.Ok($"Listo, cerré {app!.Name}.");
                return new Outcome(Status.Error, $"{name} no está abierto.", null, "not_running");
            }
        }
    }
}

// ---------------------------------------------------------------------------------------- sistema

sealed class SystemModule : ISkillModule
{
    public string Name => "system";
    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("LOCK_SESSION", "system", "Bloquea la computadora.", Risk.Change),
        new("SCREEN_OFF", "system", "Apaga la pantalla (se prende al mover el mouse).", Risk.Change),
        new("SLEEP", "system", "¿Suspendo la computadora?", Risk.Sensitive),
        new("SHUTDOWN", "system", "¿Apago la computadora?", Risk.Sensitive, M.P(("minutes", new(ParamType.Int, Min: 1, Max: 1440)))),
        new("RESTART", "system", "¿Reinicio la computadora?", Risk.Sensitive, M.P(("minutes", new(ParamType.Int, Min: 1, Max: 1440)))),
        new("CANCEL_SHUTDOWN", "system", "Cancela un apagado o reinicio pendiente.", Risk.Change),
    ];

    static CancellationTokenSource? pending;

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        switch (intent)
        {
            case "LOCK_SESSION":
                if ((await Sh.RunAsync("loginctl", ["lock-session"])).code == 0) return Outcome.Ok("Listo, bloqueé la computadora.");
                if (Sh.Has("xdg-screensaver") && (await Sh.RunAsync("xdg-screensaver", ["lock"])).code == 0) return Outcome.Ok("Listo, bloqueé la computadora.");
                return Outcome.Fail("No pude bloquear la computadora.");
            case "SCREEN_OFF":
                if (Sh.Has("xset") && (await Sh.RunAsync("xset", ["dpms", "force", "off"])).code == 0) return Outcome.Ok("Listo, apagué la pantalla.");
                if (Sh.Has("busctl") && (await Sh.RunAsync("busctl", ["--user", "call", "org.gnome.Shell", "/org/gnome/ScreenSaver", "org.gnome.ScreenSaver", "SetActive", "b", "true"])).code == 0)
                    return Outcome.Ok("Listo, apagué la pantalla.");
                return Outcome.Fail("No pude apagar la pantalla.");
            case "CANCEL_SHUTDOWN":
            {
                var had = pending != null;
                pending?.Cancel(); pending = null;
                return Outcome.Ok(had ? "Listo, cancelé el apagado." : "No había ningún apagado pendiente.");
            }
        }
        if (!Settings.Current.AllowPower) return Outcome.Fail("Apagar y reiniciar están desactivados en los ajustes de Lucy.", "disabled");
        var verb = intent switch { "SLEEP" => "suspend", "RESTART" => "reboot", _ => "poweroff" };
        var what = intent switch { "SLEEP" => "suspendo", "RESTART" => "reinicio", _ => "apago" };
        if (p.Int("minutes") is { } min)
        {
            pending?.Cancel();
            var cts = pending = new CancellationTokenSource();
            _ = Task.Run(async () =>
            {
                try { await Task.Delay(TimeSpan.FromMinutes(min), cts.Token); await Sh.RunAsync("systemctl", [verb]); } catch (OperationCanceledException) { }
            });
            return Outcome.Ok($"Listo, en {min} minutos {what} la computadora.");
        }
        _ = Task.Run(async () => { await Task.Delay(1500); await Sh.RunAsync("systemctl", [verb]); });
        return Outcome.Ok($"Listo, {what} la computadora.");
    }
}

// ---------------------------------------------------------------------------------------- información y web

sealed class InfoModule : ISkillModule
{
    public string Name => "info";
    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("GET_TIME", "info", "Dice la hora de la computadora.", Risk.Info),
        new("GET_SYSTEM_INFO", "info", "Batería, disco y memoria de la computadora.", Risk.Info),
        new("NOTIFY", "info", "Muestra un aviso del teléfono en la computadora (por ejemplo, quién te llama).", Risk.Change,
            M.P(("text", new(ParamType.String, Required: true, MaxLength: 200)), ("title", new(ParamType.String, MaxLength: 60)), ("pause_media", new(ParamType.Bool)))),
        new("WEB_SEARCH", "web", "Busca algo en Google en el navegador.", Risk.Change, M.P(("query", new(ParamType.String, Required: true, MaxLength: 200)))),
        new("OPEN_WEBSITE", "web", "Abre una página web en el navegador.", Risk.Change, M.P(("url", new(ParamType.String, Required: true, MaxLength: 500)))),
    ];

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        switch (intent)
        {
            case "GET_TIME":
                return Outcome.Ok($"Son las {DateTime.Now:HH:mm}.", new JsonObject { ["time"] = DateTime.Now.ToString("HH:mm"), ["date"] = DateTime.Now.ToString("yyyy-MM-dd") });
            case "GET_SYSTEM_INFO":
                return Outcome.Ok(SystemInfo());
            case "NOTIFY":
            {
                if (p.Bool("pause_media") == true && Sh.Has("playerctl")) await Sh.RunAsync("playerctl", ["--all-players", "pause"]);
                var ok = Sh.Has("notify-send") && (await Sh.RunAsync("notify-send", ["-a", "Lucy Remota", p.Str("title") ?? "Lucy", p.Str("text")!])).code == 0;
                return ok ? Outcome.Ok("Lo mostré en la computadora.") : Outcome.Fail("No pude mostrar el aviso (falta notify-send).");
            }
            case "WEB_SEARCH":
                return Sh.Open("https://www.google.com/search?q=" + Uri.EscapeDataString(p.Str("query")!))
                    ? Outcome.Ok($"Te busqué «{p.Str("query")}» en Google.") : Outcome.Fail("No pude abrir el navegador.");
            default: // OPEN_WEBSITE
            {
                var url = p.Str("url")!.Trim();
                if (!url.Contains("://")) url = "https://" + url;
                if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http")) return Outcome.Fail("Esa dirección no es una página web.");
                return Sh.Open(u.ToString()) ? Outcome.Ok($"Abrí {u.Host}.") : Outcome.Fail("No pude abrir el navegador.");
            }
        }
    }

    static string SystemInfo()
    {
        var parts = new List<string>();
        try
        {
            var bat = Directory.GetDirectories("/sys/class/power_supply").FirstOrDefault(d => Path.GetFileName(d).StartsWith("BAT"));
            if (bat != null)
            {
                var cap = File.ReadAllText(Path.Combine(bat, "capacity")).Trim();
                var st = File.Exists(Path.Combine(bat, "status")) ? File.ReadAllText(Path.Combine(bat, "status")).Trim() : "";
                parts.Add($"Batería al {cap} %" + (st == "Charging" ? ", cargando" : ""));
            }
        }
        catch (Exception) { }
        try
        {
            var mem = File.ReadAllLines("/proc/meminfo").ToDictionary(l => l.Split(':')[0], l => long.Parse(Regex.Match(l, @"\d+").Value));
            parts.Add($"memoria libre {mem["MemAvailable"] / 1024 / 1024.0:0.0} de {mem["MemTotal"] / 1024 / 1024.0:0.0} GB");
        }
        catch (Exception) { }
        try
        {
            var d = new DriveInfo(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
            parts.Add($"disco libre {d.AvailableFreeSpace / 1e9:0} de {d.TotalSize / 1e9:0} GB");
        }
        catch (Exception) { }
        return parts.Count == 0 ? "No pude leer los datos de la computadora." : string.Join(", ", parts) + ".";
    }
}

// ---------------------------------------------------------------------------------------- archivos

/// <summary>Archivos de texto y carpetas, sólo dentro de tu carpeta personal (nunca pisa nada).</summary>
sealed class FilesModule : ISkillModule
{
    const string PathHelp = "Ruta dentro de tu carpeta personal, por ejemplo «escritorio/lista.txt» o «documentos».";
    public string Name => "files";
    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("LIST_FOLDER", "files", "Dice qué hay en una carpeta de la computadora.", Risk.Info, M.P(("path", new(ParamType.String, Required: true, MaxLength: 300, Description: PathHelp)))),
        new("CREATE_FOLDER", "files", "Crea una carpeta.", Risk.Change, M.P(("path", new(ParamType.String, Required: true, MaxLength: 300, Description: PathHelp)))),
        new("CREATE_TEXT_FILE", "files", "Crea un archivo de texto nuevo (.txt o .md) con lo que se dicte.", Risk.Change,
            M.P(("path", new(ParamType.String, Required: true, MaxLength: 300, Description: "Por ejemplo escritorio/lista de compras.txt")), ("content", new(ParamType.String, Required: true, MaxLength: 50_000)))),
        new("OPEN_FILE", "files", "Abre un documento, foto, canción, video o carpeta con su programa.", Risk.Change, M.P(("path", new(ParamType.String, Required: true, MaxLength: 300, Description: PathHelp)))),
    ];

    static string Known(string folder)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string? Xdg(string key)
        {
            try
            {
                var line = File.ReadLines(Path.Combine(home, ".config", "user-dirs.dirs")).FirstOrDefault(l => l.StartsWith(key + "="));
                return line?.Split('=', 2)[1].Trim('"').Replace("$HOME", home);
            }
            catch (Exception) { return null; }
        }
        string Pick(string key, params string[] names) => Xdg(key) is { } x && Directory.Exists(x) ? x
            : names.Select(n => Path.Combine(home, n)).FirstOrDefault(Directory.Exists) ?? Path.Combine(home, names[0]);
        return NameMatcher.Normalize(folder) switch
        {
            "escritorio" or "desktop" => Pick("XDG_DESKTOP_DIR", "Escritorio", "Desktop"),
            "documentos" or "documents" or "mis documentos" => Pick("XDG_DOCUMENTS_DIR", "Documentos", "Documents"),
            "descargas" or "downloads" => Pick("XDG_DOWNLOAD_DIR", "Descargas", "Downloads"),
            "imagenes" or "fotos" or "pictures" => Pick("XDG_PICTURES_DIR", "Imágenes", "Pictures"),
            "musica" or "music" => Pick("XDG_MUSIC_DIR", "Música", "Music"),
            "videos" => Pick("XDG_VIDEOS_DIR", "Vídeos", "Videos"),
            "inicio" or "carpeta personal" or "home" or "~" => home,
            _ => "",
        };
    }

    /// <summary>«escritorio\lista.txt» → /home/vos/Escritorio/lista.txt. Nunca sale de tu carpeta personal.</summary>
    public static string? Resolve(string raw)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var parts = raw.Replace('\\', '/').Trim().Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (parts.Count == 0) return home;
        if (parts[0] == "~") parts.RemoveAt(0);
        string start = home;
        if (parts.Count > 0 && Known(parts[0]) is { Length: > 0 } k) { start = k; parts.RemoveAt(0); }
        var full = Path.GetFullPath(Path.Combine([start, .. parts]));
        return full == home || full.StartsWith(home + "/", StringComparison.Ordinal) ? full : null;
    }

    public Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct) => Task.Run(() =>
    {
        if (Resolve(p.Str("path")!) is not { } path) return Outcome.Fail("Sólo trabajo dentro de tu carpeta personal.", "outside_home");
        switch (intent)
        {
            case "LIST_FOLDER":
            {
                if (!Directory.Exists(path)) return Outcome.Fail("No encontré esa carpeta.");
                var items = Directory.EnumerateFileSystemEntries(path).Select(Path.GetFileName).Where(n => n != null && !n.StartsWith('.')).Take(200).ToList();
                return Outcome.Ok(items.Count == 0 ? "La carpeta está vacía." : $"Hay {items.Count} cosas.", new JsonObject { ["items"] = new JsonArray(items.Select(n => (JsonNode)n!).ToArray()) });
            }
            case "CREATE_FOLDER":
                if (Directory.Exists(path)) return Outcome.Ok("Esa carpeta ya existía.");
                Directory.CreateDirectory(path);
                return Outcome.Ok($"Creé la carpeta {Path.GetFileName(path)}.");
            case "OPEN_FILE":
                if (!File.Exists(path) && !Directory.Exists(path)) return Outcome.Fail("No encontré ese archivo.");
                return Sh.Open(path) ? Outcome.Ok($"Abrí {Path.GetFileName(path)}.") : Outcome.Fail("No pude abrirlo.");
            default: // CREATE_TEXT_FILE
            {
                var ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext is not (".txt" or ".md")) path += ".txt";
                var dir = Path.GetDirectoryName(path)!;
                Directory.CreateDirectory(dir);
                var final = path;
                for (var i = 2; File.Exists(final); i++) final = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
                File.WriteAllText(final, p.Str("content")!);
                Log.Write("Archivo creado: " + final);
                return Outcome.Ok($"Creé {Path.GetFileName(final)} en {Path.GetFileName(dir)}.");
            }
        }
    }, ct);
}
