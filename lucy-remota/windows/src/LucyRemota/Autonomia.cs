#if !LINUX
using System.Drawing.Imaging;
#endif
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LucyRemota;

/// <summary>
/// Memoria de Lucy: lo que le contaste («acordate que…») y quedó guardado en esta PC
/// (memoria.json, en la carpeta de Lucy Remota). Se le pasa a la IA al conectarse.
/// </summary>
static class Memory
{
    const int Max = 200;
    static readonly object gate = new();
    static string FilePath => Paths.File("memoria.json");

    public static List<string> All()
    {
        lock (gate)
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath)) ?? [] : []; }
            catch (Exception e) when (e is IOException or JsonException) { return []; }
        }
    }

    static void Save(List<string> items)
    {
        try { Paths.WriteSafely(FilePath, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("No pude guardar la memoria: " + e.Message); }
    }

    public static string Remember(string fact)
    {
        fact = fact.Trim();
        if (fact.Length == 0) return "No hay nada para recordar.";
        if (fact.Length > 300) fact = fact[..300];
        lock (gate)
        {
            var items = All();
            if (items.Any(x => string.Equals(x, fact, StringComparison.OrdinalIgnoreCase))) return "Ya lo tenía guardado.";
            items.Add(fact);
            while (items.Count > Max) items.RemoveAt(0);
            Save(items);
        }
        Log.Write("Memoria: guardé «" + fact + "»");
        return "Guardado en la memoria.";
    }

    /// <summary>Borra lo que contenga esas palabras («olvidate del dentista»).</summary>
    public static string Forget(string about)
    {
        var words = Core.Commands.NameMatcher.Normalize(about).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToArray();
        if (words.Length == 0) return "Decime qué olvido.";
        int removed;
        lock (gate)
        {
            var items = All();
            removed = items.RemoveAll(x => { var n = Core.Commands.NameMatcher.Normalize(x); return words.All(n.Contains); });
            if (removed > 0) Save(items);
        }
        return removed == 0 ? "No tenía nada guardado sobre eso." : $"Listo, me olvidé de {removed} cosa(s).";
    }

    public static void Clear() { lock (gate) Save([]); }

    /// <summary>Para la instrucción de la IA.</summary>
    public static string ForPrompt()
    {
        var items = All();
        return items.Count == 0 ? "(todavía nada)" : string.Join("\n", items.Select(x => "- " + x));
    }
}

/// <summary>Un recordatorio o una rutina diaria.</summary>
sealed class Reminder
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..6];
    public string Text { get; set; } = "";
    public DateTime Due { get; set; }
    /// <summary>Se repite todos los días a la misma hora (una rutina: «todos los días a las 8…»).</summary>
    public bool Daily { get; set; }
}

/// <summary>
/// Recordatorios y rutinas («recordame en 20 minutos…», «todos los días a las 8 decime el clima»).
/// Quedan guardados (recordatorios.json); cuando llega la hora, Lucy lo dice sola.
/// </summary>
static class Reminders
{
    static readonly object gate = new();
    static string FilePath => Paths.File("recordatorios.json");

    public static List<Reminder> All()
    {
        lock (gate)
        {
            try { return File.Exists(FilePath) ? JsonSerializer.Deserialize<List<Reminder>>(File.ReadAllText(FilePath)) ?? [] : []; }
            catch (Exception e) when (e is IOException or JsonException) { return []; }
        }
    }

    static void Save(List<Reminder> items)
    {
        try { Paths.WriteSafely(FilePath, JsonSerializer.Serialize(items, new JsonSerializerOptions { WriteIndented = true })); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("No pude guardar los recordatorios: " + e.Message); }
    }

    public static Reminder Add(string text, DateTime due, bool daily)
    {
        var r = new Reminder { Text = text.Trim(), Due = due, Daily = daily };
        lock (gate)
        {
            var items = All();
            items.Add(r);
            Save(items);
        }
        Log.Write($"Recordatorio {r.Id}: «{r.Text}» para {Describe(r)}");
        return r;
    }

