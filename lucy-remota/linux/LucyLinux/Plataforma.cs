using System.Diagnostics;
using System.Text.RegularExpressions;
using LucyRemota.Core.Commands;

namespace LucyRemota.Linux
{
    /// <summary>Correr programas del sistema sin shell (los argumentos van separados: nada se interpreta).</summary>
    static class Sh
    {
        static readonly Dictionary<string, bool> Found = new();

        /// <summary>El programa está instalado (en el PATH).</summary>
        public static bool Has(string exe)
        {
            lock (Found)
            {
                if (Found.TryGetValue(exe, out var ok)) return ok;
                var path = Environment.GetEnvironmentVariable("PATH") ?? "/usr/bin:/bin";
                ok = path.Split(':').Concat(["/usr/sbin", "/sbin", "/usr/local/bin"]).Any(d => d.Length > 0 && File.Exists(Path.Combine(d, exe)));
                Found[exe] = ok;
                return ok;
            }
        }

        public static (bool ok, string output) Run(string exe, params string[] args) => RunAsync(exe, args, 5000).GetAwaiter().GetResult();

        public static async Task<(bool ok, string output)> RunAsync(string exe, IEnumerable<string> args, int timeoutMs = 5000, string? input = null)
        {
            try
            {
                var psi = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input != null };
                foreach (var a in args) psi.ArgumentList.Add(a);
                psi.Environment["LC_ALL"] = "C";
                using var p = Process.Start(psi)!;
                if (input != null) { await p.StandardInput.WriteAsync(input); p.StandardInput.Close(); }
                var outTask = p.StandardOutput.ReadToEndAsync();
                var errTask = p.StandardError.ReadToEndAsync();
                using var cts = new CancellationTokenSource(timeoutMs);
                try { await p.WaitForExitAsync(cts.Token); }
                catch (OperationCanceledException) { try { p.Kill(true); } catch (Exception) { } return (false, "tardó demasiado"); }
                var o = await outTask;
                var e = await errTask;
                return (p.ExitCode == 0, p.ExitCode == 0 ? o : (e.Trim().Length > 0 ? e : o));
            }
            catch (Exception ex) { return (false, ex.Message); }
        }

        /// <summary>Lanza un programa sin esperar (separado de Lucy: si Lucy se cierra, sigue abierto).</summary>
        public static bool Start(string exe, params string[] args)
        {
            try
            {
                var psi = new ProcessStartInfo("setsid") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                if (!Has("setsid")) psi.FileName = exe; else psi.ArgumentList.Add(exe);
                foreach (var a in args) psi.ArgumentList.Add(a);
                var p = Process.Start(psi);
                if (p == null) return false;
                _ = p.StandardOutput.ReadToEndAsync();
                _ = p.StandardError.ReadToEndAsync();
                _ = p.WaitForExitAsync().ContinueWith(_ => p.Dispose());
                return true;
            }
            catch (Exception e) { Log.Write($"No pude abrir {exe}: {e.Message}"); return false; }
        }

