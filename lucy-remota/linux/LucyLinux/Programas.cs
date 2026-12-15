using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LucyRemota.Core.Commands;
using LucyRemota.Linux;

namespace LucyRemota.Modules;

/// <summary>Un programa o juego que se puede abrir: nombre visible, cómo se abre y de dónde salió.</summary>
sealed record InstalledApp(string Name, string AppId, string Kind = "menu", string? Exe = null, string? WmClass = null);

/// <summary>
/// Programas y juegos en Linux: los del menú (archivos .desktop del sistema, del usuario, Flatpak y Snap),
/// los juegos de Steam (todas sus bibliotecas), y los AppImage y ejecutables sueltos de tu carpeta y de
/// otros discos. «Abrí X» alcanza con el nombre, aunque no sea exacto. Nunca se ejecuta un nombre como comando.
/// </summary>
sealed partial class AppsModule : ISkillModule
{
    public string Name => "apps";

    List<InstalledApp>? cache;
    DateTime cachedAt;
    readonly SemaphoreSlim gate = new(1, 1);
    static readonly string UsageFile = Paths.File("programas-uso.json");
    readonly Dictionary<string, int> usage = LoadUsage();

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("OPEN_APPLICATION", "apps", "Abre un programa o juego (menú de aplicaciones, Steam, Flatpak, Snap, AppImage o cualquier disco). El nombre no tiene que ser exacto.", Risk.Change,
            M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)), ("id", new(ParamType.String, MaxLength: 400)))),
        new("SEARCH_APPLICATIONS", "apps", "Busca programas mientras se escribe o se dicta.", Risk.Info,
            M.P(("query", new(ParamType.String, Required: true, MaxLength: 80)), ("limit", new(ParamType.Int, Min: 1, Max: 20))), Quiet: true),
        new("CLOSE_APPLICATION", "apps", "Cierra un programa abierto (como si tocaras la X).", Risk.Change, M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)))),
        new("FOCUS_APPLICATION", "apps", "Trae al frente un programa abierto.", Risk.Change, M.P(("name", new(ParamType.String, Required: true, MaxLength: 80)))),
        new("LIST_APPLICATIONS", "apps", "Lista los programas instalados.", Risk.Info),
    ];

    public void Preload() => _ = Task.Run(AllAsync);

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        var blocked = FilePermissions.Check(intent);
        if (blocked != null) return Outcome.Fail(blocked, "permission");
        if (intent == "LIST_APPLICATIONS")
        {
            var list = await AllAsync();
            return Outcome.Ok($"Hay {list.Count} programas.", new JsonObject { ["apps"] = new JsonArray(list.Select(a => (JsonNode)a.Name).ToArray()) });
        }
        if (intent == "SEARCH_APPLICATIONS")
            return Outcome.Ok("", new JsonObject { ["apps"] = Json(await SearchAsync(p.Str("query")!, p.Int("limit") ?? 8)) });
        var name = p.Str("name")!;
        switch (intent)
        {
            case "OPEN_APPLICATION":
            {
                var all = await AllAsync();
                InstalledApp? app = null;
                if (p.Str("id") is { Length: > 0 } wanted) app = all.FirstOrDefault(a => a.AppId == wanted);
                if (app == null)
                {
                    var hits = Rank(name, all, 5);
                    if (hits.Count == 0 || hits[0].Score < ProgramSearch.OpenThreshold)
                    {
                        // No está en la lista: se busca en los discos (juegos y programas sueltos), con tope corto.
                        var deep = await Task.Run(() => DeepFind(name, TimeSpan.FromSeconds(6), ct), CancellationToken.None);
                        if (deep.Count > 0 && !ct.IsCancellationRequested) { all = await AllAsync(); hits = Rank(name, all, 5); }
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
                if (!Launch(app)) return Outcome.Fail($"No pude abrir {app.Name}.");
                Used(app);
                return Outcome.Ok($"Abriendo {app.Name} en tu computadora.", new JsonObject { ["app"] = app.Name, ["kind"] = app.Kind });
            }
            case "CLOSE_APPLICATION":
            {
                var wins = await WindowsOf(name);
                if (wins.Count == 0)
                {
                    // Sin wmctrl, en Wayland o sin administrador de ventanas: se cierra el programa en sí.
                    var closed = await CloseProcessAsync(name);
                    return closed != null
                        ? Outcome.Ok($"Listo, cerré {closed}.", new JsonObject { ["app"] = closed })
                        : new Outcome(Status.Error, $"{name} no está abierto.", null, "not_running");
                }
                foreach (var w in wins) Sh.Run("wmctrl", "-i", "-c", w.id);
                return Outcome.Ok($"Listo, cerré {wins[0].label}.", new JsonObject { ["app"] = wins[0].label, ["windows"] = wins.Count });
            }
            default:
            {
                var wins = await WindowsOf(name);
                if (wins.Count == 0) return new Outcome(Status.Error, $"{name} no está abierto.", null, "not_running");
                Sh.Run("wmctrl", "-i", "-a", wins[0].id);
                return Outcome.Ok($"Listo, te muestro {wins[0].label}.");
            }
        }
    }

    // ------------------------------------------------------------------ abrir

    public async Task<bool> OpenAsync(string id)
    {
        var app = (await AllAsync()).FirstOrDefault(a => a.AppId == id);
        if (app == null || !Launch(app)) return false;
        Used(app);
        return true;
    }

    /// <summary>Abre el programa como desde su ícono del menú.</summary>
    public static bool Launch(InstalledApp app)
    {
        if (app.AppId.StartsWith("steam://", StringComparison.Ordinal)) return Sh.Open(app.AppId);
        if (app.AppId.EndsWith(".desktop", StringComparison.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(app.AppId);
            // gtk-launch / gio usan el .desktop tal cual (con su carpeta de trabajo y variables).
            if (Sh.Has("gtk-launch") && Sh.Start("gtk-launch", id)) return true;
            if (Sh.Has("gio") && Sh.Start("gio", "launch", app.AppId)) return true;
            if (app.Exe is { Length: > 0 } exe) return StartExec(exe, Path.GetDirectoryName(app.AppId));
            return false;
        }
        // Ejecutable o AppImage suelto: se abre en su carpeta (los juegos buscan sus archivos ahí).
        if (File.Exists(app.AppId)) return StartIn(app.AppId, Path.GetDirectoryName(app.AppId)!);
        return false;
    }

    static bool StartIn(string exe, string dir)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
            var p = System.Diagnostics.Process.Start(psi);
            if (p == null) return false;
            _ = p.StandardOutput.ReadToEndAsync(); _ = p.StandardError.ReadToEndAsync();
            return true;
        }
        catch (Exception e) { Log.Write($"No pude abrir {exe}: {e.Message}"); return false; }
    }

    /// <summary>La línea Exec= de un .desktop, sin los %f/%u y separada en argumentos (sin shell).</summary>
    static bool StartExec(string exec, string? dir)
    {
        var args = SplitExec(exec).Where(a => !Regex.IsMatch(a, "^%[fFuUdDnNickvm]$")).Select(a => a.Replace("%%", "%")).ToList();
        if (args.Count == 0) return false;
        return Sh.Start(args[0], [.. args.Skip(1)]);
    }

    static List<string> SplitExec(string s)
    {
        var list = new List<string>();
        var cur = new System.Text.StringBuilder();
        bool quoted = false, any = false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '"') { quoted = !quoted; any = true; continue; }
            if (c == '\\' && i + 1 < s.Length && quoted) { cur.Append(s[++i]); continue; }
            if (char.IsWhiteSpace(c) && !quoted) { if (cur.Length > 0 || any) list.Add(cur.ToString()); cur.Clear(); any = false; continue; }
            cur.Append(c);
        }
        if (cur.Length > 0 || any) list.Add(cur.ToString());
        return list;
    }

    // ------------------------------------------------------------------ ventanas abiertas

    /// <summary>Ventanas abiertas cuyo título o programa se parece a [name] (wmctrl).</summary>
    async Task<List<(string id, string label)>> WindowsOf(string name)
    {
        if (!Sh.Has("wmctrl")) return [];
        var (ok, output) = await Sh.RunAsync("wmctrl", ["-l", "-x"]);
        if (!ok) return [];
        var app = (await SearchAsync(name, 1)).FirstOrDefault(h => h.Score >= ProgramSearch.OpenThreshold);
        var known = app == null ? null : (await AllAsync()).FirstOrDefault(a => a.AppId == app.Id);
        var list = new List<(string id, string label, int score)>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // 0x03a00007  0 nautilus.Nautilus  equipo  Título
            var m = Regex.Match(line, @"^(0x[0-9a-f]+)\s+(-?\d+)\s+(\S+)\s+\S+\s*(.*)$");
            if (!m.Success || m.Groups[2].Value == "-1") continue;
            var wmClass = m.Groups[3].Value;
            var title = m.Groups[4].Value;
            if (title.StartsWith("Lucy Remota", StringComparison.Ordinal)) continue;
            var score = Math.Max(ProgramSearch.Score(name, title), ProgramSearch.Score(name, wmClass.Replace('.', ' ')));
            if (known?.WmClass is { Length: > 0 } wc && wmClass.Contains(wc, StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 900);
            if (known?.Exe is { } exe && wmClass.Contains(Path.GetFileName(SplitExec(exe).FirstOrDefault() ?? "\0"), StringComparison.OrdinalIgnoreCase)) score = Math.Max(score, 850);
            if (score >= ProgramSearch.OpenThreshold) list.Add((m.Groups[1].Value, known?.Name ?? title, score));
        }
        return list.OrderByDescending(x => x.score).Select(x => (x.id, x.label)).ToList();
    }

    /// <summary>
    /// Cierra el programa por su proceso (SIGTERM: le pide que se cierre, como la X; no lo mata de golpe).
    /// Devuelve el nombre del programa, o null si no estaba abierto.
    /// </summary>
    async Task<string?> CloseProcessAsync(string name)
    {
        var hit = (await SearchAsync(name, 1)).FirstOrDefault(h => h.Score >= ProgramSearch.OpenThreshold);
        var app = hit == null ? null : (await AllAsync()).FirstOrDefault(a => a.AppId == hit.Id);
        if (app?.Exe is not { Length: > 0 } exec) return null;
        var parts = SplitExec(exec);
        if (parts.Count == 0) return null;
        var bin = Path.GetFileName(parts[0]);
        if (bin == "env") bin = Path.GetFileName(parts.Skip(1).FirstOrDefault(x => !x.Contains('=')) ?? "");
        if (bin == "flatpak")
        {
            var id = parts.LastOrDefault(x => x.Contains('.') && !x.StartsWith('-'));
            return id != null && (await Sh.RunAsync("flatpak", ["kill", id])).ok ? app.Name : null;
        }
        if (bin.Length == 0 || bin is "sh" or "bash" or "python3" or "python" or "java" or "wine" or "steam" or "gtk-launch") return null;
        // El nombre del proceso en Linux tiene como mucho 15 letras.
        var comm = bin.Length > 15 ? bin[..15] : bin;
        if (!(await Sh.RunAsync("pgrep", ["-u", Environment.UserName, "-x", comm])).ok) return null;
        await Sh.RunAsync("pkill", ["-TERM", "-u", Environment.UserName, "-x", comm]);
        return app.Name;
    }

    // ------------------------------------------------------------------ lista

    public async Task<List<InstalledApp>> AllAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (cache != null && DateTime.UtcNow - cachedAt < TimeSpan.FromMinutes(10)) return cache;
            var found = await Task.Run(Scan);
            lock (extra) found.AddRange(extra.Where(e => found.All(f => f.AppId != e.AppId)));
            cache = found;
            cachedAt = DateTime.UtcNow;
            return found;
        }
        finally { gate.Release(); }
    }

    public async Task<List<ProgramHit>> SearchAsync(string query, int limit = 8) => Rank(query, await AllAsync(), limit);

    List<ProgramHit> Rank(string query, List<InstalledApp> all, int limit)
    {
        lock (usage)
            return ProgramSearch.Search(query, all, a => a.Name, a => a.AppId, a => a.Kind,
                file: a => a.Exe != null ? SplitExec(a.Exe).FirstOrDefault() : null,
                boost: a => (a.Kind == "menu" ? 100 : a.Kind == "portable" ? 0 : 40) + Math.Min(120, 15 * usage.GetValueOrDefault(a.AppId)),
                limit: limit);
    }

    static JsonArray Json(IEnumerable<ProgramHit> hits) =>
        new(hits.Select(h => (JsonNode)new JsonObject { ["name"] = h.Name, ["id"] = h.Id, ["kind"] = h.Kind }).ToArray());

    static List<InstalledApp> Scan()
    {
        var home = Plataforma.Inicio;
        var dataDirs = (Environment.GetEnvironmentVariable("XDG_DATA_DIRS") is { Length: > 0 } d ? d : "/usr/local/share:/usr/share").Split(':').ToList();
        dataDirs.Insert(0, Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } h ? h : Path.Combine(home, ".local", "share"));
        dataDirs.AddRange(["/var/lib/flatpak/exports/share", Path.Combine(home, ".local/share/flatpak/exports/share"), "/var/lib/snapd/desktop"]);
        var lang = (Environment.GetEnvironmentVariable("LANG") ?? "es").Split('.')[0];
        var byId = new Dictionary<string, InstalledApp>();
        foreach (var dir in dataDirs.Distinct())
        {
            var apps = Path.Combine(dir, "applications");
            if (!Directory.Exists(apps)) continue;
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(apps, "*.desktop", SearchOption.AllDirectories); } catch (Exception) { continue; }
            foreach (var f in files)
            {
                var id = Path.GetRelativePath(apps, f).Replace('/', '-');
                if (byId.ContainsKey(id)) continue; // el del usuario tapa al del sistema
                var e = ReadDesktop(f, lang);
                if (e == null) { byId[id] = null!; continue; }
                byId[id] = e;
            }
        }
        var list = byId.Values.Where(x => x != null).ToList();
        list.AddRange(SteamGames());
        list.AddRange(Portables());
        return list.DistinctBy(a => a.AppId).ToList();
    }

    static InstalledApp? ReadDesktop(string file, string lang)
    {
        try
        {
            var inEntry = false;
            string? name = null, local = null, exec = null, type = null, wmClass = null;
            bool hidden = false;
            var shortLang = lang.Split('_')[0];
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.StartsWith('[')) { if (inEntry) break; inEntry = line == "[Desktop Entry]"; continue; }
                if (!inEntry) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) continue;
                var k = line[..eq].Trim();
                var v = line[(eq + 1)..].Trim();
                switch (k)
                {
                    case "Name": name = v; break;
                    case "Exec": exec = v; break;
                    case "Type": type = v; break;
                    case "StartupWMClass": wmClass = v; break;
                    case "NoDisplay" or "Hidden" when v == "true": hidden = true; break;
                    default:
                        if (k == $"Name[{lang}]" || local == null && k == $"Name[{shortLang}]") local = v;
                        break;
                }
            }
            if (hidden || type != "Application" || name == null || exec == null) return null;
            return new InstalledApp(local ?? name, file, file.Contains("flatpak") ? "flatpak" : file.Contains("snapd") ? "snap" : "menu", exec, wmClass);
        }
        catch (Exception) { return null; }
    }

    /// <summary>Juegos de Steam (Linux nativo o Proton) de todas sus bibliotecas: se abren por Steam.</summary>
    static List<InstalledApp> SteamGames()
    {
        var list = new List<InstalledApp>();
        var home = Plataforma.Inicio;
        foreach (var steam in new[] { ".steam/steam", ".local/share/Steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam", "snap/steam/common/.local/share/Steam" }.Select(x => Path.Combine(home, x)))
        {
            try
            {
                if (!Directory.Exists(steam)) continue;
                var libs = new List<string> { steam };
                var vdf = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf)) libs.AddRange(Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\"").Select(m => m.Groups[1].Value));
                foreach (var lib in libs.Distinct())
                {
                    var apps = Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(apps)) continue;
                    foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                    {
                        var text = File.ReadAllText(acf);
                        var id = Regex.Match(text, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                        var name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        if (id.Length == 0 || name.Length == 0 || Regex.IsMatch(name, "(?i)redistributable|steamworks|proton|runtime|steam linux")) continue;
                        list.Add(new InstalledApp(name, "steam://rungameid/" + id, "steam"));
                    }
                }
            }
            catch (Exception e) { Log.Write("Programas: no pude leer Steam: " + e.Message); }
        }
        return list.DistinctBy(a => a.AppId).ToList();
    }

    /// <summary>AppImage y programas sueltos en lugares típicos (Aplicaciones, Juegos, Descargas, ~/bin, /opt).</summary>
    static List<InstalledApp> Portables()
    {
        var home = Plataforma.Inicio;
        var list = new List<InstalledApp>();
        var roots = new (string dir, int depth)[]
        {
            (Path.Combine(home, "Applications"), 2), (Path.Combine(home, "Aplicaciones"), 2), (Path.Combine(home, "AppImages"), 2),
            (Path.Combine(home, "Games"), 3), (Path.Combine(home, "Juegos"), 3), (Path.Combine(home, "bin"), 1), (Path.Combine(home, ".local", "bin"), 1),
            (FileGuard.Folders.GetValueOrDefault("descargas") ?? Path.Combine(home, "Downloads"), 2),
            (FileGuard.Folders.GetValueOrDefault("escritorio") ?? Path.Combine(home, "Desktop"), 2), ("/opt", 2),
        };
        foreach (var (dir, depth) in roots)
            foreach (var exe in Executables(dir, depth, 20_000))
                list.Add(new InstalledApp(Friendly(exe), exe, "portable"));
        return list;
    }

    /// <summary>Ejecutables de verdad (binarios ELF, AppImage o .x86_64) hasta [depth] carpetas adentro.</summary>
    static IEnumerable<string> Executables(string root, int depth, int budget)
    {
        if (!Directory.Exists(root)) yield break;
        var stack = new Stack<(string, int)>();
        stack.Push((root, 0));
        while (stack.Count > 0 && budget-- > 0)
        {
            var (dir, level) = stack.Pop();
            string[] files = [], dirs = [];
            try { files = Directory.GetFiles(dir); } catch (Exception) { }
            foreach (var f in files) if (IsProgram(f)) yield return f;
            if (level >= depth) continue;
            try { dirs = Directory.GetDirectories(dir); } catch (Exception) { }
            foreach (var d in dirs)
            {
                var n = Path.GetFileName(d);
                if (n.StartsWith('.') || SkipDirs.Contains(n)) continue;
                try { if (new DirectoryInfo(d).LinkTarget != null) continue; } catch (Exception) { continue; }
                stack.Push((d, level + 1));
            }
        }
    }

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "lib", "lib64", "lib32", "share", "include", "locale", "locales", "resources", "node_modules", "site-packages", "__pycache__", "doc", "docs",
        "man", "plugins", "Plugins", "MonoBleedingEdge", "Mono", "_Data", "jre", "jdk", "steamapps", "compatdata", "shadercache", "proc", "sys",
    };

    static readonly Regex Junk = new(@"^(unins.*|uninstall.*|setup.*|install.*|.*installer.*|update.*|.*updater.*|.*crash.*|.*helper.*|.*report.*|.*launcherhelper.*|.*server.*|.*daemon.*|.*\.so(\.\d+)*|.*\.sh)$", RegexOptions.IgnoreCase);

    static bool IsProgram(string f)
    {
        var name = Path.GetFileName(f);
        if (Junk.IsMatch(name)) return false;
        if (name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".x86_64", StringComparison.Ordinal)) return true;
        try
        {
            if ((File.GetUnixFileMode(f) & UnixFileMode.UserExecute) == 0) return false;
            using var s = File.OpenRead(f);
            Span<byte> head = stackalloc byte[4];
            return s.Read(head) == 4 && head[0] == 0x7F && head[1] == (byte)'E' && head[2] == (byte)'L' && head[3] == (byte)'F' && new FileInfo(f).Length > 200_000;
        }
        catch (Exception) { return false; }
    }

    /// <summary>«Gladio.Mori v1.0.82/GladioMori.x86_64» → «Gladio Mori» (nombre de la carpeta sin versión, o del archivo).</summary>
    static string Friendly(string exe)
    {
        static string Clean(string s) => Regex.Replace(Regex.Replace(s.Replace('.', ' ').Replace('_', ' ').Replace('-', ' '), @"\s*[vV]?\d+(\s\d+)*\s*$", ""), @"\s+(x86 64|AppImage|linux|x64|amd64)$", "", RegexOptions.IgnoreCase).Trim();
        var file = Clean(Path.GetFileNameWithoutExtension(exe));
        var folder = Clean(Path.GetFileName(Path.GetDirectoryName(exe)) ?? "");
        return folder.Length >= 2 && NameMatcher.Normalize(folder).Replace(" ", "").Contains(NameMatcher.Normalize(file).Replace(" ", "")) ? folder : file.Length > 0 ? file : folder;
    }

    readonly List<InstalledApp> extra = [];

    /// <summary>Búsqueda a fondo en tu carpeta y otros discos (un juego en /media/disco/Juegos/…). Lo que encuentra queda en la lista.</summary>
    List<InstalledApp> DeepFind(string query, TimeSpan limit, CancellationToken ct)
    {
        var words = NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToArray();
        if (words.Length == 0) return [];
        bool Like(string n) { var x = NameMatcher.Normalize(n); return words.Any(w => x.Contains(w)) || ProgramSearch.Score(query, n) >= 300; }
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(limit);
        var hits = new System.Collections.Concurrent.ConcurrentDictionary<string, InstalledApp>();
        Parallel.ForEach(Plataforma.RaicesDeBusqueda(), new ParallelOptions { MaxDegreeOfParallelism = 4 }, root =>
        {
            var queue = new Queue<(string dir, int depth)>();
            queue.Enqueue((root, 0));
            var budget = 60_000;
            while (queue.Count > 0 && budget-- > 0 && !time.IsCancellationRequested)
            {
                var (dir, depth) = queue.Dequeue();
                string[] dirs;
                try { dirs = Directory.GetDirectories(dir); } catch (Exception) { continue; }
                foreach (var d in dirs)
                {
                    var n = Path.GetFileName(d);
                    if (n.StartsWith('.') || SkipDirs.Contains(n)) continue;
                    try { if (new DirectoryInfo(d).LinkTarget != null) continue; } catch (Exception) { continue; }
                    if (Like(n)) foreach (var exe in Executables(d, 2, 2000)) hits.TryAdd(exe, new InstalledApp(Friendly(exe), exe, "portable"));
                    else if (depth < 5) queue.Enqueue((d, depth + 1));
                }
                try { foreach (var f in Directory.GetFiles(dir)) if (Like(Path.GetFileName(f)) && IsProgram(f)) hits.TryAdd(f, new InstalledApp(Friendly(f), f, "portable")); }
                catch (Exception) { }
            }
        });
        var list = hits.Values.ToList();
        if (list.Count > 0) { lock (extra) extra.AddRange(list); cache = null; }
        Log.Write($"Programas: búsqueda a fondo de «{query}»: {list.Count} encontrados{(time.IsCancellationRequested ? " (corté por tiempo)" : "")}");
        return list;
    }

    // ------------------------------------------------------------------ música

    /// <summary>Apps de música instaladas (para elegir en Ajustes).</summary>
    public async Task<List<InstalledApp>> MusicAppsAsync()
    {
        var list = await AllAsync();
        string[] names = ["youtube music", "spotify", "deezer", "tidal", "soundcloud", "rhythmbox", "lollypop", "clementine", "strawberry", "audacious", "elisa", "amarok", "deadbeef", "vlc"];
        return names.SelectMany(n => list.Where(a => NameMatcher.Normalize(a.Name).Contains(n))).DistinctBy(a => a.Name).ToList();
    }

    public InstalledApp? MusicApp(string wanted) =>
        (cache ?? AllAsync().GetAwaiter().GetResult()).FirstOrDefault(a => NameMatcher.Normalize(a.Name).Contains(wanted));

    void Used(InstalledApp app)
    {
        lock (usage)
        {
            usage[app.AppId] = usage.GetValueOrDefault(app.AppId) + 1;
            try { File.WriteAllText(UsageFile, JsonSerializer.Serialize(usage)); } catch (Exception) { }
        }
    }

    static Dictionary<string, int> LoadUsage()
    {
        try { return File.Exists(UsageFile) ? JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(UsageFile)) ?? [] : []; }
        catch (Exception) { return []; }
    }
}

