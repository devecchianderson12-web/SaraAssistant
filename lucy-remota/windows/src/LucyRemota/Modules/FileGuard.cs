using System.Text.RegularExpressions;
using LucyRemota.Core.Commands;

namespace LucyRemota.Modules;

/// <summary>
/// Reglas de seguridad para los archivos (idea tomada de Jarvis, licencia MIT):
/// - Nunca se toca Windows, Archivos de programas, ProgramData, AppData, la raíz de un disco ni la
///   carpeta de datos de Lucy; tampoco carpetas de claves (.ssh, .aws…) ni archivos de claves
///   (.env, .pem, .kdbx…).
/// - Nada de rutas de red, de dispositivo (\\?\) o con flujos alternativos (":" en el nombre).
/// - Se abren sólo documentos, fotos, música, videos y carpetas (nunca programas ni scripts).
/// - Mover, copiar o crear nunca pisa nada y nunca cambia el tipo de archivo.
/// </summary>
static class FileGuard
{
    public sealed class Refused(string message) : Exception(message);

    /// <summary>Nombres que se dicen («descargas», «el escritorio») → carpeta real.</summary>
    public static IReadOnlyDictionary<string, string> Folders { get; } = BuildFolders();

    static Dictionary<string, string> BuildFolders()
    {
        string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var home = F(Environment.SpecialFolder.UserProfile);
        var downloads = KnownDownloads() ?? Path.Combine(home, "Downloads");
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string path, params string[] names) { if (path.Length == 0) return; foreach (var n in names) d[n] = path; }
        Add(F(Environment.SpecialFolder.DesktopDirectory), "escritorio", "area de trabajo", "desktop");
        Add(F(Environment.SpecialFolder.MyDocuments), "documentos", "mis documentos", "documents");
        Add(downloads, "descargas", "downloads");
        Add(F(Environment.SpecialFolder.MyPictures), "imagenes", "fotos", "pictures");
        Add(F(Environment.SpecialFolder.MyMusic), "musica", "music");
        Add(F(Environment.SpecialFolder.MyVideos), "videos", "video");
        Add(home, "usuario", "mi carpeta", "carpeta personal", "inicio");
        var od = Environment.GetEnvironmentVariable("OneDrive");
        if (!string.IsNullOrEmpty(od)) Add(od, "onedrive");
        return d;
    }

    static string? KnownDownloads()
    {
        try
        {
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out var p) == 0)
            {
                var s = System.Runtime.InteropServices.Marshal.PtrToStringUni(p);
                System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p);
                return s;
            }
        }
        catch (Exception) { }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Carpetas personales enteras: no se mueven ni se mandan a la papelera.</summary>
    public static bool IsUserRoot(string full) =>
        Folders.Values.Any(f => Same(f, full)) || Same(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), full);

    static bool Same(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    static string[] ProtectedRoots()
    {
        string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        var list = new List<string>
        {
            F(Environment.SpecialFolder.Windows), F(Environment.SpecialFolder.ProgramFiles), F(Environment.SpecialFolder.ProgramFilesX86),
            F(Environment.SpecialFolder.CommonApplicationData), F(Environment.SpecialFolder.ApplicationData), F(Environment.SpecialFolder.LocalApplicationData),
            Path.Combine(F(Environment.SpecialFolder.UserProfile), "AppData"), Paths.Data,
            Path.GetDirectoryName(Environment.ProcessPath) ?? "",
        };
        foreach (var d in DriveInfo.GetDrives().Select(x => x.Name))
        {
            list.Add(Path.Combine(d, "$Recycle.Bin"));
            list.Add(Path.Combine(d, "System Volume Information"));
            list.Add(Path.Combine(d, "Recovery"));
        }
        return list.Where(x => x.Length > 0).Select(x => Path.TrimEndingDirectorySeparator(x)).ToArray();
    }

    static readonly Lazy<string[]> Protected = new(ProtectedRoots);
    static readonly HashSet<string> SecretDirs = new(StringComparer.OrdinalIgnoreCase) { ".ssh", ".aws", ".gnupg", ".azure", ".kube", ".docker", "LucyRemota-datos" };
    static readonly Regex SecretFile = new(@"^(\.env(\..*)?|.*\.(pem|key|pfx|p12|kdbx|kdb|ppk|asc|gpg|jks|keystore|ovpn)|id_(rsa|dsa|ecdsa|ed25519)(\.pub)?|credentials(\.json)?|wallet\.dat|secrets?\.(json|ya?ml|txt)|.*(password|contraseña|contrasena)s?.*\.(txt|csv|xlsx))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Documentos y medios que se pueden abrir con su programa (nunca .exe, .bat, .ps1, .lnk…).</summary>
    public static readonly HashSet<string> Openable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".log", ".json", ".xml", ".pdf", ".doc", ".docx", ".odt", ".rtf", ".xls", ".xlsx", ".ods", ".ppt", ".pptx", ".odp",
        ".jpg", ".jpeg", ".png", ".gif", ".bmp", ".webp", ".heic", ".tif", ".tiff", ".svg",
        ".mp3", ".wav", ".flac", ".m4a", ".ogg", ".aac", ".wma", ".opus",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".m4v",
        ".zip", ".rar", ".7z", ".epub", ".psd", ".blend", ".obj", ".stl",
    };

    static readonly HashSet<string> Executable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".bat", ".cmd", ".com", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".msi", ".msp", ".scr", ".pif", ".lnk", ".url",
        ".reg", ".hta", ".cpl", ".dll", ".sys", ".jar", ".py", ".pyw", ".sh", ".appref-ms", ".application", ".gadget", ".inf", ".scf",
    };

    public static bool IsExecutable(string path) => Executable.Contains(Path.GetExtension(path));

    /// <summary>
    /// Convierte lo dicho en una ruta completa: «descargas\informe.pdf», «escritorio», «C:\Proyectos».
    /// Lo relativo se toma desde [baseDir] (por defecto, la carpeta del usuario).
    /// </summary>
    public static string Resolve(string said, string? baseDir = null)
    {
        var s = said.Trim().Trim('"', '\'').Trim();
        if (s.Length == 0) throw new Refused("Decime qué carpeta o archivo.");
        if (s.StartsWith(@"\\") || s.StartsWith("//")) throw new Refused("No toco carpetas de red.");
        s = Environment.ExpandEnvironmentVariables(s).Replace('/', '\\');
        var parts = s.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        string full;
        var first = parts.Length > 0 ? NameMatcher.Normalize(parts[0]).Trim() : "";
        first = Regex.Replace(first, @"^(el|la|los|las|mi|mis|en|carpeta( de)?)\s+", "");
        if (Path.IsPathFullyQualified(s)) full = s;
        else if (first.Length > 0 && Folders.TryGetValue(first, out var root)) full = Path.Combine([root, .. parts.Skip(1)]);
        else full = Path.Combine(baseDir ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), s.TrimStart('\\'));
        full = Path.GetFullPath(full);
        CheckSyntax(full);
        return full;
    }

    static void CheckSyntax(string full)
    {
        if (full.StartsWith(@"\\")) throw new Refused("No toco carpetas de red.");
        var rest = full.Length > 2 ? full[2..] : "";
        if (rest.Contains(':')) throw new Refused("Ese nombre no es válido.");
        foreach (var part in full.Split('\\', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            if (part.EndsWith('.') || part.EndsWith(' ')) throw new Refused("Ese nombre no es válido.");
        if (DriveType(full) == System.IO.DriveType.Network) throw new Refused("No toco discos de red.");
    }

    static DriveType DriveType(string full)
    {
        try { return new DriveInfo(Path.GetPathRoot(full) ?? "C:\\").DriveType; }
        catch (Exception) { return System.IO.DriveType.Unknown; }
    }

    /// <summary>Carpeta del sistema, de Lucy, de claves o la raíz de un disco.</summary>
    public static bool IsProtected(string full)
    {
        var p = Path.TrimEndingDirectorySeparator(full);
        if (Path.GetPathRoot(full) is { } root && Same(root, full)) return true;
        foreach (var r in Protected.Value)
            if (Same(r, p) || p.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) return true;
        return p.Split('\\').Any(SecretDirs.Contains);
    }

    public static bool IsSecret(string full) => SecretFile.IsMatch(Path.GetFileName(full));

    /// <summary>Lanza [Refused] si no se puede leer ni abrir.</summary>
    public static void CheckSource(string full)
    {
        if (IsProtected(full)) throw new Refused("Esa carpeta está protegida (sistema o claves): no la toco.");
        if (IsSecret(full)) throw new Refused("Ese archivo guarda claves o contraseñas: por seguridad no lo toco.");
        if (IsLink(full)) throw new Refused("Eso es un acceso directo a otra carpeta: no lo sigo.");
    }

    /// <summary>Lanza [Refused] si no se puede escribir ahí (o si cambiaría el tipo de archivo).</summary>
    public static void CheckDestination(string? source, string dest)
    {
        if (IsProtected(dest) || IsProtected(Path.GetDirectoryName(dest) ?? dest) && !IsUserRoot(Path.GetDirectoryName(dest) ?? ""))
            throw new Refused("Esa carpeta está protegida: ahí no escribo.");
        if (IsSecret(dest)) throw new Refused("Ese nombre es de archivo de claves: no lo uso.");
        if (IsExecutable(dest)) throw new Refused("No creo programas ni scripts.");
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

    /// <summary>Ruta corta para decir: «Documentos\informe.pdf» en vez de C:\Users\…\Documents\informe.pdf.</summary>
    public static string Friendly(string full)
    {
        var best = Folders
            .Where(f => full.StartsWith(Path.TrimEndingDirectorySeparator(f.Value), StringComparison.OrdinalIgnoreCase))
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
            "onedrive" => "OneDrive",
            _ => "tu carpeta",
        };
        var rest = full[Path.TrimEndingDirectorySeparator(best.Value).Length..].TrimStart('\\');
        return rest.Length == 0 ? label : label + "\\" + rest;
    }
}
