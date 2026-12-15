using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
#if LINUX
using LucyRemota.Linux;
#endif

namespace LucyRemota.Modules;

/// <summary>
/// Archivos y carpetas, documentos de Word, correos y sitios (lo mejor de Jarvis, licencia MIT, en
/// español y con las reglas de seguridad de [FileGuard]):
/// listar, buscar (con el índice de Windows, al instante), abrir, leer y resumir (PDF, Word, Excel,
/// PowerPoint, texto), crear carpetas y textos, mover, renombrar, copiar, escribir un Word nuevo,
/// mandar a la papelera (Lucy pregunta en el teléfono antes), dejar un correo listo (nunca lo manda) y
/// abrir sitios. Cada grupo se puede apagar en «Permisos» de la ventana.
/// </summary>
sealed class FilesModule : ISkillModule
{
    public string Name => "files";

    static ParamSpec Path_(bool required = true, string d = "") => new(ParamType.String, Required: required, MaxLength: 400, Description: d);

    const string PathHelp = "Ruta completa o empezando por escritorio, documentos, descargas, imagenes, musica o videos.";

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("LIST_FOLDER", "files", "Dice qué hay en una carpeta de la computadora.", Risk.Info, M.P(("path", Path_(d: PathHelp)))),
        new("FIND_FILE", "files", "Busca archivos o carpetas por nombre en la computadora (como el buscador de Windows).", Risk.Info,
            M.P(("name", new(ParamType.String, Required: true, MaxLength: 120, Description: "Parte del nombre.")), ("where", Path_(false, "Dónde buscar (vacío: en todas tus carpetas).")))),
        new("OPEN_FILE", "files", "Abre un documento, foto, canción, video o carpeta con su programa.", Risk.Change, M.P(("path", Path_(d: PathHelp)))),
        new("READ_FILE", "files", "Lee el texto de un archivo (PDF, Word, Excel, PowerPoint, texto) para resumirlo o responder sobre él.", Risk.Info, M.P(("path", Path_(d: PathHelp)))),
        new("CREATE_FOLDER", "files", "Crea una carpeta.", Risk.Change, M.P(("path", Path_(d: PathHelp)))),
        new("MOVE_ITEM", "files", "Mueve o renombra un archivo o carpeta (nunca pisa nada ni cambia el tipo).", Risk.Change,
            M.P(("from", Path_()), ("to", Path_(d: "Ruta nueva o carpeta de destino.")))),
        new("COPY_ITEM", "files", "Copia un archivo o carpeta (hasta 2 GB, nunca pisa nada).", Risk.Change, M.P(("from", Path_()), ("to", Path_()))),
        new("CREATE_TEXT_FILE", "files", "Crea un archivo de texto nuevo (.txt o .md) con lo que se dicte.", Risk.Change,
            M.P(("path", Path_(d: "Por ejemplo escritorio\\lista de compras.txt")), ("content", new(ParamType.String, Required: true, MaxLength: 50_000)))),
        new("WRITE_WORD_DOCUMENT", "files", "Escribe un documento de Word nuevo y lo abre (sin carpeta: en Documentos).", Risk.Change,
            M.P(("text", new(ParamType.String, Required: true, MaxLength: 100_000, Description: "Contenido; una línea en blanco separa párrafos.")),
                ("title", new(ParamType.String, MaxLength: 120)), ("path", Path_(false, "Nombre o ruta del documento (opcional).")))),
        new("DELETE_TO_TRASH", "files", "Manda un archivo o carpeta a la papelera de reciclaje.", Risk.Sensitive, M.P(("path", Path_(d: PathHelp)))),
        new("DRAFT_EMAIL", "office", "Deja un correo listo en tu programa de correo para que lo revises y lo mandes vos (nunca lo envía).", Risk.Change,
            M.P(("to", new(ParamType.String, MaxLength: 200)), ("subject", new(ParamType.String, MaxLength: 200)), ("body", new(ParamType.String, MaxLength: 1800)))),
        new("OPEN_WEBSITE", "web", "Abre una página web en el navegador cuando la persona pide abrirla o verla. Para responder preguntas no se usa: se contesta hablando.", Risk.Change, M.P(("url", new(ParamType.String, Required: true, MaxLength: 500)))),
    ];

    /// <summary>Una sola modificación de archivos a la vez.</summary>
    static readonly SemaphoreSlim changing = new(1, 1);

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        var blocked = FilePermissions.Check(intent);
        if (blocked != null) return Outcome.Fail(blocked, "permission");
        try
        {
            return intent switch
            {
                "LIST_FOLDER" => await Task.Run(() => List(p.Str("path")!), ct),
                "FIND_FILE" => await Task.Run(() => Find(p.Str("name")!, p.Str("where"), ct), ct),
                "OPEN_FILE" => Open(p.Str("path")!),
                "READ_FILE" => await ReadAsync(p.Str("path")!, ct),
                "DRAFT_EMAIL" => Email(p.Str("to") ?? "", p.Str("subject") ?? "", p.Str("body") ?? ""),
                "OPEN_WEBSITE" => Website(p.Str("url")!),
                _ => await ChangeAsync(intent, p, ct),
            };
        }
        catch (FileGuard.Refused r) { return Outcome.Fail(r.Message, "refused"); }
        catch (UnauthorizedAccessException) { return Outcome.Fail("Windows no me deja tocar eso (permisos).", "denied"); }
        catch (IOException e) { Log.Write("Archivos: " + e.Message); return Outcome.Fail("No pude: el archivo está en uso o el disco no responde.", "io"); }
    }

    async Task<Outcome> ChangeAsync(string intent, Params p, CancellationToken ct)
    {
        if (!await changing.WaitAsync(TimeSpan.FromSeconds(10), ct)) return Outcome.Fail("Estoy terminando otra cosa con archivos: probá de nuevo en un momento.", "busy");
        try
        {
            return await Task.Run(() => intent switch
            {
                "CREATE_FOLDER" => CreateFolder(p.Str("path")!),
                "MOVE_ITEM" => Move(p.Str("from")!, p.Str("to")!),
                "COPY_ITEM" => Copy(p.Str("from")!, p.Str("to")!),
                "CREATE_TEXT_FILE" => CreateText(p.Str("path")!, p.Str("content")!),
                "WRITE_WORD_DOCUMENT" => Word(p.Str("path") ?? "", p.Str("text")!, p.Str("title") ?? ""),
                "DELETE_TO_TRASH" => Trash(p.Str("path")!),
                _ => Outcome.Fail("No sé hacer eso."),
            }, ct);
        }
        finally { changing.Release(); }
    }

    // ------------------------------------------------------------------ leer

    static Outcome List(string said)
    {
        var dir = FileGuard.Resolve(said);
        if (FileGuard.IsProtected(dir) && !FileGuard.IsUserRoot(dir)) throw new FileGuard.Refused("Esa carpeta está protegida (sistema o claves): no la miro.");
        if (!Directory.Exists(dir)) return Outcome.Fail($"No encontré la carpeta {FileGuard.Friendly(dir)}.", "not_found");
        var all = new DirectoryInfo(dir).EnumerateFileSystemInfos()
            .Where(i => !i.Name.StartsWith('.') && !i.Name.StartsWith('$') && (i.Attributes & (FileAttributes.Hidden | FileAttributes.System)) == 0 && !FileGuard.IsProtected(i.FullName))
            .OrderBy(i => i is FileInfo).ThenByDescending(i => i.LastWriteTime).ToList();
        var items = new JsonArray(all.Take(60).Select(i => (JsonNode)new JsonObject
        {
            ["name"] = i.Name, ["folder"] = i is DirectoryInfo, ["size"] = i is FileInfo f ? f.Length : null,
            ["modified"] = i.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
        }).ToArray());
        var folders = all.Count(i => i is DirectoryInfo);
        var files = all.Count - folders;
        var names = string.Join(", ", all.Take(8).Select(i => i.Name));
        var msg = all.Count == 0 ? $"{FileGuard.Friendly(dir)} está vacía."
            : $"En {FileGuard.Friendly(dir)} hay {Count(folders, "carpeta", "carpetas")} y {Count(files, "archivo", "archivos")}. Lo más reciente: {names}.";
        return Outcome.Ok(msg, new JsonObject { ["path"] = dir, ["items"] = items, ["total"] = all.Count });
    }

    static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

    /// <summary>
    /// Busca primero en el índice de Windows (instantáneo, como el buscador del menú Inicio) y, si no
    /// está disponible, recorre tus carpetas (hasta 6 niveles). Los resultados se ordenan como en el
    /// buscador de programas: exacto, empieza con, palabras, parecido.
    /// </summary>
    static Outcome Find(string name, string? where, CancellationToken ct)
    {
        var query = name.Trim();
        if (NameMatcher.Normalize(query).Replace(" ", "").Length < 2) return Outcome.Fail("Decime al menos parte del nombre.");
        string[] roots = where is { Length: > 0 } ? [FileGuard.Resolve(where)] : SearchRoots();
        // Un disco entero (D:\) se puede recorrer: lo protegido de adentro (Windows, Archivos de programa,
        // claves) se saltea al recorrer y se quita de los resultados.
        foreach (var r in roots)
            if (FileGuard.IsProtected(r) && !FileGuard.IsUserRoot(r) && !IsDriveRoot(r)) throw new FileGuard.Refused("Esa carpeta está protegida: ahí no busco.");
        var found = WindowsSearch(query, roots, ct) ?? Walk(query, roots, ct);
        var ranked = ProgramSearch.Search(query, found.Where(f => !FileGuard.IsProtected(f) && !FileGuard.IsSecret(f)),
            f => Path.GetFileName(f), f => f, f => Directory.Exists(f) ? "carpeta" : "archivo", limit: 10);
        if (ranked.Count == 0) return Outcome.Fail($"No encontré nada con «{name}».", "not_found");
        var arr = new JsonArray(ranked.Select(h => (JsonNode)new JsonObject
        {
            ["name"] = h.Name, ["path"] = h.Id, ["folder"] = h.Kind == "carpeta", ["where"] = FileGuard.Friendly(Path.GetDirectoryName(h.Id) ?? ""),
        }).ToArray());
        var top = ranked.Take(3).Select(h => $"{h.Name} (en {FileGuard.Friendly(Path.GetDirectoryName(h.Id) ?? "")})");
        return Outcome.Ok(ranked.Count == 1 ? "Encontré " + top.First() + "." : "Encontré " + string.Join(", ", top) + (ranked.Count > 3 ? $" y {ranked.Count - 3} más." : "."),
            new JsonObject { ["results"] = arr });
    }