        /// <summary>Abre con el programa predeterminado (archivo, carpeta o dirección).</summary>
        public static bool Open(string target)
        {
            foreach (var exe in new[] { "xdg-open", "gio", "exo-open", "gnome-open", "kde-open5" })
                if (Has(exe)) return exe == "gio" ? Start(exe, "open", target) : Start(exe, target);
            Log.Write("No encontré xdg-open para abrir " + target);
            return false;
        }
    }

    /// <summary>Lo que cambia entre distribuciones, en un solo lugar.</summary>
    static class Plataforma
    {
        /// <summary>«Linux (Ubuntu 24.04)», para que Lucy sepa dónde está.</summary>
        public static string NombreSistema { get; } = Nombre();

        static string Nombre()
        {
            try
            {
                foreach (var line in File.ReadLines("/etc/os-release"))
                    if (line.StartsWith("PRETTY_NAME=")) return "Linux (" + line[12..].Trim('"') + ")";
            }
            catch (Exception) { }
            return "Linux";
        }

        /// <summary>Wayland (GNOME/KDE nuevos) o X11: cambia cómo se maneja el mouse y la pantalla.</summary>
        public static bool EsWayland => Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland" || Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") is { Length: > 0 };

        public static string Inicio => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        /// <summary>Dónde buscar archivos: tu carpeta y los discos montados (USB, otras particiones).</summary>
        public static string[] RaicesDeBusqueda()
        {
            var list = new List<string> { Inicio };
            var user = Environment.UserName;
            foreach (var baseDir in new[] { "/media/" + user, "/run/media/" + user, "/mnt", "/media" })
            {
                try
                {
                    if (!Directory.Exists(baseDir)) continue;
                    foreach (var d in Directory.GetDirectories(baseDir))
                        if (!list.Any(x => d.StartsWith(x + "/", StringComparison.Ordinal)) && d != "/media/" + user) list.Add(d);
                }
                catch (Exception) { }
            }
            return list.Distinct().ToArray();
        }

        /// <summary>Búsqueda con el índice del sistema (plocate/mlocate) si está; si no, null (se recorre).</summary>
        public static List<string>? BuscarIndexado(string query, string[] roots, CancellationToken ct)
        {
            if (!Sh.Has("locate")) return null;
            var words = NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).Take(4).ToList();
            if (words.Count == 0) return null;
            var longest = words.OrderByDescending(w => w.Length).First();
            var (ok, output) = Sh.RunAsync("locate", ["-i", "-l", "3000", longest], 4000).GetAwaiter().GetResult();
            if (!ok && output.Length > 0 && !output.Contains('/')) return null;
            var list = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(p => roots.Any(r => p == r || p.StartsWith(r.TrimEnd('/') + "/", StringComparison.Ordinal)))
                .Where(p => !p.Split('/').Any(seg => seg.StartsWith('.')))
                .Take(400).ToList();
            return list.Count == 0 ? null : list;
        }

        /// <summary>Manda a la papelera (como el administrador de archivos). false si no se pudo.</summary>
        public static bool Papelera(string full)
        {
            if (Sh.Has("gio") && Sh.Run("gio", "trash", "--", full).ok) return true;
            if (Sh.Has("trash-put") && Sh.Run("trash-put", "--", full).ok) return true;
            if (Sh.Has("kioclient5") && Sh.Run("kioclient5", "move", full, "trash:/").ok) return true;
            // A mano, según la norma de freedesktop (~/.local/share/Trash).
            try
            {
                var trash = Path.Combine(Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } x ? x : Path.Combine(Inicio, ".local", "share"), "Trash");
                Directory.CreateDirectory(Path.Combine(trash, "files"));
                Directory.CreateDirectory(Path.Combine(trash, "info"));
                var name = Path.GetFileName(full);
                var target = name;
                for (var i = 2; File.Exists(Path.Combine(trash, "files", target)) || Directory.Exists(Path.Combine(trash, "files", target)); i++) target = $"{name}.{i}";
                File.WriteAllText(Path.Combine(trash, "info", target + ".trashinfo"),
                    $"[Trash Info]\nPath={Uri.EscapeDataString(full).Replace("%2F", "/")}\nDeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}\n");
                if (Directory.Exists(full)) Directory.Move(full, Path.Combine(trash, "files", target));
                else File.Move(full, Path.Combine(trash, "files", target));
                return true;
            }
            catch (Exception e) { Log.Write("Papelera: " + e.Message); return false; }
        }

        /// <summary>Artistas que suenan ahora (para aprender tus gustos), por MPRIS.</summary>
        public static async Task<IEnumerable<string>> ArtistasSonandoAsync()
        {
            if (!Sh.Has("playerctl")) return [];
            var (ok, output) = await Sh.RunAsync("playerctl", ["-a", "metadata", "--format", "{{status}}|{{artist}}"], 3000);
            if (!ok) return [];
            return output.Split('\n').Select(l => l.Split('|')).Where(p => p.Length == 2 && p[0] == "Playing" && p[1].Trim().Length > 0).Select(p => p[1].Trim()).ToList();
        }

        /// <summary>Aviso del escritorio (globo de notificación).</summary>
        public static void Notificar(string titulo, string texto)
        {
            if (Sh.Has("notify-send")) Sh.Start("notify-send", "-a", "Lucy Remota", "-i", IconoPath, titulo, texto);
        }

        /// <summary>El ícono de Lucy (lo instala el .deb; si no, se saca de adentro del programa).</summary>
        public static string IconoPath { get; } = Icono();

        static string Icono()
        {
            foreach (var p in new[] { "/opt/lucy-remota/lucy-remota.png", "/usr/share/icons/hicolor/256x256/apps/lucy-remota.png" })
                if (File.Exists(p)) return p;
            try
            {
                var file = Paths.File("lucy-remota.png");
                if (!File.Exists(file))
                {
                    using var s = typeof(Plataforma).Assembly.GetManifestResourceStream("linux/lucy-remota.png");
                    if (s != null) { using var f = File.Create(file); s.CopyTo(f); }
                }
                return file;
            }
            catch (Exception) { return ""; }
        }
    }
}

