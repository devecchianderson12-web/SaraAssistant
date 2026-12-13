using System.IO.Compression;
using System.Text;
using System.Xml;

namespace LucyRemota.Modules;

/// <summary>
/// Lee el TEXTO de documentos para que Lucy los resuma (idea de Jarvis, licencia MIT): .txt, .md,
/// .csv, .log, .json, .xml, Word (.docx), Excel (.xlsx), PowerPoint (.pptx) y PDF con texto.
/// Nunca ejecuta nada (ni macros), con límites de tamaño (25 MB, 20 mil letras) y contra «zip bomba».
/// </summary>
static class FileText
{
    public const int MaxChars = 20_000;
    const long MaxBytes = 25L * 1024 * 1024;
    const long ZipMaxBytes = 200L * 1024 * 1024;
    const int ZipMaxEntries = 5_000;
    const int MaxRows = 2_000;
    const int MaxPdfPages = 500;

    public static readonly HashSet<string> Readable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".csv", ".log", ".json", ".xml", ".ini", ".srt", ".html", ".htm", ".docx", ".xlsx", ".pptx", ".pdf",
    };

    public sealed record Read(string Text, string? Note);

    /// <summary>Lee el archivo o lanza [FileGuard.Refused] con una frase simple.</summary>
    public static Read Extract(string path, CancellationToken ct)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (!Readable.Contains(ext)) throw new FileGuard.Refused(ext.Length == 0 ? "Todavía no sé leer archivos sin extensión." : $"Todavía no sé leer archivos {ext}.");
        var info = new FileInfo(path);
        if (info.Length > MaxBytes) throw new FileGuard.Refused("Ese archivo es demasiado grande para leerlo (más de 25 MB).");
        try
        {
            var text = ext switch
            {
                ".docx" => Docx(path),
                ".xlsx" => Xlsx(path, ct),
                ".pptx" => Pptx(path),
                ".pdf" => Pdf(path, ct),
                _ => Plain(path),
            };
            return Cut(text);
        }
        catch (FileGuard.Refused) { throw; }
        catch (OperationCanceledException) { throw new FileGuard.Refused("Ese archivo es muy pesado: no llegué a leerlo a tiempo."); }
        catch (Exception e)
        {
            Log.Write($"No pude leer {path}: {e.GetType().Name}: {e.Message}");
            throw new FileGuard.Refused(
                e is UnauthorizedAccessException ? "No tengo permiso para leer ese archivo."
                : e.GetType().Name.Contains("Encrypt") ? "Ese PDF tiene contraseña: no lo puedo leer."
                : e is IOException ? "Ese archivo está abierto en otro programa o no se puede leer."
                : "No pude leer ese archivo: puede estar dañado.");
        }
    }

    static Read Cut(string text)
    {
        text = text.Replace("\r\n", "\n").Trim();
        if (text.Length <= MaxChars) return new(text, null);
        return new(text[..MaxChars], $"Leí sólo el comienzo ({MaxChars:N0} de {text.Length:N0} letras).");
    }

    static string Plain(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string text;
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) text = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        else if (bytes.Length >= 2 && (bytes[0] == 0xFF && bytes[1] == 0xFE || bytes[0] == 0xFE && bytes[1] == 0xFF)) text = (bytes[0] == 0xFF ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes, 2, bytes.Length - 2);
        else
        {
            try { text = new UTF8Encoding(false, true).GetString(bytes); }
            catch (DecoderFallbackException) { text = Encoding.Latin1.GetString(bytes); }
        }
        if (text.Contains('\0')) throw new FileGuard.Refused("Ese archivo no es de texto: no lo puedo leer.");
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".html" or ".htm") text = System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(text, "<(script|style)[^>]*>.*?</\\1>", " ", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase), "<[^>]+>", " ");
        return text;
    }

    static ZipArchive OpenZip(string path)
    {
        var zip = ZipFile.OpenRead(path);
        if (zip.Entries.Count > ZipMaxEntries || zip.Entries.Sum(e => e.Length) > ZipMaxBytes)
        {
            zip.Dispose();
            throw new FileGuard.Refused("Ese archivo es demasiado grande por dentro para leerlo con seguridad.");
        }
        return zip;
    }

    /// <summary>Texto de un elemento simple sin adelantar el lector (así no se saltea el nodo siguiente).</summary>
    static string Inner(XmlReader r)
    {
        if (r.IsEmptyElement) return "";
        var depth = r.Depth;
        var sb = new StringBuilder();
        while (r.Read() && !(r.NodeType == XmlNodeType.EndElement && r.Depth == depth))
            if (r.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace or XmlNodeType.CDATA) sb.Append(r.Value);
        return sb.ToString();
    }

    static XmlReader Xml(ZipArchiveEntry e) =>
        XmlReader.Create(e.Open(), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true });

    /// <summary>Word: párrafos y tablas en orden (celdas separadas por tabulación).</summary>
    static string Docx(string path)
    {
        using var zip = OpenZip(path);
        var doc = zip.GetEntry("word/document.xml") ?? throw new FileGuard.Refused("No pude leer ese documento de Word: puede estar dañado.");
        var sb = new StringBuilder();
        using var r = Xml(doc);
        var inCell = false;
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.Element)
            {
                switch (r.LocalName)
                {
                    case "t": sb.Append(Inner(r)); break;
                    case "tab": sb.Append('\t'); break;
                    case "br": case "cr": sb.Append('\n'); break;
                    case "tc": inCell = true; break;
                }
            }
            else if (r.NodeType == XmlNodeType.EndElement)
            {
                if (r.LocalName == "p" && !inCell) sb.Append('\n');
                else if (r.LocalName == "p") sb.Append(' ');
                else if (r.LocalName == "tc") { inCell = false; sb.Append('\t'); }
                else if (r.LocalName == "tr") sb.Append('\n');
            }
            if (sb.Length > MaxChars * 2) break;
        }
        return sb.ToString();
    }

    /// <summary>Excel: hoja por hoja, el VALOR de cada celda (nunca la fórmula), columnas con tabulación.</summary>
    static string Xlsx(string path, CancellationToken ct)
    {
        using var zip = OpenZip(path);
        var shared = new List<string>();
        if (zip.GetEntry("xl/sharedStrings.xml") is { } ss)
        {
            using var r = Xml(ss);
            StringBuilder? cur = null;
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "si") cur = new StringBuilder();
                else if (r.NodeType == XmlNodeType.Element && r.LocalName == "t" && cur != null) cur.Append(Inner(r));
                else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "si" && cur != null) { shared.Add(cur.ToString()); cur = null; }
            }
        }
        var names = SheetNames(zip);
        var sb = new StringBuilder();
        var rows = 0;
        var sheets = zip.Entries.Where(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml"))
            .OrderBy(e => int.TryParse(new string(e.Name.Where(char.IsDigit).ToArray()), out var n) ? n : 0).ToList();
        for (var i = 0; i < sheets.Count && rows < MaxRows; i++)
        {
            ct.ThrowIfCancellationRequested();
            sb.Append("[Hoja: ").Append(i < names.Count ? names[i] : $"{i + 1}").Append("]\n");
            using var r = Xml(sheets[i]);
            var cells = new List<string>();
            string? type = null;
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "c") type = r.GetAttribute("t");
                else if (r.NodeType == XmlNodeType.Element && r.LocalName == "v")
                {
                    var v = Inner(r);
                    cells.Add(type == "s" && int.TryParse(v, out var k) && k < shared.Count ? shared[k] : type == "b" ? (v == "1" ? "sí" : "no") : v);
                }
                else if (r.NodeType == XmlNodeType.Element && r.LocalName == "t" && type == "inlineStr") cells.Add(Inner(r));
                else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "row")
                {
                    if (cells.Any(c => c.Length > 0)) { sb.Append(string.Join('\t', cells)).Append('\n'); rows++; }
                    cells.Clear();
                    if (rows >= MaxRows) break;
                }
            }
        }
        return sb.ToString();
    }

    static List<string> SheetNames(ZipArchive zip)
    {
        var list = new List<string>();
        if (zip.GetEntry("xl/workbook.xml") is not { } wb) return list;
        using var r = Xml(wb);
        while (r.Read())
            if (r.NodeType == XmlNodeType.Element && r.LocalName == "sheet") list.Add(r.GetAttribute("name") ?? "");
        return list;
    }

    /// <summary>PowerPoint: el texto de cada diapositiva.</summary>
    static string Pptx(string path)
    {
        using var zip = OpenZip(path);
        var sb = new StringBuilder();
        var slides = zip.Entries.Where(e => e.FullName.StartsWith("ppt/slides/slide", StringComparison.OrdinalIgnoreCase) && e.FullName.EndsWith(".xml"))
            .OrderBy(e => int.TryParse(new string(e.Name.Where(char.IsDigit).ToArray()), out var n) ? n : 0).ToList();
        for (var i = 0; i < slides.Count; i++)
        {
            sb.Append("[Diapositiva ").Append(i + 1).Append("]\n");
            using var r = Xml(slides[i]);
            while (r.Read())
            {
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "t") sb.Append(Inner(r));
                else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "p") sb.Append('\n');
            }
            if (sb.Length > MaxChars * 2) break;
        }
        return sb.ToString();
    }

    /// <summary>PDF con texto (no escaneado), página por página.</summary>
    static string Pdf(string path, CancellationToken ct)
    {
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(path);
        var sb = new StringBuilder();
        var pages = 0;
        foreach (var page in pdf.GetPages())
        {
            ct.ThrowIfCancellationRequested();
            pages++;
            var text = UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor.ContentOrderTextExtractor.GetText(page);
            if (text.Length > 0) sb.Append(text).Append("\n\n");
            if (sb.Length > MaxChars || pages >= MaxPdfPages) break;
        }
        if (pages > 0 && sb.ToString().Count(c => !char.IsWhiteSpace(c)) < 10 * pages)
            throw new FileGuard.Refused("Ese PDF parece una imagen escaneada: sólo puedo leer PDF con texto.");
        return sb.ToString();
    }
}