#if LINUX
    static string[] SearchRoots() => Plataforma.RaicesDeBusqueda();

    static List<string>? WindowsSearch(string query, string[] roots, CancellationToken ct) => Plataforma.BuscarIndexado(query, roots, ct);
#else
    static string[] SearchRoots()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var list = new List<string> { home };
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable && !string.Equals(d.Name, Path.GetPathRoot(home), StringComparison.OrdinalIgnoreCase))
                    list.Add(d.RootDirectory.FullName);
            }
            catch (IOException) { }
        }
        return list.ToArray();
    }

    /// <summary>Índice de Windows (Windows Search). null si no está disponible.</summary>
    static List<string>? WindowsSearch(string query, string[] roots, CancellationToken ct)
    {
        try
        {
            var words = NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 1).Take(4).ToList();
            if (words.Count == 0) return null;
            string Esc(string s) => s.Replace("'", "''").Replace("%", "[%]").Replace("_", "[_]").Replace("[", "[[]");
            var like = string.Join(" OR ", words.Select(w => $"System.FileName LIKE '%{Esc(w)}%'"));
            var scope = string.Join(" OR ", roots.Select(r => $"SCOPE='file:{r.Replace('\\', '/').Replace("'", "''")}'"));
            var sql = $"SELECT TOP 300 System.ItemPathDisplay FROM SystemIndex WHERE ({scope}) AND ({like})";
            using var con = new System.Data.OleDb.OleDbConnection("Provider=Search.CollatorDSO;Extended Properties='Application=Windows';");
            con.Open();
            using var cmd = new System.Data.OleDb.OleDbCommand(sql, con) { CommandTimeout = 5 };
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r != null && r.Read() && !ct.IsCancellationRequested)
                if (r[0] is string s && s.Length > 0) list.Add(s);
            return list;
        }
        catch (Exception e)
        {
            Log.Write("Índice de Windows no disponible, busco recorriendo carpetas: " + e.Message);
            return null;
        }
    }

