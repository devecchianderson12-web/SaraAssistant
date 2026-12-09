using System.Net.Http;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LucyRemota.Core.Commands;
using Windows.Media.Control;

namespace LucyRemota.Modules;

/// <summary>
/// Música y videos: controla lo que esté sonando en Windows (Spotify, el navegador, Media Player…)
/// con los controles multimedia del sistema, y busca canciones (YouTube o Spotify).
/// </summary>
sealed partial class MediaModule(AppsModule apps) : ISkillModule
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };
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

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        var manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var session = manager.GetCurrentSession();
        if (await Hidden(intent, p, manager, ct) is { } done) return done;
        switch (intent)
        {
            case "MEDIA_PLAY":
                return p.Str("query") is { } q ? await Search(q, p.Str("app"), ct) : await Play(manager, session, p.Str("app"), ct);
            case "MEDIA_NOW_PLAYING":
                return await NowPlaying(session);
        }
        if (session == null) return Outcome.Fail("No está sonando nada en la computadora.", "nothing_playing");
        var info = session.GetPlaybackInfo();
        var playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        switch (intent)
        {
            case "MEDIA_PAUSE":
                if (!playing) return Outcome.Ok("Ya estaba en pausa.");
                return await session.TryPauseAsync() ? Outcome.Ok("Listo, pausé la música.") : Outcome.Fail("Esa app no dejó pausar.");
            case "MEDIA_RESUME":
                if (playing) return Outcome.Ok("Ya está sonando.");
                return await session.TryPlayAsync() ? Outcome.Ok("Listo, sigue la música.") : Outcome.Fail("Esa app no dejó seguir.");
            case "MEDIA_NEXT":
                if (!await session.TrySkipNextAsync()) return Outcome.Fail("Esa app no deja pasar de canción.");
                return await Changed(session, "Siguiente canción");
            default:
                if (!await session.TrySkipPreviousAsync()) return Outcome.Fail("Esa app no deja volver de canción.");
                return await Changed(session, "Canción anterior");
        }
    }

    /// <summary>
    /// Órdenes para la música a escondidas (si hay un reproductor oculto y no suena otra cosa):
    /// pausar, seguir, pasar, volver y qué suena. null = las maneja Windows como siempre.
    /// </summary>
    static async Task<Outcome?> Hidden(string intent, Params p, GlobalSystemMediaTransportControlsSessionManager manager, CancellationToken ct)
    {
        if (!HiddenMusic.Running || intent == "MEDIA_PLAY" && p.Str("query") != null) return null;
        if (await HiddenMusic.StateAsync(ct) is not { } st) return null;
        // Si suena otra cosa (y lo oculto está en pausa), se usa lo que suena.
        if (!st.playing && OtherPlaying(manager)) return null;
        var song = Describe(st.title, st.artist);
        switch (intent)
        {
            case "MEDIA_PAUSE":
                if (!st.playing) return Outcome.Ok("Ya estaba en pausa.");
                return await HiddenMusic.PauseAsync(ct) ? Outcome.Ok("Listo, pausé la música.") : null;
            case "MEDIA_PLAY" when p.Str("app") == null:
            case "MEDIA_RESUME":
                if (st.playing) return Outcome.Ok("Ya está sonando.");
                return await HiddenMusic.ResumeAsync(ct) ? Outcome.Ok("Listo, sigue la música.") : null;
            case "MEDIA_NEXT":
            case "MEDIA_PREVIOUS":
                var next = intent == "MEDIA_NEXT";
                if (!await (next ? HiddenMusic.NextAsync(ct) : HiddenMusic.PreviousAsync(ct))) return null;
                await Task.Delay(1500, ct);
                var now = await HiddenMusic.StateAsync(ct);
                var what = next ? "Siguiente canción" : "Canción anterior";
                var d = Describe(now?.title, now?.artist);
                return Outcome.Ok(d != null ? $"{what}: {d}." : $"{what}.", Song(now?.title, now?.artist));
            case "MEDIA_NOW_PLAYING":
                if (song == null) return Outcome.Ok("No sé qué está sonando.", new JsonObject { ["playing"] = st.playing });
                var result = Song(st.title, st.artist);
                result["playing"] = st.playing;
                return Outcome.Ok(st.playing ? $"Está sonando {song}." : $"Lo último que sonó fue {song}; está en pausa.", result);
        }
        return null;
    }

    /// <summary>¿Suena algo en Windows? (con lo oculto en pausa, lo que suene es otra app).</summary>
    static bool OtherPlaying(GlobalSystemMediaTransportControlsSessionManager manager) =>
        manager.GetSessions().Any(x => x.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing);

    /// <summary>Pausa lo que esté sonando (antes de poner música a escondidas, para que no suenen dos).</summary>
    static async Task PauseOthers(GlobalSystemMediaTransportControlsSessionManager manager)
    {
        foreach (var x in manager.GetSessions())
            if (x.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                try { await x.TryPauseAsync(); } catch { }
    }

    /// <summary>Espera un instante a que cambie la canción para decir cuál suena.</summary>
    static async Task<Outcome> Changed(GlobalSystemMediaTransportControlsSession session, string what)
    {
        await Task.Delay(900);
        var props = await session.TryGetMediaPropertiesAsync();
        var song = Describe(props?.Title, props?.Artist);
        return Outcome.Ok(song != null ? $"{what}: {song}." : $"{what}.", Song(props?.Title, props?.Artist));
    }

    static async Task<Outcome> NowPlaying(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session == null) return Outcome.Ok("No está sonando nada en la computadora.", new JsonObject { ["playing"] = false });
        var props = await session.TryGetMediaPropertiesAsync();
        var playing = session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var song = Describe(props?.Title, props?.Artist);
        if (song == null) return Outcome.Ok("No sé qué está sonando.", new JsonObject { ["playing"] = playing });
        var result = Song(props?.Title, props?.Artist);
        result["playing"] = playing;
        return Outcome.Ok(playing ? $"Está sonando {song}." : $"Lo último que sonó fue {song}; está en pausa.", result);
    }

    /// <summary>Servicios de música que se pueden pedir (el teléfono recuerda cuál preferís).</summary>
    public static readonly string[] Services = ["youtube_music", "youtube", "spotify", "soundcloud", "deezer", "apple_music", "amazon_music", "tidal"];

    static readonly Dictionary<string, (string label, string[] appNames, Func<string, string> searchUrl, string home)> ServiceInfo = new()
    {
        ["youtube_music"] = ("YouTube Music", ["youtube music"], q => "https://music.youtube.com/search?q=" + Uri.EscapeDataString(q), "https://music.youtube.com/"),
        ["youtube"] = ("YouTube", [], q => "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(q), "https://www.youtube.com/"),
        ["spotify"] = ("Spotify", ["spotify"], q => "https://open.spotify.com/search/" + Uri.EscapeDataString(q), "https://open.spotify.com/"),
        ["soundcloud"] = ("SoundCloud", ["soundcloud"], q => "https://soundcloud.com/search?q=" + Uri.EscapeDataString(q), "https://soundcloud.com/discover"),
        ["deezer"] = ("Deezer", ["deezer"], q => "https://www.deezer.com/search/" + Uri.EscapeDataString(q), "https://www.deezer.com/"),
        ["apple_music"] = ("Apple Music", ["apple music"], q => "https://music.apple.com/search?term=" + Uri.EscapeDataString(q), "https://music.apple.com/"),
        ["amazon_music"] = ("Amazon Music", ["amazon music"], q => "https://music.amazon.com/search/" + Uri.EscapeDataString(q), "https://music.amazon.com/"),
        ["tidal"] = ("Tidal", ["tidal"], q => "https://listen.tidal.com/search?q=" + Uri.EscapeDataString(q), "https://listen.tidal.com/"),
    };

    async Task<Outcome> Play(GlobalSystemMediaTransportControlsSessionManager manager, GlobalSystemMediaTransportControlsSession? session, string? app, CancellationToken ct)
    {
        if (session != null && app == null)
        {
            if (session.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) return Outcome.Ok("Ya está sonando música.");
            if (await session.TryPlayAsync()) return Outcome.Ok("Listo, puse la música.");
        }
        // Sin decir qué: uno de tus artistas más escuchados (al azar, distinto cada vez) en modo radio,
        // así siguen canciones parecidas y no la misma de siempre.
        var query = MusicTaste.Pick() ?? "mix éxitos del momento";
        if (app is "spotify")
        {
            var spotify = apps.MusicApp("spotify");
            if (spotify != null)
            {
                apps.Launch(spotify);
                for (var i = 0; i < 20 && !ct.IsCancellationRequested; i++)
                {
                    await Task.Delay(500, ct);
                    var s = manager.GetSessions().FirstOrDefault(x => x.SourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase));
                    if (s != null && await s.TryPlayAsync()) return Outcome.Ok("Listo, puse música en Spotify.", new JsonObject { ["app"] = spotify.Name });
                }
                return Outcome.Ok("Abrí Spotify.", new JsonObject { ["app"] = spotify.Name });
            }
        }
        return await Search(query, app, ct, radio: true);
    }

    async Task<Outcome> Search(string query, string? app, CancellationToken ct, bool radio = false)
    {
        // Servicio pedido o elegido (el teléfono manda el que preferís); si no, la app de música de la PC.
        var service = app switch
        {
            null => null,
            "youtube" when apps.MusicApp("youtube") != null => "youtube_music", // teléfonos viejos: «youtube» era YouTube Music
            _ => app,
        };
        service ??= DefaultService();
        return await PlayOn(service, query, ct, radio);
    }

    /// <summary>El servicio de la app de música elegida en Ajustes o la mejor instalada.</summary>
    string DefaultService()
    {
        var music = apps.MusicApp(null);
        var name = NameMatcherNormalize(music?.Name ?? "");
        foreach (var (id, info) in ServiceInfo)
            if (info.appNames.Any(n => name.Contains(n))) return id;
        return "youtube_music";
    }

    static string NameMatcherNormalize(string s) => LucyRemota.Core.Commands.NameMatcher.Normalize(s);

    /// <summary>
    /// Pone la música en el servicio: YouTube Music y YouTube abren directo la canción (sin leer ni
    /// escribir en la ventana, que en PCs lentas dejaba YouTube Music en negro); Spotify abre su
    /// búsqueda en la app; los demás, la búsqueda en su app o en el navegador.
    /// </summary>
    async Task<Outcome> PlayOn(string service, string query, CancellationToken ct, bool radio = false)
    {
        var info = ServiceInfo.TryGetValue(service, out var i) ? i : ServiceInfo["youtube_music"];
        switch (service)
        {
            case "youtube_music":
            {
                var music = apps.MusicApp("youtube") is { IsWebApp: true } installed ? installed : AppsModule.BrowserMusic;
                var done = new JsonObject { ["query"] = query, ["app"] = "YouTube Music" };
                var said = radio ? $"Listo, te pongo música de {query} en YouTube Music." : $"Listo, pongo «{query}» en YouTube Music.";
                var open = WebMusic.FindWindow(music);
                // A escondidas: si YouTube Music no está al frente, la canción suena en un reproductor oculto,
                // sin abrir ni mostrar nada. Con YouTube Music al frente, se usa esa ventana (la estás mirando).
                if (AppSettings.Current.HiddenMusic && (open == 0 || !Native.WinUi.IsForeground(open)))
                {
                    var hid = await FirstVideo(query, ct);
                    if (hid != null)
                    {
                        if (HiddenMusic.Running) await HiddenMusic.PauseAsync(ct);
                        await PauseOthers(await GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
                        if (await HiddenMusic.PlayAsync(hid, ct) is not { } why) return Outcome.Ok(said, done);
                        Log.Write($"Música a escondidas: {why}; se usa YouTube Music a la vista");
                    }
                    else Log.Write("Música a escondidas: no encontré la canción en YouTube; se usa YouTube Music a la vista");
                }
                // Ya abierta: se busca en esa misma ventana, como una persona (buscador → escribe → toca el resultado).
                if (open != 0)
                {
                    if (await WebMusic.SearchAsync(open, query, ct) && await WebMusic.PlayFirstAsync(open, TimeSpan.FromSeconds(12), ct, query) is { } played)
                    {
                        return Outcome.Ok(said, done);
                    }
                    // No se pudo tocar adentro (otra página tapando, PC lenta): recién ahí se abre en la canción.
                    Native.WinUi.Close(open);
                    for (var t = 0; t < 30 && WebMusic.FindWindow(music) != 0; t++) await Task.Delay(100, ct);
                }
                var id = await FirstVideo(query, ct);
                var url = id != null ? "https://music.youtube.com/watch?v=" + id + (radio ? "&list=RDAMVM" + id : "") : info.searchUrl(query);
                if (!apps.LaunchAt(music, url)) M.ShellOpen(url);
                return Outcome.Ok(said, done);
            }
            case "youtube":
            {
                var id = await FirstVideo(query, ct);
                M.ShellOpen(id != null ? "https://www.youtube.com/watch?v=" + id + (radio ? "&list=RD" + id : "") : info.searchUrl(query));
                return Outcome.Ok($"Listo, pongo «{query}» en YouTube.", new JsonObject { ["query"] = query, ["app"] = "YouTube" });
            }
            case "spotify" when apps.MusicApp("spotify") is { } spotify:
                // Spotify no deja reproducir un resultado sin tocarlo: se abre la búsqueda en la app.
                M.ShellOpen("spotify:search:" + Uri.EscapeDataString(query));
                return Outcome.Ok($"Te busqué «{query}» en Spotify.", new JsonObject { ["query"] = query, ["app"] = spotify.Name });
            default:
            {
                // App instalada (si hay) con su búsqueda web; si no, en el navegador.
                M.ShellOpen(info.searchUrl(query));
                return Outcome.Ok($"Te busqué «{query}» en {info.label}.", new JsonObject { ["query"] = query, ["app"] = info.label });
            }
        }
    }

    static async Task<string?> FirstVideo(string query, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://www.youtube.com/results?search_query=" + Uri.EscapeDataString(query));
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
            req.Headers.TryAddWithoutValidation("Accept-Language", "es");
            using var res = await Http.SendAsync(req, ct);
            var html = await res.Content.ReadAsStringAsync(ct);
            var m = VideoId().Match(html);
            return m.Success ? m.Groups[1].Value : null;
        }
        catch (Exception) { return null; }
    }

    [GeneratedRegex("\"videoId\":\"([A-Za-z0-9_-]{11})\"")]
    private static partial Regex VideoId();

    static string? Describe(string? title, string? artist) =>
        string.IsNullOrWhiteSpace(title) ? null : $"«{title}»" + (string.IsNullOrWhiteSpace(artist) ? "" : $" de {artist}");

    static JsonObject Song(string? title, string? artist) => new() { ["title"] = title ?? "", ["artist"] = artist ?? "" };
}