namespace LucyRemota
{
    using LucyRemota.Linux;

    /// <summary>
    /// Claves guardadas en Linux: no hay DPAPI. Se guardan en tu carpeta de datos, que sólo tu usuario
    /// puede leer (permisos 700/600), como hacen ssh o el navegador sin llavero.
    /// </summary>
    static class KeySeal
    {
        public static byte[] Close(byte[] data) => data;
        public static byte[] Open(byte[] data) => data;
    }

    /// <summary>Iniciar al entrar a la sesión (norma de freedesktop: ~/.config/autostart).</summary>
    static class Autostart
    {
        static string UserFile => Path.Combine(Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } x ? x : Path.Combine(Plataforma.Inicio, ".config"), "autostart", "lucy-remota.desktop");
        const string SystemFile = "/etc/xdg/autostart/lucy-remota.desktop";

        public static bool Enabled
        {
            get
            {
                if (File.Exists(UserFile)) return !File.ReadAllText(UserFile).Contains("Hidden=true");
                return File.Exists(SystemFile);
            }
            set
            {
                Directory.CreateDirectory(Path.GetDirectoryName(UserFile)!);
                var exe = File.Exists("/usr/bin/lucy-remota") ? "lucy-remota" : Environment.ProcessPath ?? "lucy-remota";
                File.WriteAllText(UserFile,
                    "[Desktop Entry]\nType=Application\nName=Lucy Remota\nComment=Asistente de voz\n" +
                    $"Exec={exe} --minimizada\nIcon=lucy-remota\nTerminal=false\nX-GNOME-Autostart-enabled={(value ? "true" : "false")}\n" +
                    (value ? "" : "Hidden=true\n"));
            }
        }
    }
}

namespace LucyRemota.UI
{
    /// <summary>Error para mostrarle a la persona tal cual (sin detalles técnicos).</summary>
    sealed class UserError(string message) : Exception(message);
}

namespace LucyRemota.Modules
{
    using LucyRemota.Linux;

    /// <summary>
    /// Reglas de seguridad de archivos en Linux (las mismas ideas que en Windows):
    /// - Nunca se toca el sistema (/etc, /usr, /bin, /boot, /proc…), la carpeta de datos de Lucy ni
    ///   carpetas de claves (.ssh, .gnupg…) ni archivos de claves (.env, .pem, .kdbx…).
    /// - Se abren sólo documentos, fotos, música, videos y carpetas (nunca programas ni scripts).
    /// - Mover, copiar o crear nunca pisa nada y nunca cambia el tipo de archivo.
    /// </summary>
    static class FileGuard
    {
        public sealed class Refused(string message) : Exception(message);

        public static IReadOnlyDictionary<string, string> Folders { get; } = BuildFolders();

        /// <summary>Las carpetas de XDG (~/.config/user-dirs.dirs) con su nombre en el idioma del sistema.</summary>
        static Dictionary<string, string> BuildFolders()
        {
            var home = Plataforma.Inicio;
            var xdg = new Dictionary<string, string>();
            try
            {
                var file = Path.Combine(home, ".config", "user-dirs.dirs");
                if (File.Exists(file))
                    foreach (Match m in Regex.Matches(File.ReadAllText(file), @"^XDG_(\w+)_DIR=""([^""]*)""", RegexOptions.Multiline))
                        xdg[m.Groups[1].Value] = m.Groups[2].Value.Replace("$HOME", home);
            }
            catch (Exception) { }
            string Dir(string key, params string[] guesses)
            {
                if (xdg.TryGetValue(key, out var p) && p.Length > 0 && p != home) return p;
                foreach (var g in guesses) { var full = Path.Combine(home, g); if (Directory.Exists(full)) return full; }
                return Path.Combine(home, guesses[0]);
            }
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            void Add(string path, params string[] names) { foreach (var n in names) d[n] = path; }
            Add(Dir("DESKTOP", "Escritorio", "Desktop"), "escritorio", "area de trabajo", "desktop");
            Add(Dir("DOCUMENTS", "Documentos", "Documents"), "documentos", "mis documentos", "documents");
            Add(Dir("DOWNLOAD", "Descargas", "Downloads"), "descargas", "downloads");
            Add(Dir("PICTURES", "Imágenes", "Imagenes", "Pictures"), "imagenes", "fotos", "pictures");
            Add(Dir("MUSIC", "Música", "Musica", "Music"), "musica", "music");
            Add(Dir("VIDEOS", "Vídeos", "Videos"), "videos", "video");
            Add(home, "usuario", "mi carpeta", "carpeta personal", "inicio", "home");
            return d;
        }