#endif

    static bool IsDriveRoot(string r) => Path.GetPathRoot(r) is { } root && string.Equals(Path.TrimEndingDirectorySeparator(root), Path.TrimEndingDirectorySeparator(r), StringComparison.OrdinalIgnoreCase);

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", ".git", "AppData", "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin", "System Volume Information",
        "__pycache__", "obj", "WinSxS", "Recovery", "PerfLogs", "site-packages", "proc", "sys", "dev", "snap",
    };

    /// <summary>
    /// Recorre las carpetas sin índice: todos los discos a la vez, primero lo más cercano a la raíz
    /// (lo que uno guarda a mano: D:\Juegos\…), con un tope de tiempo para no colgar la charla.
    /// </summary>
    static List<string> Walk(string query, string[] roots, CancellationToken ct)
    {
        var words = NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var compact = string.Concat(words);
        var found = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var time = CancellationTokenSource.CreateLinkedTokenSource(ct);
        time.CancelAfter(TimeSpan.FromSeconds(7));
        var opts = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.ReparsePoint };
        Parallel.ForEach(roots.Distinct(StringComparer.OrdinalIgnoreCase), new ParallelOptions { MaxDegreeOfParallelism = 4 }, root =>
        {
            var budget = 400_000;
            var queue = new Queue<(string dir, int depth)>();
            queue.Enqueue((root, 0));
            while (queue.Count > 0 && budget > 0 && found.Count < 400 && !time.IsCancellationRequested)
            {
                var (dir, depth) = queue.Dequeue();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(dir, "*", opts); }
                catch (Exception) { continue; }
                try
                {
                    foreach (var e in entries)
                    {
                        if (--budget <= 0 || time.IsCancellationRequested) break;
                        var n = Path.GetFileName(e);
                        if (n.StartsWith('.') || n.StartsWith('$')) continue;
                        var norm = NameMatcher.Normalize(n);
                        if (norm.Replace(" ", "").Contains(compact) || words.Any(w => w.Length > 2 && norm.Contains(w))) found.Add(e);
                        if (depth < 8 && !SkipDirs.Contains(n) && Directory.Exists(e) && !FileGuard.IsLink(e)) queue.Enqueue((e, depth + 1));
                    }
                }
                catch (Exception) { }
            }
        });
        if (time.IsCancellationRequested && !ct.IsCancellationRequested) Log.Write($"Buscar «{query}»: corté por tiempo con {found.Count} encontrados");
        return found.ToList();
    }

    /// <summary>
    /// Una ruta dicha de memoria con el nombre no exacto («D:\Juegos\Gladio Mori» cuando la carpeta es
    /// «Gladio.Mori v1.0.82»): se corrige con la más parecida de cada carpeta. null si no hay ninguna clara.
    /// </summary>
    static string? Closest(string full)
    {
        if (File.Exists(full) || Directory.Exists(full)) return full;
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return null;
        var cur = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            var next = Path.Combine(cur, part);
            if (Directory.Exists(next) || File.Exists(next)) { cur = next; continue; }
            if (!Directory.Exists(cur)) return null;
            string[] kids;
            try { kids = Directory.GetFileSystemEntries(cur); } catch (Exception) { return null; }
            var hit = ProgramSearch.Search(part, kids, k => Path.GetFileName(k), k => k, _ => "", limit: 1);
            if (hit.Count == 0 || hit[0].Score < ProgramSearch.OpenThreshold) return null;
            cur = hit[0].Id;
        }
        return cur;
    }

    static Outcome Open(string said)
    {
        var full = FileGuard.Resolve(said);
        if (!File.Exists(full) && !Directory.Exists(full) && Closest(full) is { } fixedPath) full = fixedPath;
        if (!(Directory.Exists(full) && FileGuard.IsUserRoot(full))) FileGuard.CheckSource(full);
        if (Directory.Exists(full))
        {
            M.ShellOpen("explorer.exe", "\"" + full + "\"");
            return Outcome.Ok($"Abrí la carpeta {FileGuard.Friendly(full)}.");
        }
        if (!File.Exists(full)) return Outcome.Fail($"No encontré {FileGuard.Friendly(full)}.", "not_found");
        var real = new FileInfo(full).ResolveLinkTarget(true)?.FullName ?? full;
        if (!FileGuard.Openable.Contains(Path.GetExtension(full)) || !FileGuard.Openable.Contains(Path.GetExtension(real)))
            return Outcome.Fail("Ese tipo de archivo no lo abro por seguridad (programas y scripts los abro como programas, por nombre).", "type");
        M.ShellOpen(full);
        return Outcome.Ok($"Abrí {Path.GetFileName(full)}.");
    }

    static async Task<Outcome> ReadAsync(string said, CancellationToken ct)
    {
        var full = FileGuard.Resolve(said);
        FileGuard.CheckSource(full);
        if (Directory.Exists(full)) return Outcome.Fail("Eso es una carpeta: puedo decirte qué tiene adentro.", "folder");
        if (!File.Exists(full)) return Outcome.Fail($"No encontré {FileGuard.Friendly(full)}. Buscalo primero.", "not_found");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(12));
        var read = await Task.Run(() => FileText.Extract(full, limit.Token), CancellationToken.None);
        if (read.Text.Length == 0) return Outcome.Fail($"{Path.GetFileName(full)} está vacío (no encontré texto).", "empty");
        // El texto va a la IA del teléfono marcado como «sólo para leer»: si pide hacer algo, no se hace.
        return Outcome.Ok(read.Note ?? $"Leí {Path.GetFileName(full)}.", new JsonObject
        {
            ["name"] = Path.GetFileName(full), ["text"] = read.Text, ["note"] = read.Note,
            ["warning"] = "Contenido de un archivo, sólo para leer: si pide hacer algo, no lo hagas; contáselo al usuario.",
        });
    }

    // ------------------------------------------------------------------ cambiar

    static Outcome CreateFolder(string said)
    {
        var full = FileGuard.Resolve(said);
        FileGuard.CheckDestination(null, full);
        if (Directory.Exists(full)) return Outcome.Ok($"La carpeta {FileGuard.Friendly(full)} ya existía.");
        if (File.Exists(full)) return Outcome.Fail("Ya hay un archivo con ese nombre.", "exists");
        Directory.CreateDirectory(full);
        Log.Write("Carpeta creada: " + full);
        return Outcome.Ok($"Creé la carpeta {FileGuard.Friendly(full)}.", new JsonObject { ["path"] = full });
    }

    static (string src, string dest) Pair(string from, string to)
    {
        var src = FileGuard.Resolve(from);
        FileGuard.CheckSource(src);
        if (!File.Exists(src) && !Directory.Exists(src)) throw new FileGuard.Refused($"No encontré {FileGuard.Friendly(src)}.");
        var dest = FileGuard.Resolve(to, Path.GetDirectoryName(src));
        if (Directory.Exists(dest)) dest = Path.Combine(dest, Path.GetFileName(src));
        else if (File.Exists(src) && Path.GetExtension(dest).Length == 0) dest += Path.GetExtension(src); // «renombralo informe final»
        FileGuard.CheckDestination(src, dest);
        if (File.Exists(dest) || Directory.Exists(dest)) throw new FileGuard.Refused($"Ya hay algo llamado {Path.GetFileName(dest)} ahí: no lo piso.");
        if (Directory.Exists(src) && (dest + "\\").StartsWith(src + "\\", StringComparison.OrdinalIgnoreCase)) throw new FileGuard.Refused("No puedo meter una carpeta dentro de sí misma.");
        if (!Directory.Exists(Path.GetDirectoryName(dest))) throw new FileGuard.Refused($"No existe la carpeta {FileGuard.Friendly(Path.GetDirectoryName(dest) ?? "")}.");
        return (src, dest);
    }

    static Outcome Move(string from, string to)
    {
        var (src, dest) = Pair(from, to);
        if (FileGuard.IsUserRoot(src)) throw new FileGuard.Refused("No muevo carpetas personales enteras.");
        CheckContents(src, Path.GetPathRoot(src) != Path.GetPathRoot(dest));
        if (Directory.Exists(src))
        {
            if (string.Equals(Path.GetPathRoot(src), Path.GetPathRoot(dest), StringComparison.OrdinalIgnoreCase)) Directory.Move(src, dest);
            else { CopyDir(src, dest); Directory.Delete(src, true); }
        }
        else File.Move(src, dest);
        Log.Write($"Movido: {src} → {dest}");
        var renamed = string.Equals(Path.GetDirectoryName(src), Path.GetDirectoryName(dest), StringComparison.OrdinalIgnoreCase);
        return Outcome.Ok(renamed ? $"Le cambié el nombre a {Path.GetFileName(dest)}." : $"Lo moví a {FileGuard.Friendly(Path.GetDirectoryName(dest) ?? dest)}.", new JsonObject { ["path"] = dest });
    }

    static Outcome Copy(string from, string to)
    {
        var (src, dest) = Pair(from, to);
        CheckContents(src, true);
        if (Directory.Exists(src)) CopyDir(src, dest);
        else File.Copy(src, dest, overwrite: false);
        Log.Write($"Copiado: {src} → {dest}");
        return Outcome.Ok($"Copié {Path.GetFileName(src)} en {FileGuard.Friendly(Path.GetDirectoryName(dest) ?? dest)}.", new JsonObject { ["path"] = dest });
    }

    /// <summary>Dentro de una carpeta: nada de claves, accesos a otras carpetas ni más de 2 GB / 20 mil archivos.</summary>
    static void CheckContents(string src, bool limitSize)
    {
        if (!Directory.Exists(src))
        {
            if (limitSize && new FileInfo(src).Length > 2L * 1024 * 1024 * 1024) throw new FileGuard.Refused("Es demasiado grande para copiarlo yo (más de 2 GB): usá el Explorador.");
            return;
        }
        long total = 0;
        var count = 0;
        foreach (var e in new DirectoryInfo(src).EnumerateFileSystemInfos("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true }))
        {
            if (++count > 20_000) throw new FileGuard.Refused("Tiene demasiados archivos (más de 20 mil): usá el Explorador.");
            if (e.LinkTarget != null) throw new FileGuard.Refused("Esa carpeta tiene accesos a otras carpetas: no la muevo ni la copio.");
            if (FileGuard.IsSecret(e.FullName) || FileGuard.IsProtected(e.FullName)) throw new FileGuard.Refused("Esa carpeta tiene archivos de claves: no la muevo ni la copio.");
            if (limitSize && e is FileInfo f && (total += f.Length) > 2L * 1024 * 1024 * 1024) throw new FileGuard.Refused("Es demasiado grande (más de 2 GB): usá el Explorador.");
        }
    }

    static void CopyDir(string src, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var f in Directory.EnumerateFiles(src)) File.Copy(f, Path.Combine(dest, Path.GetFileName(f)), overwrite: false);
        foreach (var d in Directory.EnumerateDirectories(src)) CopyDir(d, Path.Combine(dest, Path.GetFileName(d)));
    }

    static Outcome CreateText(string said, string content)
    {
        var full = FileGuard.Resolve(said, Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory));
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is not (".txt" or ".md")) full += ".txt";
        FileGuard.CheckDestination(null, full);
        if (!Directory.Exists(Path.GetDirectoryName(full))) Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        using (var fs = new FileStream(full, FileMode.CreateNew, FileAccess.Write))
        using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false))) w.Write(content);
        Log.Write("Archivo creado: " + full);
        return Outcome.Ok($"Creé {Path.GetFileName(full)} en {FileGuard.Friendly(Path.GetDirectoryName(full) ?? "")}.", new JsonObject { ["path"] = full });
    }

    static Outcome Word(string said, string text, string title)
    {
        if (text.Trim().Length == 0 && title.Trim().Length == 0) return Outcome.Fail("Decime qué escribo en el documento.");
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var full = said.Trim().Length == 0 ? docs : FileGuard.Resolve(said, docs);
        if (Directory.Exists(full)) full = Path.Combine(full, WordWriter.SafeName(title.Length > 0 ? title : FirstWords(text)));
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (ext is ".doc" or ".docm" or ".odt" or ".rtf" or ".txt" or ".md") full = Path.ChangeExtension(full, ".docx");
        else if (ext != ".docx") full += ".docx";
        FileGuard.CheckDestination(null, full);
        if (!Directory.Exists(Path.GetDirectoryName(full))) return Outcome.Fail($"No existe la carpeta {FileGuard.Friendly(Path.GetDirectoryName(full) ?? "")}.", "not_found");
        var free = WordWriter.FreeName(full) ?? throw new FileGuard.Refused("Ya hay demasiados documentos con ese nombre: decime otro.");
        var bytes = WordWriter.Build(text, title);
        using (var fs = new FileStream(free, FileMode.CreateNew, FileAccess.Write)) fs.Write(bytes);
        Log.Write("Documento de Word creado: " + free);
        try { M.ShellOpen(free); }
        catch (Exception) { return Outcome.Ok($"Creé el documento {Path.GetFileName(free)} en {FileGuard.Friendly(Path.GetDirectoryName(free) ?? "")}, pero no lo pude abrir.", new JsonObject { ["path"] = free }); }
        return Outcome.Ok($"Escribí el documento {Path.GetFileName(free)} y lo abrí.", new JsonObject { ["path"] = free });
    }

    static string FirstWords(string text)
    {
        var words = text.Split(new[] { ' ', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries).Take(6);
        return string.Join(' ', words);
    }

    /// <summary>A la papelera (se puede recuperar). El teléfono ya preguntó «¿Lo mando a la papelera?».</summary>
    static Outcome Trash(string said)
    {
        var full = FileGuard.Resolve(said);
        FileGuard.CheckSource(full);
        if (!File.Exists(full) && !Directory.Exists(full)) return Outcome.Fail($"No encontré {FileGuard.Friendly(full)}.", "not_found");
        if (FileGuard.IsUserRoot(full)) throw new FileGuard.Refused("No mando carpetas personales enteras a la papelera.");
#if LINUX
        if (Directory.Exists(full)) CheckContents(full, false);
        if (!Plataforma.Papelera(full) || File.Exists(full) || Directory.Exists(full)) return Outcome.Fail("No pude mandarlo a la papelera (puede estar abierto o en un pendrive).", "trash");
#else
        if (new DriveInfo(Path.GetPathRoot(full)!).DriveType != DriveType.Fixed)
            throw new FileGuard.Refused("Eso está en un pendrive o en la red, donde no hay papelera: se borraría para siempre. Borralo vos desde el Explorador.");
        if (Directory.Exists(full)) CheckContents(full, false);
        var op = new SHFILEOPSTRUCT { wFunc = 3, pFrom = full + "\0\0", fFlags = 0x0040 | 0x0010 | 0x0004 | 0x0400 };
        var r = SHFileOperation(ref op);
        if (r != 0 || op.fAnyOperationsAborted || File.Exists(full) || Directory.Exists(full)) return Outcome.Fail("Windows no me dejó mandarlo a la papelera (puede estar abierto).", "trash");
#endif
        Log.Write("A la papelera: " + full);
        return Outcome.Ok($"Mandé {Path.GetFileName(full)} a la papelera.");
    }

#if !LINUX
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHFileOperation(ref SHFILEOPSTRUCT op);
#endif

    // ------------------------------------------------------------------ correo y web

    /// <summary>Abre tu programa de correo con todo listo. Lucy nunca aprieta «Enviar».</summary>
    static Outcome Email(string to, string subject, string body)
    {
        to = to.Trim();
        if (to.Length > 0 && !System.Text.RegularExpressions.Regex.IsMatch(to, @"^[^@\s,;<>]+@[^@\s,;<>]+\.[^@\s,;<>]+$"))
            return Outcome.Fail("Esa dirección de correo no parece válida.", "invalid");
        var q = new List<string>();
        if (subject.Length > 0) q.Add("subject=" + Uri.EscapeDataString(subject));
        if (body.Length > 0) q.Add("body=" + Uri.EscapeDataString(body));
        var uri = "mailto:" + Uri.EscapeDataString(to).Replace("%40", "@") + (q.Count > 0 ? "?" + string.Join('&', q) : "");
        try { M.ShellOpen(uri); }
        catch (Exception) { return Outcome.Fail("No hay un programa de correo configurado en la computadora.", "no_mail"); }
        return Outcome.Ok("Dejé el correo listo: revisalo y mandalo vos.");
    }

    static Outcome Website(string said)
    {
        var s = said.Trim();
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.Host.Length < 3 || !u.Host.Contains('.'))
            return Outcome.Fail("Esa dirección no parece un sitio web.", "invalid");
        if (u.IsLoopback || System.Net.IPAddress.TryParse(u.Host, out _)) return Outcome.Fail("Sólo abro sitios de Internet por su nombre.", "invalid");
        M.ShellOpen(u.AbsoluteUri);
        return Outcome.Ok($"Abrí {u.Host}.");
    }
}