    /// <summary>Desde la herramienta de la IA: en X minutos o a una hora («HH:mm»), una vez o todos los días.</summary>
    public static string FromTool(JsonObject? args)
    {
        var text = args?["text"]?.GetValue<string>()?.Trim() ?? "";
        if (text.Length == 0) return "ERROR: falta qué recordar.";
        if (text.Length > 300) text = text[..300];
        var daily = args?["daily"]?.ToJsonString().Trim('"').Equals("true", StringComparison.OrdinalIgnoreCase) == true;
        // El número puede venir como 1, 1.5 o "1" (según quién lo mande).
        var minutes = double.TryParse(args?["in_minutes"]?.ToJsonString().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var m) ? m : 0;
        var at = args?["at_time"]?.GetValue<string>()?.Trim() ?? "";
        DateTime due;
        if (at.Length > 0)
        {
            if (!TimeSpan.TryParseExact(at, ["h\\:mm", "hh\\:mm"], CultureInfo.InvariantCulture, out var t) || t.TotalHours >= 24)
                return "ERROR: la hora tiene que ser HH:mm (por ejemplo 08:30).";
            due = DateTime.Today + t;
            if (due <= DateTime.Now.AddSeconds(30)) due = due.AddDays(1);
        }
        else if (minutes > 0)
        {
            if (minutes > 60 * 24 * 60) return "ERROR: como mucho 60 días.";
            due = DateTime.Now.AddMinutes(minutes);
        }
        else return "ERROR: falta cuándo (in_minutes o at_time).";
        var r = Add(text, due, daily);
        return $"Listo: «{r.Text}» {Describe(r)} (número {r.Id}).";
    }

    public static string Describe(Reminder r) => r.Daily
        ? $"todos los días a las {r.Due:HH:mm}"
        : r.Due.Date == DateTime.Today ? $"hoy a las {r.Due:HH:mm}" : r.Due.Date == DateTime.Today.AddDays(1) ? $"mañana a las {r.Due:HH:mm}" : $"el {r.Due:dd/MM} a las {r.Due:HH:mm}";

    public static string List()
    {
        var items = All().OrderBy(x => x.Due).ToList();
        return items.Count == 0 ? "No hay recordatorios." : string.Join("\n", items.Select(x => $"{x.Id}: «{x.Text}» {Describe(x)}"));
    }

    public static string Cancel(string idOrText)
    {
        var key = idOrText.Trim();
        int removed;
        lock (gate)
        {
            var items = All();
            var n = Core.Commands.NameMatcher.Normalize(key);
            removed = items.RemoveAll(x => x.Id == key || (n.Length > 2 && Core.Commands.NameMatcher.Normalize(x.Text).Contains(n)));
            if (removed > 0) Save(items);
        }
        return removed == 0 ? "No encontré ese recordatorio." : $"Listo, borré {removed}.";
    }

    /// <summary>Los que ya tocan (los diarios pasan al día siguiente; los demás se borran).</summary>
    public static List<Reminder> TakeDue()
    {
        lock (gate)
        {
            var items = All();
            var now = DateTime.Now;
            var due = items.Where(x => x.Due <= now).ToList();
            if (due.Count == 0) return due;
            foreach (var r in due)
            {
                if (r.Daily) { while (r.Due <= now) r.Due = r.Due.AddDays(1); }
                else items.Remove(r);
            }
            Save(items);
            return due;
        }
    }
}

#if !LINUX
/// <summary>Lo que hay en la pantalla, para que Lucy lo vea (JPEG achicado).</summary>
static class ScreenEye
{
    /// <summary>La pantalla de la última captura (las posiciones que manda la IA son sobre ésta).</summary>
    public static Rectangle? LastBounds { get; private set; }

    public static byte[] Capture(int maxWidth = 1600)
    {
        var screen = Screen.FromPoint(Cursor.Position).Bounds;
        LastBounds = screen;
        using var full = new Bitmap(screen.Width, screen.Height);
        using (var g = Graphics.FromImage(full)) g.CopyFromScreen(screen.Location, Point.Empty, screen.Size);
        var scale = Math.Min(1.0, (double)maxWidth / screen.Width);
        using var small = new Bitmap(full, new Size((int)(screen.Width * scale), (int)(screen.Height * scale)));
        using var ms = new MemoryStream();
        var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var p = new EncoderParameters(1);
        p.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 70L);
        small.Save(ms, jpeg, p);
        return ms.ToArray();
    }
}
#endif
