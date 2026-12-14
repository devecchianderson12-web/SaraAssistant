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
        // Otra app web de música instalada (elegida en Ajustes): se busca adentro de ella.
        if (music is { IsWebApp: true } && AppSettings.Current.MusicApp == music.Name) return "webapp";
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
                var open = WebMusic.FindWindow(music);
                WebMusic.Remember(music, open);
                Log.Write(open != 0
                    ? $"Música: YouTube Music abierto «{Native.WinUi.Title(open)}» ({Native.WinUi.ClassName(open)}, {WebMusic.ProcessName(open)}), a escondidas: {quiet}"
                    : $"Música: YouTube Music no está abierto ({music.Name}, {music.WebId})");
                // No está como app pero sí en una pestaña de Chrome/Edge: se usa esa pestaña (nunca se abre
                // otro YouTube Music, que sonarían dos).
                if (open == 0 && await Task.Run(WebMusic.FindTab, ct) is { } tab)
                    return await PlayInTabAsync(tab, query, radio, quiet, ct) ? Outcome.Ok(said, done)
                        : Outcome.Fail("No pude poner la canción en tu pestaña de YouTube Music.");
                // A escondidas: tu YouTube Music (detrás de otras ventanas o minimizado) se vuelve 100 %
                // transparente mientras Lucy busca y pone la canción, y después queda como estaba (detrás o
                // minimizado, con tu ventana al frente). No se ve nada. Si lo estás mirando, se hace a la vista.
                if (open != 0 && quiet && !Native.WinUi.IsForeground(open))
                {
                    var front = Native.WinUi.Foreground();
                    var wasMinimized = Native.WinUi.IsMinimized(open);
                    bool ok;
                    using (new Native.WinUi.Invisible(open))
                    {
                        ok = await WebMusic.SearchAsync(open, query, ct) && await WebMusic.PlayFirstAsync(open, TimeSpan.FromSeconds(12), ct, query) is { };
                        await PutBackAsync(open, front, wasMinimized, ct);
                    }
                    if (ok) return Outcome.Ok(said, done);
                    Log.Write("Música a escondidas: no se pudo tocar la canción adentro; se abre en la canción");
                }
                else if (open != 0)
                {
                    // Ya abierta y al frente: se busca en esa misma ventana, como una persona.
                    if (await WebMusic.SearchAsync(open, query, ct) && await WebMusic.PlayFirstAsync(open, TimeSpan.FromSeconds(12), ct, query) is { })
                        return Outcome.Ok(said, done);
                }
                if (open != 0)
                {
                    // No se pudo tocar adentro (otra página tapando, PC lenta): recién ahí se abre en la canción.
                    Native.WinUi.Close(open);
                    for (var t = 0; t < 50 && WebMusic.FindWindow(music) != 0; t++) await Task.Delay(100, ct);
                    // Si no se cerró (se va a la bandeja, o pidió confirmar), no se abre otro: sonarían dos.
                    if (WebMusic.FindWindow(music) != 0)
                    {
                        Log.Write("Música: YouTube Music no se cerró; no se abre otro");
                        return Outcome.Fail("No pude poner la canción en tu YouTube Music. Probá de nuevo.");
                    }
                }
                var id = await FirstVideo(query, ct);
                var url = id != null ? "https://music.youtube.com/watch?v=" + id + (radio ? "&list=RDAMVM" + id : "") : info.searchUrl(query);
                var front0 = Native.WinUi.Foreground();
                var known = Native.WinUi.TopLevel().ToHashSet();
                if (!apps.LaunchAt(music, url)) M.ShellOpen(url);
                if (quiet && front0 != 0)
                {
                    // Cerrada: se abre ya en la canción; apenas aparece la ventana se vuelve transparente y se
                    // minimiza, así no se llega a ver.
                    var opened = await NewChromeWindowAsync(known, TimeSpan.FromSeconds(10), ct);
                    WebMusic.Remember(music, opened);
                    if (opened != 0)
                    {
                        using (new Native.WinUi.Invisible(opened))
                            await PutBackAsync(opened, front0, minimize: true, ct);
                    }
                }
                else
                {
                    // Se recuerda la ventana nueva: si pedís otra canción enseguida, se usa ésa y no se abre otra.
                    _ = Task.Run(async () => WebMusic.Remember(music, await NewChromeWindowAsync(known, TimeSpan.FromSeconds(10), CancellationToken.None)));
                }
                return Outcome.Ok(said, done);
            }
            case "webapp" when apps.MusicApp(null) is { IsWebApp: true } web:
            {
                // Una app web de música cualquiera: se abre (si no estaba), se busca adentro y se toca el resultado.
                var done = new JsonObject { ["query"] = query, ["app"] = web.Name };
                var open = WebMusic.FindWindow(web);
                if (open == 0)
                {
                    var known = Native.WinUi.TopLevel().ToHashSet();
                    apps.Launch(web);
                    open = await NewChromeWindowAsync(known, TimeSpan.FromSeconds(15), ct);
                    if (open == 0) open = await WebMusic.WaitWindow(() => WebMusic.FindWindow(web), TimeSpan.FromSeconds(5), ct);
                    if (open == 0) return Outcome.Fail($"No pude abrir {web.Name}.");
                    await WebMusic.WaitReadyAsync(open, TimeSpan.FromSeconds(15), ct);
                }
                WebMusic.Remember(web, open);
                Log.Write($"Música: {web.Name} «{Native.WinUi.Title(open)}», busco «{query}» adentro");
                if (await WebMusic.SearchAsync(open, query, ct) && await WebMusic.PlayFirstAsync(open, TimeSpan.FromSeconds(12), ct, query) is { })
                    return Outcome.Ok(radio ? $"Listo, te pongo música de {query} en {web.Name}." : $"Listo, pongo «{query}» en {web.Name}.", done);
                return Outcome.Fail($"Abrí {web.Name}, pero no pude poner la canción.");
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
    /// YouTube Music en una pestaña del navegador: se pasa a esa pestaña, se busca y se toca la canción
    /// (si no se puede, se lleva esa misma pestaña a la canción) y se vuelve a la pestaña que estabas viendo.
    /// Si el navegador está detrás o minimizado, todo pasa con la ventana invisible.
    /// </summary>
    async Task<bool> PlayInTabAsync(WebMusic.BrowserTab tab, string query, bool radio, bool quiet, CancellationToken ct)
    {
        var h = tab.Window;
        var front = Native.WinUi.Foreground();
        var hide = quiet && front != h;
        var wasMinimized = Native.WinUi.IsMinimized(h);
        var previous = await Task.Run(() => WebMusic.SelectedTab(tab.Tab), ct);
        var switched = !WebMusic.IsSelected(tab.Tab);
        Log.Write($"Música en pestaña del navegador «{WebMusic.TabName(tab.Tab)}» (a escondidas: {hide})");
        using var invisible = hide ? new Native.WinUi.Invisible(h) : null;
        var ok = false;
        try
        {
            if (switched)
            {
                WebMusic.SelectTab(tab.Tab);
                await Task.Delay(400, ct);
            }
            ok = await WebMusic.SearchAsync(h, query, ct) && await WebMusic.PlayFirstAsync(h, TimeSpan.FromSeconds(12), ct, query) is { };
            if (!ok)
            {
                Log.Write("Música en pestaña: no se pudo tocar la canción; se lleva la pestaña a la canción");
                var id = await FirstVideo(query, ct);
                var url = id != null ? "https://music.youtube.com/watch?v=" + id + (radio ? "&list=RDAMVM" + id : "") : ServiceInfo["youtube_music"].searchUrl(query);
                ok = await WebMusic.NavigateAsync(h, url, ct);
                await Task.Delay(1500, ct);
                // ¿Llegó? (si Windows no dejó escribirle a la ventana, la dirección no cambia).
                if (ok && id != null && !(await Task.Run(() => WebMusic.Url(h), ct)).Contains(id, StringComparison.Ordinal)) ok = false;
                if (!ok)
                {
                    Log.Write("Música en pestaña: no pude escribir en la ventana; abro la canción en otra pestaña y cierro la vieja");
                    ok = await WebMusic.ReplaceTabAsync(tab, url, ct) != null;
                    switched = true; // se vuelve a la pestaña que estabas viendo
                }
            }
        }
        finally
        {
            if (switched && previous != null) WebMusic.SelectTab(previous);
            if (hide) await PutBackAsync(h, front, wasMinimized, CancellationToken.None);
        }
        return ok;
    }

    /// <summary>
    /// Deja YouTube Music donde estaba (minimizado, o detrás de todo) y tu ventana al frente; espera a que
    /// termine la animación de Windows mientras sigue transparente.
    /// </summary>
    static async Task PutBackAsync(nint app, nint front, bool minimize, CancellationToken ct)
    {
        if (minimize) Native.WinUi.MinimizeQuiet(app);
        else Native.WinUi.SendToBack(app);
        if (front != 0 && front != app) Native.Win32.BringToFront(front);
        await Task.Delay(400, ct);
    }

    /// <summary>La primera ventana nueva de Chrome/Edge que aparece (revisa cada 10 ms).</summary>
    static async Task<nint> NewChromeWindowAsync(HashSet<nint> known, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            foreach (var h in Native.WinUi.TopLevel())
                if (!known.Contains(h) && Native.WinUi.ClassName(h) == "Chrome_WidgetWin_1") return h;
            await Task.Delay(10, ct);
        }
        return 0;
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
            // El primer resultado de verdad (no un video destacado o de otra fila de la página).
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
