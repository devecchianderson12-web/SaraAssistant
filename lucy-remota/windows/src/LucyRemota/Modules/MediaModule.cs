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

    /// <summary>Puente con la extensión de Chrome/Edge (música invisible); null si no hay.</summary>
    public static LucyRemota.Core.Link.ExtensionBridge? Bridge { get; set; }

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
                var quiet = AppSettings.Current.HiddenMusic;
                // Invisible de verdad: la extensión le cambia la canción a tu YouTube Music por dentro (como
                // el botón «siguiente»): no se activa ni se ve ninguna ventana.
                if (quiet && Bridge is { } bridge && await ExtensionSetup.WakeAsync(bridge, ct))
                {
                    var vid = await FirstVideo(query, ct);
                    if (vid != null)
                    {
                        var r = await bridge.CallAsync(new JsonObject { ["type"] = "play", ["videoId"] = vid, ["radio"] = true }, TimeSpan.FromSeconds(25), ct);
                        if (r?["ok"]?.GetValue<bool>() == true)
                        {
                            Log.Write($"Música invisible: «{query}» ({r["how"]}, sonando={r["playing"]})");
                            return Outcome.Ok(said, done);
                        }
                        Log.Write("Música invisible: la extensión no pudo (" + (r?["error"]?.ToString() ?? "no contestó") + ")");
                    }
                }
                var open = WebMusic.FindWindow(music);
                // A escondidas: en tu YouTube Music ya abierto, detrás de otras ventanas o minimizado, sin
                // traerlo al frente (si lo estás mirando, se usa igual, a la vista).
                if (open != 0 && quiet && !Native.WinUi.IsForeground(open))
                {
                    var frontNow = Native.WinUi.Foreground();
                    // Detrás de otras ventanas: se minimiza un momento, así no aparece al frente mientras se busca.
                    var behind = !Native.WinUi.IsMinimized(open);
                    if (behind) { Native.WinUi.MinimizeQuiet(open); await Task.Delay(500, ct); }
                    var quietOk = await WebMusic.SearchQuietAsync(open, query, ct) && await WebMusic.PlayFirstAsync(open, TimeSpan.FromSeconds(8), ct, query, strictOnly: true) is { } label ? label : null;
                    GiveBackFront(open, frontNow);
                    if (behind)
                    {
                        // Vuelve a donde estaba: restaurada, detrás de tu ventana.
                        Native.WinUi.ShowQuiet(open);
                        Native.WinUi.SendToBack(open);
                        if (Native.WinUi.Foreground() != frontNow && frontNow != 0) Native.Win32.BringToFront(frontNow);
                    }
                    if (quietOk != null)
                    {
                        WebMusic.LastQuiet += $" · tocó «{quietOk}»";
                        Log.Write($"Música a escondidas: «{query}» ({WebMusic.LastQuiet})");
                        return Outcome.Ok(said, done);
                    }
                    Log.Write($"Música a escondidas: no se pudo ({WebMusic.LastQuiet}); se hace al frente y se vuelve a dejar como estaba");
                }
                // Ya abierta: se busca en esa misma ventana, como una persona (buscador → escribe → toca el resultado).
                if (open != 0)
                {
                    var before = Native.WinUi.Foreground();
                    var wasMinimized = Native.WinUi.IsMinimized(open);
                    var ok = await WebMusic.SearchAsync(open, query, ct) && await WebMusic.PlayFirstAsync(open, TimeSpan.FromSeconds(12), ct, query) is { };
                    if (quiet && before != open && before != 0)
                    {
                        // Se deja todo como estaba: YouTube Music atrás (o minimizado) y tu ventana al frente.
                        if (wasMinimized) Native.WinUi.MinimizeQuiet(open);
                        else Native.WinUi.SendToBack(open);
                        Native.Win32.BringToFront(before);
                    }
                    if (ok)
                    {
                        return Outcome.Ok(said, done);
                    }
                    // No se pudo tocar adentro (otra página tapando, PC lenta): recién ahí se abre en la canción.
                    Native.WinUi.Close(open);
                    for (var t = 0; t < 30 && WebMusic.FindWindow(music) != 0; t++) await Task.Delay(100, ct);
                }
                var id = await FirstVideo(query, ct);
                var url = id != null ? "https://music.youtube.com/watch?v=" + id + (radio ? "&list=RDAMVM" + id : "") : info.searchUrl(query);
                var front = Native.WinUi.Foreground();
                if (!apps.LaunchAt(music, url)) M.ShellOpen(url);
                if (quiet && front != 0)
                {
                    // Cerrada: se abre ya en la canción y se minimiza enseguida, devolviendo el frente a tu ventana.
                    var opened = await WebMusic.WaitWindow(() => WebMusic.FindWindow(music), TimeSpan.FromSeconds(10), ct);
                    if (opened != 0)
                    {
                        Native.WinUi.MinimizeQuiet(opened);
                        Native.Win32.BringToFront(front);
                    }
                }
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

    /// <summary>
    /// Chrome a veces se pone al frente cuando se le toca algo por accesibilidad: si pasó, YouTube Music
    /// vuelve atrás (o sigue minimizado) y tu ventana vuelve al frente, en un instante.
    /// </summary>
    static void GiveBackFront(nint app, nint front)
    {
        if (front == 0 || front == app || Native.WinUi.Foreground() == front) return;
        WebMusic.LastQuiet += $" [se devolvió el frente; lo había tomado «{Native.WinUi.Title(Native.WinUi.Foreground())}»]";
        if (!Native.WinUi.IsMinimized(app)) Native.WinUi.SendToBack(app);
        Native.Win32.BringToFront(front);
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