/// <summary>
/// Música: controla lo que suene (Spotify, el navegador, Rhythmbox, VLC…) por MPRIS con playerctl, y
/// pone canciones: YouTube Music abre directo la canción pedida (en una ventana de app de Chrome/Chromium
/// si está, o en el navegador), Spotify con su app.
/// </summary>
sealed partial class MediaModule(AppsModule apps) : ISkillModule
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
    public string Name => "media";

    public static readonly string[] Services = ["youtube_music", "youtube", "spotify", "soundcloud", "deezer", "apple_music", "amazon_music", "tidal"];

    static readonly Dictionary<string, (string label, Func<string, string> searchUrl)> ServiceInfo = new()
    {
        ["youtube_music"] = ("YouTube Music", q => "https://music.youtube.com/search?q=" + Uri.EscapeDataString(q)),
        ["youtube"] = ("YouTube", q => "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(q)),
        ["spotify"] = ("Spotify", q => "https://open.spotify.com/search/" + Uri.EscapeDataString(q)),
        ["soundcloud"] = ("SoundCloud", q => "https://soundcloud.com/search?q=" + Uri.EscapeDataString(q)),
        ["deezer"] = ("Deezer", q => "https://www.deezer.com/search/" + Uri.EscapeDataString(q)),
        ["apple_music"] = ("Apple Music", q => "https://music.apple.com/search?term=" + Uri.EscapeDataString(q)),
        ["amazon_music"] = ("Amazon Music", q => "https://music.amazon.com/search/" + Uri.EscapeDataString(q)),
        ["tidal"] = ("Tidal", q => "https://listen.tidal.com/search?q=" + Uri.EscapeDataString(q)),
    };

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

    static async Task<(bool ok, string output)> Ctl(params string[] args) =>
        Sh.Has("playerctl") ? await Sh.RunAsync("playerctl", args, 4000) : (false, "");

    static async Task<string> Estado() { var (ok, o) = await Ctl("status"); return ok ? o.Trim() : ""; }

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        switch (intent)
        {
            case "MEDIA_PLAY":
                return p.Str("query") is { } q ? await PlayOn(p.Str("app") ?? DefaultService(), q, ct) : await Play(p.Str("app"), ct);
            case "MEDIA_NOW_PLAYING":
                return await NowPlaying();
        }
        if (!Sh.Has("playerctl")) return Outcome.Fail("Para manejar la música falta instalar playerctl.", "unsupported");
        var st = await Estado();
        if (st.Length == 0) return Outcome.Fail("No está sonando nada en la computadora.", "nothing_playing");
        switch (intent)
        {
            case "MEDIA_PAUSE":
                if (st != "Playing") return Outcome.Ok("Ya estaba en pausa.");
                return (await Ctl("pause")).ok ? Outcome.Ok("Listo, pausé la música.") : Outcome.Fail("Esa app no dejó pausar.");
            case "MEDIA_RESUME":
                if (st == "Playing") return Outcome.Ok("Ya está sonando.");
                return (await Ctl("play")).ok ? Outcome.Ok("Listo, sigue la música.") : Outcome.Fail("Esa app no dejó seguir.");
            case "MEDIA_NEXT":
                if (!(await Ctl("next")).ok) return Outcome.Fail("Esa app no deja pasar de canción.");
                return await Changed("Siguiente canción");
            default:
                if (!(await Ctl("previous")).ok) return Outcome.Fail("Esa app no deja volver de canción.");
                return await Changed("Canción anterior");
        }
    }

    static async Task<(string? title, string? artist)> Meta()
    {
        var (ok, o) = await Ctl("metadata", "--format", "{{title}}\t{{artist}}");
        if (!ok) return (null, null);
        var parts = o.TrimEnd('\n').Split('\t');
        return (parts.ElementAtOrDefault(0), parts.ElementAtOrDefault(1));
    }

    static async Task<Outcome> Changed(string what)
    {
        await Task.Delay(900);
        var (t, a) = await Meta();
        var song = Describe(t, a);
        return Outcome.Ok(song != null ? $"{what}: {song}." : $"{what}.", Song(t, a));
    }

    static async Task<Outcome> NowPlaying()
    {
        var st = await Estado();
        if (st.Length == 0) return Outcome.Ok("No está sonando nada en la computadora.", new JsonObject { ["playing"] = false });
        var (t, a) = await Meta();
        var song = Describe(t, a);
        var playing = st == "Playing";
        if (song == null) return Outcome.Ok("No sé qué está sonando.", new JsonObject { ["playing"] = playing });
        var result = Song(t, a);
        result["playing"] = playing;
        return Outcome.Ok(playing ? $"Está sonando {song}." : $"Lo último que sonó fue {song}; está en pausa.", result);
    }

    async Task<Outcome> Play(string? app, CancellationToken ct)
    {
        var st = await Estado();
        if (app == null && st.Length > 0)
        {
            if (st == "Playing") return Outcome.Ok("Ya está sonando música.");
            if ((await Ctl("play")).ok) return Outcome.Ok("Listo, puse la música.");
        }
        // Sin decir qué: uno de tus artistas más escuchados, en modo radio.
        return await PlayOn(app ?? DefaultService(), MusicTaste.Pick() ?? "mix éxitos del momento", ct, radio: true);
    }

    string DefaultService()
    {
        var chosen = NameMatcher.Normalize(AppSettings.Current.MusicApp);
        if (chosen.Contains("spotify")) return "spotify";
        return "youtube_music";
    }

    async Task<Outcome> PlayOn(string service, string query, CancellationToken ct, bool radio = false)
    {
        var info = ServiceInfo.TryGetValue(service, out var i) ? i : ServiceInfo["youtube_music"];
        var done = new JsonObject { ["query"] = query, ["app"] = info.label };
        switch (service)
        {
            case "youtube_music":
            case "youtube":
            {
                var id = await FirstVideo(query, ct);
                var url = id == null ? info.searchUrl(query)
                    : service == "youtube" ? "https://www.youtube.com/watch?v=" + id + (radio ? "&list=RD" + id : "")
                    : "https://music.youtube.com/watch?v=" + id + (radio ? "&list=RDAMVM" + id : "");
                // Si ya había una canción sonando en el navegador, se pausa (si no, sonarían dos).
                if (await Estado() == "Playing") await Ctl("pause");
                AbrirEnVentanaDeApp(url, service == "youtube_music");
                var said = radio ? $"Listo, te pongo música de {query} en {info.label}." : $"Listo, pongo «{query}» en {info.label}.";
                return Outcome.Ok(said, done);
            }
            case "spotify" when apps.MusicApp("spotify") is { } spotify:
            {
                // La app de Spotify abre la búsqueda con su dirección spotify: y se toca reproducir por MPRIS.
                Sh.Open("spotify:search:" + Uri.EscapeDataString(query));
                if (!(await Estado()).Any()) AppsModule.Launch(spotify);
                for (var t = 0; t < 16 && !ct.IsCancellationRequested; t++)
                {
                    await Task.Delay(500, ct);
                    if ((await Sh.RunAsync("playerctl", ["-p", "spotify", "status"])).ok) break;
                }
                await Sh.RunAsync("playerctl", ["-p", "spotify", "open", "spotify:search:" + Uri.EscapeDataString(query)]);
                return Outcome.Ok($"Abrí «{query}» en Spotify.", done);
            }
            default:
                AbrirEnVentanaDeApp(info.searchUrl(query), false);
                return Outcome.Ok($"Te busqué «{query}» en {info.label}.", done);
        }
    }

    /// <summary>
    /// Abre la dirección en una ventana de app de Chrome/Chromium/Brave/Edge (sin pestañas, con tu sesión),
    /// como YouTube Music instalado; si no hay ninguno, en el navegador predeterminado. Con «música a
    /// escondidas», la ventana se minimiza apenas empieza a sonar.
    /// </summary>
    static void AbrirEnVentanaDeApp(string url, bool musica)
    {
        string[] browsers = ["google-chrome", "google-chrome-stable", "chromium", "chromium-browser", "brave-browser", "microsoft-edge", "vivaldi"];
        var b = browsers.FirstOrDefault(Sh.Has);
        var ok = b != null && Sh.Start(b, "--app=" + url);
        if (!ok) Sh.Open(url);
        if (musica && AppSettings.Current.HiddenMusic && Sh.Has("xdotool"))
            _ = Task.Run(async () =>
            {
                for (var t = 0; t < 30; t++)
                {
                    await Task.Delay(500);
                    if (await Estado() != "Playing") continue;
                    var (found, ids) = await Sh.RunAsync("xdotool", ["search", "--name", "YouTube Music"]);
                    if (found) foreach (var w in ids.Split('\n', StringSplitOptions.RemoveEmptyEntries)) await Sh.RunAsync("xdotool", ["windowminimize", w]);
                    return;
                }
            });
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
            var m = ResultVideoId().Match(html);
            if (!m.Success) m = VideoId().Match(html);
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (Exception) { return null; }
    }

    [GeneratedRegex("\"videoId\":\"([A-Za-z0-9_-]{11})\"")]
    private static partial Regex VideoId();

    [GeneratedRegex("\"videoRenderer\":\\{\"videoId\":\"([A-Za-z0-9_-]{11})\"")]
    private static partial Regex ResultVideoId();

    static string? Describe(string? title, string? artist) =>
        string.IsNullOrWhiteSpace(title) ? null : $"«{title}»" + (string.IsNullOrWhiteSpace(artist) ? "" : $" de {artist}");

    static JsonObject Song(string? title, string? artist) => new() { ["title"] = title ?? "", ["artist"] = artist ?? "" };
}