        public static bool IsUserRoot(string full) => Folders.Values.Any(f => Same(f, full));

        static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

        static readonly string[] SystemRoots =
        [
            "/etc", "/usr", "/bin", "/sbin", "/lib", "/lib32", "/lib64", "/libx32", "/boot", "/proc", "/sys", "/dev", "/run", "/var", "/root",
            "/snap", "/opt", "/srv", "/tmp", "/lost+found",
        ];

        static readonly Lazy<string[]> Protected = new(() => SystemRoots
            .Append(Paths.Data).Append(Path.GetDirectoryName(Environment.ProcessPath) ?? "")
            .Append(Path.Combine(Plataforma.Inicio, ".local", "share", "Trash"))
            .Where(x => x.Length > 0).Select(x => Path.TrimEndingDirectorySeparator(x)).ToArray());

        static readonly HashSet<string> SecretDirs = new(StringComparer.Ordinal) { ".ssh", ".aws", ".gnupg", ".azure", ".kube", ".docker", ".password-store", "keyrings", ".mozilla", ".pki" };
        static readonly Regex SecretFile = new(@"^(\.env(\..*)?|.*\.(pem|key|pfx|p12|kdbx|kdb|ppk|asc|gpg|jks|keystore|ovpn)|id_(rsa|dsa|ecdsa|ed25519)(\.pub)?|credentials(\.json)?|wallet\.dat|secrets?\.(json|ya?ml|txt)|.*(password|contraseña|contrasena)s?.*\.(txt|csv|xlsx)|\.netrc|\.git-credentials)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        public static readonly HashSet<string> Openable = new(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".csv", ".log", ".json", ".xml", ".pdf", ".doc", ".docx", ".odt", ".rtf", ".xls", ".xlsx", ".ods", ".ppt", ".pptx", ".odp",
            ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".svg",
            ".mp3", ".wav", ".flac", ".m4a", ".ogg", ".aac", ".wma", ".opus",
            ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v",
            ".zip", ".rar", ".7z", ".tar", ".gz", ".xz", ".epub", ".psd", ".blend", ".obj", ".stl", "",
        };

        static readonly HashSet<string> Executable = new(StringComparer.OrdinalIgnoreCase)
        {
            ".sh", ".bash", ".zsh", ".run", ".bin", ".appimage", ".desktop", ".py", ".pl", ".rb", ".jar", ".deb", ".rpm", ".so", ".exe", ".bat", ".cmd", ".ps1", ".js", ".msi",
        };