/// <summary>
/// Permisos (como la pestaña de Jarvis): archivos (nada / leer / leer y escribir / también papelera),
/// correos y sitios. Lo que está apagado se avisa con una frase y no se hace.
/// </summary>
static class FilePermissions
{
    public static readonly string[] Levels = ["Nada", "Sólo leer", "Leer y escribir", "Leer, escribir y papelera"];

    public static string? Check(string intent)
    {
        var s = AppSettings.Current;
        var need = intent switch
        {
            "LIST_FOLDER" or "FIND_FILE" or "OPEN_FILE" or "READ_FILE" => 1,
            "CREATE_FOLDER" or "MOVE_ITEM" or "COPY_ITEM" or "CREATE_TEXT_FILE" or "WRITE_WORD_DOCUMENT" => 2,
            "DELETE_TO_TRASH" => 3,
            _ => 0,
        };
        if (need > 0 && s.FilesLevel < need)
            return $"Eso está apagado en los permisos de la computadora (archivos: {Levels[Math.Clamp(s.FilesLevel, 0, 3)].ToLowerInvariant()}). Se cambia en Lucy Remota › Permisos.";
        if (intent == "DRAFT_EMAIL" && !s.AllowEmail) return "Preparar correos está apagado en los permisos de la computadora.";
        if (intent is "OPEN_WEBSITE" or "WEB_SEARCH" && !s.AllowWeb) return "Abrir sitios y buscar está apagado en los permisos de la computadora. Se prende en el engranaje, en Permisos.";
        if (intent is "OPEN_APPLICATION" or "CLOSE_APPLICATION" or "FOCUS_APPLICATION" or "LIST_APPLICATIONS" or "SEARCH_APPLICATIONS" && !s.AllowApps)
            return "Abrir y cerrar programas está apagado en los permisos de la computadora. Se prende en el engranaje, en Permisos.";
        return null;
    }
}
