using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace LucyRemota.Modules;

/// <summary>
/// Programas que no están en el menú Inicio: los del registro (App Paths, desinstaladores) y los
/// portables (.exe en Escritorio, Descargas, Documentos, Archivos de programa y otros discos).
/// La búsqueda corre en segundo plano y queda guardada en disco: al abrir Lucy ya está lista.
/// </summary>
sealed class ProgramIndex
{
    public sealed record Entry(string Name, string Path, string Kind);

    static readonly string CacheFile = Paths.File("programas.json");
    static readonly TimeSpan RescanEvery = TimeSpan.FromHours(6);

    volatile List<Entry> entries = [];
    int scanning;
    DateTime scannedAt;

    public IReadOnlyList<Entry> Entries => entries;

    public ProgramIndex()
    {
        try
        {
            if (File.Exists(CacheFile))
            {
                entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(CacheFile)) ?? [];
                scannedAt = File.GetLastWriteTimeUtc(CacheFile);
            }
        }
        catch (Exception) { entries = []; }
    }

    /// <summary>Busca de nuevo en segundo plano si hace falta (o si se pide).</summary>
    public void Refresh(bool force = false)
    {
        if (!force && DateTime.UtcNow - scannedAt < RescanEvery && entries.Count > 0) return;
        if (Interlocked.Exchange(ref scanning, 1) == 1) return;
        _ = Task.Run(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var found = Scan();
                entries = found;
                scannedAt = DateTime.UtcNow;
                try { File.WriteAllText(CacheFile, JsonSerializer.Serialize(found)); } catch (Exception) { }
                Log.Write($"Programas: {found.Count} encontrados fuera del menú Inicio en {sw.ElapsedMilliseconds} ms");
            }
            catch (Exception e) { Log.Write("Programas: no pude buscar: " + e.Message); }
            finally { Interlocked.Exchange(ref scanning, 0); }
        });
    }

    /// <summary>Espera (hasta [timeout]) a que termine la primera búsqueda, si todavía no hay nada.</summary>
    public async Task WaitFirstAsync(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (entries.Count == 0 && Volatile.Read(ref scanning) == 1 && DateTime.UtcNow < until) await Task.Delay(100);
    }

    /// <summary>
    /// Búsqueda a fondo de un programa que no está en la lista (un juego suelto en D:\Juegos\Algo v1.2\…):
    /// recorre los discos buscando carpetas o .exe con ese nombre, como máximo [limit]. Lo que encuentra
    /// queda en la lista para la próxima vez.
    /// </summary>
    public List<Entry> DeepFind(string query, TimeSpan limit, CancellationToken ct)
    {
        var words = Core.Commands.NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToArray();
        if (words.Length == 0) return [];
        bool Like(string name)
        {
            var n = Core.Commands.NameMatcher.Normalize(name);
            return words.Any(w => n.Contains(w)) || Core.Commands.ProgramSearch.Score(query, name) >= 300;
        }
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(limit);
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<string> { user };
        foreach (var d in DriveInfo.GetDrives())
        {
            try { if (d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable) roots.Add(d.RootDirectory.FullName); }
            catch (Exception) { }
        }
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));
        roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86));
        var hits = new System.Collections.Concurrent.ConcurrentDictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        void Exes(string dir, bool folderMatched)
        {
            foreach (var exe in SafeFiles(dir, folderMatched ? 2 : 0))
            {
                var file = System.IO.Path.GetFileNameWithoutExtension(exe);
                if (Junk.IsMatch(file) || UnixTools.IsMatch(exe)) continue;
                if (!folderMatched && !Like(file)) continue;
                // El nombre más parecido a lo pedido: el del programa o el de su carpeta sin la versión
                // («Gladio.Mori v1.0.82» → «Gladio Mori»).
                var friendly = FriendlyName(exe);
                var folder = Regex.Replace(System.IO.Path.GetFileName(dir).Replace('.', ' ').Replace('_', ' '), @"\s*[vV]?\d+(\s\d+)*\s*$", "").Trim();
                var name = folder.Length >= 2 && Core.Commands.ProgramSearch.Score(query, folder) > Core.Commands.ProgramSearch.Score(query, friendly) ? folder : friendly;
                hits.TryAdd(exe, new Entry(name, exe, "portable"));
            }
        }
        Parallel.ForEach(roots.Where(r => !string.IsNullOrEmpty(r)).Distinct(StringComparer.OrdinalIgnoreCase), new ParallelOptions { MaxDegreeOfParallelism = 4 }, root =>
        {
            var queue = new Queue<(string dir, int depth)>();
            queue.Enqueue((root, 0));
            var budget = 60_000; // carpetas
            while (queue.Count > 0 && budget-- > 0 && !time.IsCancellationRequested)
            {
                var (dir, depth) = queue.Dequeue();
                string[] dirs;
                try { dirs = Directory.GetDirectories(dir); } catch (Exception) { continue; }
                foreach (var d in dirs)
                {
                    var name = System.IO.Path.GetFileName(d);
                    if (name.StartsWith('.') || name.StartsWith('$') || SkipDirs.Contains(name) || name.Equals("AppData", StringComparison.OrdinalIgnoreCase)) continue;
                    try { if ((File.GetAttributes(d) & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) continue; } catch (Exception) { continue; }
                    if (Like(name)) Exes(d, true);
                    else if (depth < 5) queue.Enqueue((d, depth + 1));
                }
                if (depth > 0) Exes(dir, false);
            }
        });
        var list = hits.Values.ToList();
        if (list.Count > 0)
        {
            var merged = entries.Concat(list).DistinctBy(e => e.Path, StringComparer.OrdinalIgnoreCase).ToList();
            entries = merged;
            try { File.WriteAllText(CacheFile, JsonSerializer.Serialize(merged)); } catch (Exception) { }
        }
        Log.Write($"Programas: búsqueda a fondo de «{query}»: {list.Count} encontrados{(time.IsCancellationRequested ? " (corté por tiempo)" : "")}");
        return list;
    }

    // ------------------------------------------------------------------ búsqueda

    /// <summary>Nombres de .exe que no son «el programa» (instaladores, actualizadores, ayudantes…).</summary>
    static readonly Regex Junk = new(
        @"^(unins\d*|uninst.*|uninstall.*|setup.*|install.*|.*installer.*|update.*|.*updater.*|.*crash.*|.*helper.*|.*report.*|vc_?redist.*|dxsetup|elevat.*|.*service.*|.*_proxy|squirrel|createdump|.*host|.*daemon.*|.*launcherhelper.*|.*broker.*|.*agent.*|.*watchdog.*|.*diag.*|.*debug.*|.*dump.*|.*sandbox.*|.*migrat.*|.*register.*|.*repair.*|.*cleanup.*|.*notification.*|.*elevation.*|.*worker.*|.*plugin.*|.*server.*|.*cli|.*console.*|7za|7zg|crashpad.*|.*tool.*|cmd.*|w9xpopen|python.*w?|pythonw|node|java.*|javaw|.*dotnet.*|pwsh|powershell.*|git|bash|sh|.*sample.*|.*example.*|.*config.*|.*setting.*)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>Herramientas de consola que traen Git, MSYS, Anaconda… (printf, chroot): no son programas para abrir.</summary>
    static readonly Regex UnixTools = new(@"\\(usr|mingw\d*|msys\d*|cygwin\d*|clang\d*|ucrt64|Library\\bin|Scripts|share|libexec|sbin|tools?|tests?|examples?|samples?|demos?|benchmarks?)\\", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "$Recycle.Bin", "System Volume Information", "Recovery", "PerfLogs", "ProgramData", "WindowsApps", "WinSxS",
        "node_modules", ".git", ".svn", "Temp", "tmp", "cache", "Caches", "Code Cache", "GPUCache", "Package Cache", "Installer",
        "Microsoft.NET", "dotnet", "Common Files", "Windows Defender", "Windows NT", "Windows Kits", "Reference Assemblies",
        "Microsoft SDKs", "MSBuild", "IIS", "Uninstall Information", "WindowsPowerShell", "Internet Explorer", "Windows Mail",
        "Windows Media Player", "Windows Photo Viewer", "Windows Sidebar", "Windows Portable Devices", "ModifiableWindowsApps",
        "site-packages", "Lib", "lib", "locales", "resources", "redist", "_CommonRedist", "CommonRedist", "DirectX", "vcredist",
        "Support", "Prerequisites", "x86", "jre", "jdk", "bin64",
    };

    static List<Entry> Scan()
    {
        var found = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        void Add(string path, string kind, string? name = null)
        {
            try
            {
                if (found.ContainsKey(path) || !File.Exists(path)) return;
                var file = System.IO.Path.GetFileNameWithoutExtension(path);
                if (Junk.IsMatch(file) || UnixTools.IsMatch(path)) return;
                found[path] = new Entry(name ?? FriendlyName(path), path, kind);
            }
            catch (Exception) { }
        }

        // 1) Registro: «App Paths» (lo que Windows abre con Win+R) y la lista de programas instalados.
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(root == Registry.CurrentUser ? RegistryHive.CurrentUser : RegistryHive.LocalMachine, view);
                    using (var ap = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"))
                        if (ap != null)
                            foreach (var n in ap.GetSubKeyNames())
                            {
                                using var k = ap.OpenSubKey(n);
                                if (k?.GetValue(null) is string p) Add(Environment.ExpandEnvironmentVariables(p.Trim('"')), "registro");
                            }
                    using var un = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                    if (un != null)
                        foreach (var n in un.GetSubKeyNames())
                        {
                            using var k = un.OpenSubKey(n);
                            if (k?.GetValue("DisplayName") is not string display || k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                            var icon = (k.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"');
                            if (icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) Add(Environment.ExpandEnvironmentVariables(icon), "instalado", Clean(display));
                            else if (k.GetValue("InstallLocation") is string loc && loc.Length > 3 && Directory.Exists(loc))
                                foreach (var exe in SafeFiles(loc, 1).Where(e => Similar(display, e)).Take(1)) Add(exe, "instalado", Clean(display));
                        }
                }
                catch (Exception) { }
            }
        }

        // 2) Juegos de Steam, Epic y GOG (con su nombre de verdad; Steam y Epic los abren ellos mismos).
        foreach (var g in Games())
        {
            if (g.Path.Contains("://", StringComparison.Ordinal)) found.TryAdd(g.Path, g);
            else Add(g.Path, g.Kind, g.Name);
        }

        // 3) Carpetas: programas instalados y portables (con profundidad limitada para que sea rápido).
        var user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var roots = new List<(string dir, int depth, string kind)>
        {
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), 3, "instalado"),
            (Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), 3, "instalado"),
            (System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"), 3, "instalado"),
            (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), 3, "portable"),
            (Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), 2, "portable"),
            (System.IO.Path.Combine(user, "Downloads"), 3, "portable"),
            (Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), 3, "portable"),
            (System.IO.Path.Combine(user, "Apps"), 3, "portable"),
            (System.IO.Path.Combine(user, "Portable"), 3, "portable"),
            (System.IO.Path.Combine(user, "Games"), 3, "portable"),
        };
        var systemDrive = System.IO.Path.GetPathRoot(Environment.SystemDirectory);
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                roots.Add((d.RootDirectory.FullName, string.Equals(d.RootDirectory.FullName, systemDrive, StringComparison.OrdinalIgnoreCase) ? 1 : 4, "portable"));
            }
            catch (Exception) { }
        }
        var done = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (dir, depth, kind) in roots)
        {
            if (string.IsNullOrEmpty(dir) || !done.Add(dir) || !Directory.Exists(dir)) continue;
            foreach (var exe in SafeFiles(dir, depth)) Add(exe, kind);
        }
        return found.Values.ToList();
    }

    /// <summary>Juegos instalados con Steam (todas sus bibliotecas), Epic Games y GOG.</summary>
    static List<Entry> Games()
    {
        var list = new List<Entry>();
        // Steam: cada biblioteca (libraryfolders.vdf) tiene un appmanifest_<id>.acf por juego.
        try
        {
            string? steam = null;
            using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")) steam = (k?.GetValue("SteamPath") as string)?.Replace('/', '\\');
            if (steam != null && Directory.Exists(steam))
            {
                var libs = new List<string> { steam };
                var vdf = System.IO.Path.Combine(steam, "steamapps", "libraryfolders.vdf");
                if (File.Exists(vdf))
                    foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                        libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
                foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    var apps = System.IO.Path.Combine(lib, "steamapps");
                    if (!Directory.Exists(apps)) continue;
                    foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                    {
                        var text = File.ReadAllText(acf);
                        var id = Regex.Match(text, "\"appid\"\\s+\"(\\d+)\"").Groups[1].Value;
                        var name = Regex.Match(text, "\"name\"\\s+\"([^\"]+)\"").Groups[1].Value;
                        if (id.Length == 0 || name.Length == 0 || Regex.IsMatch(name, "(?i)redistributable|steamworks|proton|runtime")) continue;
                        list.Add(new Entry(Clean(name), "steam://rungameid/" + id, "steam"));
                    }
                }
            }
        }
        catch (Exception e) { Log.Write("Programas: no pude leer Steam: " + e.Message); }
        // Epic Games: un .item (JSON) por juego.
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Epic", "EpicGamesLauncher", "Data", "Manifests");
            if (Directory.Exists(dir))
                foreach (var item in Directory.GetFiles(dir, "*.item"))
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(item));
                    var r = doc.RootElement;
                    string S(string n) => r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    var name = S("DisplayName");
                    if (name.Length == 0) continue;
                    var app = S("AppName");
                    if (app.Length > 0) list.Add(new Entry(Clean(name), $"com.epicgames.launcher://apps/{Uri.EscapeDataString(app)}?action=launch&silent=true", "epic"));
                    else if (S("InstallLocation") is { Length: > 0 } loc && S("LaunchExecutable") is { Length: > 0 } exe) list.Add(new Entry(Clean(name), System.IO.Path.Combine(loc, exe), "epic"));
                }
        }
        catch (Exception e) { Log.Write("Programas: no pude leer Epic: " + e.Message); }
        // GOG: en el registro, con la ruta del .exe.
        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var gog = baseKey.OpenSubKey(@"SOFTWARE\GOG.com\Games");
                if (gog == null) continue;
                foreach (var n in gog.GetSubKeyNames())
                {
                    using var k = gog.OpenSubKey(n);
                    if (k?.GetValue("gameName") is string name && k.GetValue("exe") is string exe) list.Add(new Entry(Clean(name), exe, "gog"));
                }
            }
            catch (Exception) { }
        }
        return list;
    }

    /// <summary>Los .exe hasta [depth] carpetas adentro, salteando las del sistema y las de basura.</summary>
    static IEnumerable<string> SafeFiles(string root, int depth)
    {
        var stack = new Stack<(string, int)>();
        stack.Push((root, 0));
        var budget = 40_000; // carpetas como máximo (por si hay un disco enorme)
        while (stack.Count > 0 && budget-- > 0)
        {
            var (dir, level) = stack.Pop();
            string[] files = [], dirs = [];
            try { files = Directory.GetFiles(dir, "*.exe"); } catch (Exception) { }
            foreach (var f in files) yield return f;
            if (level >= depth) continue;
            try { dirs = Directory.GetDirectories(dir); } catch (Exception) { }
            foreach (var d in dirs)
            {
                var name = System.IO.Path.GetFileName(d);
                if (name.StartsWith('.') || name.StartsWith('$') || SkipDirs.Contains(name)) continue;
                try { if ((File.GetAttributes(d) & (FileAttributes.ReparsePoint | FileAttributes.System)) != 0) continue; } catch (Exception) { continue; }
                stack.Push((d, level + 1));
            }
        }
    }

    /// <summary>Nombre para mostrar: la descripción del .exe («OBS Studio») o, si no tiene, el nombre del archivo.</summary>
    static string FriendlyName(string path)
    {
        var file = System.IO.Path.GetFileNameWithoutExtension(path);
        try
        {
            var v = FileVersionInfo.GetVersionInfo(path);
            foreach (var c in new[] { v.FileDescription, v.ProductName })
            {
                var t = Clean(c);
                if (t.Length is >= 2 and <= 50 && !t.Contains("Microsoft® Windows®", StringComparison.Ordinal) && !Regex.IsMatch(t, @"^\d")) return t;
            }
        }
        catch (Exception) { }
        return file;
    }

    static string Clean(string? s) => Regex.Replace((s ?? "").Replace("®", "").Replace("™", ""), @"\s+", " ").Trim();

    static bool Similar(string display, string exe)
    {
        var a = Core.Commands.NameMatcher.Normalize(display).Replace(" ", "");
        var b = Core.Commands.NameMatcher.Normalize(System.IO.Path.GetFileNameWithoutExtension(exe)).Replace(" ", "");
        return b.Length >= 3 && (a.Contains(b) || b.Contains(a));
    }
}