        public static bool IsExecutable(string path)
        {
            if (Executable.Contains(Path.GetExtension(path))) return true;
            try { return File.Exists(path) && (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0; }
            catch (Exception) { return false; }
        }

        /// <summary>«descargas/informe.pdf», «escritorio», «/media/usb/fotos» → ruta completa.</summary>
        public static string Resolve(string said, string? baseDir = null)
        {
            var s = said.Trim().Trim('"', '\'').Trim();
            if (s.Length == 0) throw new Refused("Decime qué carpeta o archivo.");
            if (s.StartsWith("smb:") || s.StartsWith("//") || s.StartsWith(@"\\")) throw new Refused("No toco carpetas de red.");
            s = s.Replace('\\', '/');
            if (s == "~" || s.StartsWith("~/")) s = Plataforma.Inicio + s[1..];
            var parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var first = parts.Length > 0 ? NameMatcher.Normalize(parts[0]).Trim() : "";
            first = Regex.Replace(first, @"^(el|la|los|las|mi|mis|en|carpeta( de)?)\s+", "");
            string full;
            if (s.StartsWith('/')) full = s;
            else if (first.Length > 0 && Folders.TryGetValue(first, out var root)) full = Path.Combine([root, .. parts.Skip(1)]);
            else full = Path.Combine(baseDir ?? Plataforma.Inicio, s);
            full = Path.GetFullPath(full);
            if (full.Contains('\0')) throw new Refused("Ese nombre no es válido.");
            return full;
        }

        public static bool IsProtected(string full)
        {
            var p = Path.TrimEndingDirectorySeparator(full);
            if (p == "/" || p == "/home" || p == "/media" || p == "/mnt") return true;
            var home = Path.TrimEndingDirectorySeparator(Plataforma.Inicio);
            var data = Path.TrimEndingDirectorySeparator(Paths.Data);
            var trash = Path.Combine(home, ".local", "share", "Trash");
            if (p == data || p.StartsWith(data + "/", StringComparison.Ordinal) || p == trash || p.StartsWith(trash + "/", StringComparison.Ordinal)) return true;
            // Tu carpeta personal se usa entera (esté donde esté), salvo las carpetas de claves.
            if (p == home || p.StartsWith(home + "/", StringComparison.Ordinal)) return p[home.Length..].Split('/').Any(SecretDirs.Contains);
            foreach (var r in Protected.Value)
                if (p == r || p.StartsWith(r + "/", StringComparison.Ordinal))
                    // /run/media/<usuario> y /media son discos externos: se pueden usar.
                    return !(p.StartsWith("/run/media/", StringComparison.Ordinal) && p.Split('/').Length > 4);
            // Otra persona de la PC: su carpeta no se toca.
            if (p.StartsWith("/home/", StringComparison.Ordinal) && !p.StartsWith(Plataforma.Inicio + "/", StringComparison.Ordinal) && p != Plataforma.Inicio) return true;
            return p.Split('/').Any(SecretDirs.Contains);
        }

        public static bool IsSecret(string full) => SecretFile.IsMatch(Path.GetFileName(full));

        public static void CheckSource(string full)
        {
            if (IsProtected(full)) throw new Refused("Esa carpeta está protegida (sistema o claves): no la toco.");
            if (IsSecret(full)) throw new Refused("Ese archivo guarda claves o contraseñas: por seguridad no lo toco.");
            if (IsLink(full)) throw new Refused("Eso es un acceso directo a otra carpeta: no lo sigo.");
        }

        public static void CheckDestination(string? source, string dest)
        {
            if (IsProtected(dest) || IsProtected(Path.GetDirectoryName(dest) ?? dest) && !IsUserRoot(Path.GetDirectoryName(dest) ?? ""))
                throw new Refused("Esa carpeta está protegida: ahí no escribo.");
            if (IsSecret(dest)) throw new Refused("Ese nombre es de archivo de claves: no lo uso.");
            if (Executable.Contains(Path.GetExtension(dest))) throw new Refused("No creo programas ni scripts.");
            if (source != null && File.Exists(source) && !SameFamily(Path.GetExtension(source), Path.GetExtension(dest)))
                throw new Refused($"No cambio el tipo del archivo: dejá la extensión {Path.GetExtension(source)}.");
        }

        static readonly string[][] Families =
        [
            [".jpg", ".jpeg", ".jfif"], [".tif", ".tiff"], [".htm", ".html"], [".yml", ".yaml"], [".md", ".markdown"],
        ];

        static bool SameFamily(string a, string b) =>
            string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || Families.Any(f => f.Contains(a.ToLowerInvariant()) && f.Contains(b.ToLowerInvariant()));

        public static bool IsLink(string full)
        {
            try
            {
                var info = new FileInfo(full);
                if (info.Exists) return info.LinkTarget != null;
                var dir = new DirectoryInfo(full);
                return dir.Exists && dir.LinkTarget != null;
            }
            catch (Exception) { return false; }
        }

        /// <summary>Ruta corta para decir: «Documentos/informe.pdf».</summary>
        public static string Friendly(string full)
        {
            var best = Folders.Where(f => f.Key != "home" && (full == f.Value || full.StartsWith(f.Value.TrimEnd('/') + "/", StringComparison.Ordinal)))
                .OrderByDescending(f => f.Value.Length).FirstOrDefault();
            if (best.Value == null) return full;
            var label = best.Key switch
            {
                "escritorio" or "area de trabajo" or "desktop" => "Escritorio",
                "documentos" or "mis documentos" or "documents" => "Documentos",
                "descargas" or "downloads" => "Descargas",
                "imagenes" or "fotos" or "pictures" => "Imágenes",
                "musica" or "music" => "Música",
                "videos" or "video" => "Videos",
                _ => "tu carpeta",
            };
            var rest = full[best.Value.TrimEnd('/').Length..].TrimStart('/');
            return rest.Length == 0 ? label : label + "/" + rest;
        }
    }
}
