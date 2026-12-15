using System.Text.Json;
using System.Text.RegularExpressions;
#if !LINUX
using Windows.Media.Control;
#endif
#if LINUX
using LucyRemota.Linux;
#endif

namespace LucyRemota.Modules;

/// <summary>
/// Gustos musicales aprendidos solos en esta PC: cuánto suena cada artista (en cualquier app: YouTube
/// Music, Spotify, el navegador…) y lo que le pedís a Lucy. Lo viejo pesa menos (se olvida a la mitad
/// cada 30 días). Con «poné música» sin decir qué, Lucy elige al azar entre tus más escuchados (más
/// seguido los que más escuchás) y nunca repite el de la vez anterior. Sólo guarda artistas y minutos
/// en «gustos.json».
/// </summary>
static partial class MusicTaste
{
    sealed class Entry
    {
        public string Name { get; set; } = "";
        public double Seconds { get; set; }
        public long At { get; set; }
    }

    const double HalfLifeMs = 30.0 * 24 * 3600 * 1000;
    const int PollSeconds = 30;
    static readonly object Gate = new();
    static readonly Dictionary<string, Entry> Artists = Load();
    static string lastPick = "";
    static System.Threading.Timer? timer;

    static string FilePath => Paths.File("gustos.json");

    static readonly HashSet<string> NotArtists = new(StringComparer.OrdinalIgnoreCase)
    {
        "unknown", "desconocido", "<unknown>", "various artists", "varios artistas", "youtube", "youtube music", "spotify", "google chrome", "microsoft edge",
    };

    /// <summary>Empieza a escuchar qué suena en Windows (cada 30 s suma al artista que esté sonando).</summary>
    public static void Start() => timer ??= new System.Threading.Timer(_ => _ = Poll(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(PollSeconds));

    static async Task Poll()
    {
#if LINUX
        try
        {
            foreach (var artist in await Plataforma.ArtistasSonandoAsync()) Record(artist, PollSeconds);
        }
#else
        try
        {
            var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            foreach (var s in manager.GetSessions())
            {
                if (s.GetPlaybackInfo().PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
                var props = await s.TryGetMediaPropertiesAsync();
                if (props == null || string.IsNullOrWhiteSpace(props.Title)) continue;
                Record(props.Artist, PollSeconds);
            }
        }
#endif
        catch (Exception e) { Log.Write("Gustos musicales: " + e.Message); }
    }




    public static void Record(string? artist, double seconds)
    {
        var name = Clean(artist);
        if (name == null) return;
        lock (Gate)
        {
            var now = Now;
            var key = name.ToLowerInvariant();
            if (!Artists.TryGetValue(key, out var e)) Artists[key] = e = new Entry { Name = name, At = now };
            e.Seconds = Decayed(e, now) + seconds;
            e.At = now;
            if (Artists.Count > 200) Artists.Remove(Artists.MinBy(x => Decayed(x.Value, now)).Key);
            Save();
        }
    }

    /// <summary>
    /// Qué poner cuando no se dijo qué: un artista de tus más escuchados, al azar pesado por cuánto lo
    /// escuchás y distinto del de la última vez. null si todavía no aprendió nada.
    /// </summary>
    public static string? Pick()
    {
        lock (Gate)
        {
            var now = Now;
            var top = Artists.Values.Select(e => (e.Name, w: Decayed(e, now)))
                .Where(x => x.w >= 120).OrderByDescending(x => x.w).Take(8).ToList();
            if (top.Count > 1) top.RemoveAll(x => x.Name.Equals(lastPick, StringComparison.OrdinalIgnoreCase));
            if (top.Count == 0) return null;
            // Raíz del peso: los favoritos salen más, pero los demás también aparecen.
            var weights = top.Select(x => Math.Sqrt(x.w)).ToArray();
            var r = Random.Shared.NextDouble() * weights.Sum();
            for (var i = 0; i < top.Count; i++)
            {
                r -= weights[i];
                if (r <= 0) return lastPick = top[i].Name;
            }
            return lastPick = top[^1].Name;
        }
    }

    /// <summary>«Arjona - Topic» → «Arjona»; «Bizarrap, Quevedo» → «Bizarrap».</summary>
    static string? Clean(string? raw)
    {
        var name = TopicSuffix().Replace(raw ?? "", "");
        name = Separators().Split(name)[0].Trim();
        if (name.Length < 2 || NotArtists.Contains(name)) return null;
        return name;
    }

    [GeneratedRegex(@"\s*(-\s*Topic|VEVO)$", RegexOptions.IgnoreCase)]
    private static partial Regex TopicSuffix();

    [GeneratedRegex(@"\s*(?:,|&|\bfeat\.?|\bft\.?|\bx\b)\s*", RegexOptions.IgnoreCase)]
    private static partial Regex Separators();

    static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    static double Decayed(Entry e, long now) => e.Seconds * Math.Pow(0.5, Math.Max(0, now - e.At) / HalfLifeMs);

    static Dictionary<string, Entry> Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                var list = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(FilePath)) ?? [];
                return list.Where(e => e.Name.Length > 0).ToDictionary(e => e.Name.ToLowerInvariant(), e => e);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { Log.Write("Gustos ilegibles: " + e.Message); }
        return [];
    }

    static void Save()
    {
        try { Paths.WriteSafely(FilePath, JsonSerializer.Serialize(Artists.Values.ToList())); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Write("No pude guardar los gustos: " + e.Message); }
    }
}
