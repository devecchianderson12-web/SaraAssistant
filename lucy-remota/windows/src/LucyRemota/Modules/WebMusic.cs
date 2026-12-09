using System.Text.RegularExpressions;
using System.Windows.Automation;
using LucyRemota.Native;

namespace LucyRemota.Modules;

/// <summary>
/// Manejo de una app web instalada (YouTube Music instalada desde Chrome o Edge) sin abrir pestañas:
/// si ya está abierta se usa esa ventana; si no, se abre la app (como desde su ícono). Para buscar
/// se escribe en su buscador (la tecla «/» lo enfoca) y para reproducir se toca el primer resultado
/// con la accesibilidad de Windows (lo mismo que haría un lector de pantalla).
/// </summary>
static partial class WebMusic
{
    [GeneratedRegex("_crx_([a-p]{32})", RegexOptions.IgnoreCase)]
    private static partial Regex Crx();

    [GeneratedRegex(@"^(reproducir|play)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PlayButton();

    /// <summary>El id de la app web (las 32 letras de Chrome) de un id de Windows; null si no es una app web.</summary>
    public static string? WebAppId(string appId) => Crx().Match(appId) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : null;

    /// <summary>
    /// La ventana abierta de esa app web (0 si no está abierta): por su identidad de Chrome o, si no,
    /// por el título (las ventanas de app web no terminan en «- Google Chrome» como las del navegador).
    /// </summary>
    public static nint FindWindow(Modules.InstalledApp app)
    {
        var crx = app.WebId is { Length: 32 } id ? id : null;
        var name = Core.Commands.NameMatcher.Normalize(app.Name);
        nint byTitle = 0;
        foreach (var h in WinUi.TopLevel())
        {
            if (WinUi.ClassName(h) != "Chrome_WidgetWin_1") continue;
            var title = WinUi.Title(h);
            if (title.Length == 0) continue;
            if (crx != null && WinUi.AppId(h) is { } a && WebAppId(a) == crx) return h;
            if (title.Contains("Google Chrome") || title.Contains("Edge") || title.Contains("Brave")) continue;
            if (byTitle == 0 && name.Length > 0 && Core.Commands.NameMatcher.Normalize(title).Contains(name)) byTitle = h;
        }
        return byTitle;
    }

    public static async Task<nint> WaitWindow(Func<nint> find, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var h = find();
            if (h != 0) return h;
            await Task.Delay(250, ct);
        }
        return 0;
    }

    /// <summary>Trae la ventana al frente (necesario para escribirle).</summary>
    public static async Task<bool> FocusAsync(nint h, CancellationToken ct)
    {
        for (var i = 0; i < 4; i++)
        {
            Win32.BringToFront(h);
            await Task.Delay(200, ct);
            if (WinUi.IsForeground(h)) return true;
        }
        return false;
    }

    /// <summary>Espera a que la página tenga su buscador (recién abierta tarda unos segundos).</summary>
    public static async Task<bool> WaitReadyAsync(nint h, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var found = await Task.Run(() =>
            {
                try
                {
                    var root = AutomationElement.FromHandle(h);
                    return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)) != null;
                }
                catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
            }, ct);
            if (found) return true;
            await Task.Delay(400, ct);
        }
        return false;
    }

    /// <summary>
    /// Busca en la app: enfoca su buscador con la accesibilidad de Windows (así no importa si Chrome
    /// muestra un aviso encima), escribe y Enter. Si no encuentra el buscador, usa la tecla «/».
    /// </summary>
    public static async Task<bool> SearchAsync(nint h, string query, CancellationToken ct)
    {
        if (!await FocusAsync(h, ct)) return false;
        var box = await Task.Run(() => FindSearchBox(h), ct);
        var focused = false;
        if (box != null)
        {
            try { box.SetFocus(); focused = true; }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        if (!focused)
        {
            WinUi.Press(WinUi.VK_ESCAPE);
            await Task.Delay(120, ct);
            WinUi.Type("/");
        }
        await Task.Delay(250, ct);
        if (!WinUi.IsForeground(h) && !await FocusAsync(h, ct)) return false;
        WinUi.Chord(WinUi.VK_CONTROL, WinUi.VK_A);
        WinUi.Type(query);
        await Task.Delay(150, ct);
        WinUi.Press(WinUi.VK_RETURN);
        return true;
    }

    /// <summary>Cómo se buscó la última vez sin traer la ventana al frente (para el registro y las pruebas).</summary>
    public static string LastQuiet { get; set; } = "";

    /// <summary>Anota en LastQuiet si en ese paso alguien pasó al frente (para encontrar qué paso lo activa).</summary>
    static void Watch(nint front, string step)
    {
        var now = WinUi.Foreground();
        if (now != front) LastQuiet += $" [al frente tras {step}: «{WinUi.Title(now)}»]";
    }

    /// <summary>
    /// Busca en la app SIN traerla al frente ni mostrarla (detrás de otras o minimizada): escribe la
    /// búsqueda con la accesibilidad de Windows y la confirma con Enter por mensaje; si la página no
    /// lo toma, toca la sugerencia que coincide. Devuelve true si aparecieron resultados de la búsqueda.
    /// </summary>
    public static async Task<bool> SearchQuietAsync(nint h, string query, CancellationToken ct)
    {
        LastQuiet = "";
        var front = WinUi.Foreground();
        var words = Core.Commands.NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3).ToArray();

        // 1) Sólo con teclas por mensaje (no activan la ventana): «/» abre el buscador, se borra lo que
        //    hubiera, se escribe y Enter. Tocar cosas por accesibilidad hace que Chrome pase al frente.
        WinUi.PostKey(h, 0xBF /* VK_OEM_2 */, '/');
        await Task.Delay(300, ct);
        for (var i = 0; i < 80; i++) WinUi.PostKey(h, 0x08 /* VK_BACK */, '\b');
        await Task.Delay(100, ct);
        foreach (var c in query) WinUi.PostChar(h, c);
        await Task.Delay(300, ct);
        WinUi.PostKey(h, WinUi.VK_RETURN, '\r');
        Watch(front, "teclas");
        if (await SearchedAsync(h, words, TimeSpan.FromSeconds(4), ct) && await ResultsAsync(h, words, TimeSpan.FromSeconds(4), ct)) { LastQuiet = "teclas" + LastQuiet; return true; }
        LastQuiet += " [con teclas no aparecieron resultados]";

        // 2) Por accesibilidad. Una ventana recién mostrada tarda un instante en tener su accesibilidad lista.
        AutomationElement? box = null;
        for (var i = 0; i < 4 && box == null; i++)
        {
            if (i > 0) await Task.Delay(300, ct);
            box = await Task.Run(() => FindSearchBox(h), ct);
            if (box == null && await Task.Run(() => FindPlay(h, null) != null || InvokeSearchButtonExists(h), ct)) break;
        }
        if (box == null)
        {
            // El buscador de YouTube Music está cerrado (sólo se ve la lupa): se toca la lupa y aparece.
            if (!await Task.Run(() => InvokeSearchButton(h), ct)) { LastQuiet += " · sin buscador ni lupa"; return false; }
            Watch(front, "la lupa");
            for (var i = 0; i < 12 && box == null; i++)
            {
                await Task.Delay(200, ct);
                box = await Task.Run(() => FindSearchBox(h), ct);
            }
            if (box == null) { LastQuiet += " · tocó la lupa pero no apareció el buscador"; return false; }
        }
        // «/» enfoca el buscador de YouTube Music (por mensaje: la ventana sigue donde está).
        var page = WinUi.Child(h, "Chrome_RenderWidgetHostHWND");
        WinUi.PostKey(h, 0xBF /* VK_OEM_2 */, '/');
        await Task.Delay(250, ct);
        Watch(front, "«/»");
        var typed = await Task.Run(() =>
        {
            try
            {
                if (!box.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) return false;
                ((ValuePattern)vp).SetValue(query);
                return true;
            }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
        }, ct);
        if (!typed) { LastQuiet += " · no se pudo escribir"; return false; }
        await Task.Delay(400, ct);
        Watch(front, "escribir");

        // 1) Enter por mensaje, a la ventana y a la página.
        WinUi.PostKey(h, WinUi.VK_RETURN, '\r');
        if (page != 0) WinUi.PostKey(page, WinUi.VK_RETURN, '\r');
        if (await ResultsAsync(h, words, TimeSpan.FromSeconds(4), ct)) { LastQuiet = "accesibilidad+enter" + LastQuiet; Watch(front, "Enter"); return true; }

        // 2) La sugerencia que coincide con lo buscado (la lista que aparece al escribir).
        if (await Task.Run(() => InvokeSuggestion(h, words), ct) is { } s
            && await ResultsAsync(h, words, TimeSpan.FromSeconds(4), ct)) { LastQuiet = "sugerencia «" + s + "»" + LastQuiet; return true; }
        LastQuiet += " · no se confirmó la búsqueda";
        return false;
    }

    /// <summary>
    /// ¿El nombre tiene alguna palabra buscada? Palabra entera (o el comienzo, si tiene 4 letras o más):
    /// «get» no vale por «together».
    /// </summary>
    static bool Matches(string name, string[] words)
    {
        var tokens = Core.Commands.NameMatcher.Normalize(name).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Any(w => tokens.Any(t => t == w || (w.Length >= 4 && t.StartsWith(w, StringComparison.Ordinal))));
    }

    static bool InvokeSearchButtonExists(nint h)
    {
        try
        {
            var root = AutomationElement.FromHandle(h);
            return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)) != null
                && root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)).Count > 6;
        }
        catch (Exception) { return false; }
    }

    /// <summary>La lupa que abre el buscador («Initiate search», «Iniciar búsqueda», «Buscar»).</summary>
    static bool InvokeSearchButton(nint h)
    {
        try
        {
            var root = AutomationElement.FromHandle(h);
            foreach (AutomationElement b in root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
            {
                string name;
                try { name = b.Current.Name ?? ""; } catch (ElementNotAvailableException) { continue; }
                var n = name.ToLowerInvariant();
                if (!(n.Contains("search") || n.Contains("busc") || n.Contains("búsq")) || n.Contains("clear") || n.Contains("borrar")) continue;
                if (b.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { ((InvokePattern)ip).Invoke(); return true; }
            }
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return false;
    }

    /// <summary>La dirección que muestra la ventana de la app (para saber qué canción quedó).</summary>
    public static string Url(nint h)
    {
        try
        {
            var root = AutomationElement.FromHandle(h);
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit)))
            {
                string name;
                try { name = e.Current.Name ?? ""; } catch (ElementNotAvailableException) { continue; }
                if ((name.Contains("address", StringComparison.OrdinalIgnoreCase) || name.Contains("dirección", StringComparison.OrdinalIgnoreCase))
                    && e.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) return ((ValuePattern)v).Current.Value;
            }
        }
        catch (Exception) { }
        return "";
    }

    /// <summary>¿La app ya está en la búsqueda pedida? (su dirección es «…/search?q=lo buscado»).</summary>
    static async Task<bool> SearchedAsync(nint h, string[] words, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var url = await Task.Run(() => Url(h), ct);
            var i = url.IndexOf("search?q=", StringComparison.OrdinalIgnoreCase);
            if (i >= 0)
            {
                var q = Core.Commands.NameMatcher.Normalize(Uri.UnescapeDataString(url[(i + 9)..].Split('&')[0].Replace('+', ' ')));
                if (words.Length == 0 || words.All(q.Contains)) return true;
            }
            await Task.Delay(250, ct);
        }
        return false;
    }

    /// <summary>¿Hay un «Reproducir …» con alguna palabra buscada? (o sea, ya están los resultados).</summary>
    static async Task<bool> ResultsAsync(nint h, string[] words, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await Task.Run(() => FindPlay(h, words) != null, ct)) return true;
            await Task.Delay(300, ct);
        }
        return false;
    }

    static string? InvokeSuggestion(nint h, string[] words)
    {
        try
        {
            var root = AutomationElement.FromHandle(h);
            var cond = new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Hyperlink),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem));
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, cond))
            {
                string name;
                try { name = e.Current.Name ?? ""; } catch (ElementNotAvailableException) { continue; }
                var n = Core.Commands.NameMatcher.Normalize(name);
                if (n.Length == 0 || PlayButton().IsMatch(name) || words.Length == 0 || !words.All(n.Contains)) continue;
                if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var ip)) { ((InvokePattern)ip).Invoke(); return name; }
                if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sp)) { ((SelectionItemPattern)sp).Select(); return name; }
            }
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return null;
    }

    /// <summary>El buscador de la página (no la barra de direcciones del navegador).</summary>
    static AutomationElement? FindSearchBox(nint h)
    {
        try
        {
            var win = WinUi.Bounds(h);
            var minimized = WinUi.IsMinimized(h);
            var root = AutomationElement.FromHandle(h);
            AutomationElement? best = null;
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox))))
            {
                string name;
                System.Windows.Rect r;
                try { name = e.Current.Name ?? ""; r = e.Current.BoundingRectangle; }
                catch (ElementNotAvailableException) { continue; }
                if (!minimized && (r.IsEmpty || r.Width < 20 || r.Left < win.Left - 2 || r.Right > win.Right + 2 || r.Top < win.Top)) continue;
                if (name.Contains("address", StringComparison.OrdinalIgnoreCase) || name.Contains("dirección", StringComparison.OrdinalIgnoreCase)) continue;
                var looksLikeSearch = name.Contains("busc", StringComparison.OrdinalIgnoreCase) || name.Contains("search", StringComparison.OrdinalIgnoreCase);
                if (looksLikeSearch) return e;
                best ??= e;
            }
            return best;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return null; }
    }

    /// <summary>
    /// Toca el primer botón «Reproducir…» de la página (el resultado principal de la búsqueda, o lo
    /// primero de la portada). No toca los de la barra del reproductor (abajo de todo).
    /// </summary>
    public static async Task<string?> PlayFirstAsync(nint h, TimeSpan timeout, CancellationToken ct, string? query = null, bool strictOnly = false)
    {
        // Con búsqueda: se espera a que aparezca un «Reproducir …» con alguna palabra buscada (si no,
        // se tocaría algo de la página anterior); al final, el primero que haya.
        var words = query == null ? [] : Core.Commands.NameMatcher.Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length >= 3).ToArray();
        var started = DateTime.UtcNow;
        var until = started + timeout;
        while (DateTime.UtcNow < until)
        {
            var strict = words.Length > 0 && (strictOnly || DateTime.UtcNow - started < timeout * 0.7);
            var played = await Task.Run(() => TryPlayFirst(h, strict ? words : null), ct);
            if (played != null) return played;
            await Task.Delay(400, ct);
        }
        return null;
    }

    /// <summary>Para diagnosticar: qué ve la accesibilidad en la ventana (botones y campos de texto).</summary>
    public static string Describe(nint h)
    {
        try
        {
            var win = WinUi.Bounds(h);
            var root = AutomationElement.FromHandle(h);
            var sb = new System.Text.StringBuilder($"ventana {win.Left},{win.Top}-{win.Right},{win.Bottom}; ");
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, new OrCondition(
                         new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                         new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit),
                         new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ComboBox))))
            {
                try
                {
                    var r = e.Current.BoundingRectangle;
                    var value = e.TryGetCurrentPattern(ValuePattern.Pattern, out var v) ? " =«" + ((ValuePattern)v).Current.Value + "»" : "";
                    sb.Append($"[{e.Current.ControlType.ProgrammaticName} «{e.Current.Name}»{value} @{(int)r.Left},{(int)r.Top} {(int)r.Width}x{(int)r.Height}] ");
                }
                catch (ElementNotAvailableException) { }
            }
            return sb.ToString();
        }
        catch (Exception e) { return "sin accesibilidad: " + e.Message; }
    }

    static string? TryPlayFirst(nint h, string[]? mustContain)
    {
        try
        {
            var best = FindPlay(h, mustContain);
            if (best == null) return null;
            var label = best.Cached.Name;
            if (best.TryGetCachedPattern(InvokePattern.Pattern, out var p) || best.TryGetCurrentPattern(InvokePattern.Pattern, out p))
            {
                ((InvokePattern)p).Invoke();
                return label;
            }
            return null;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException)
        {
            return null;
        }
    }

    /// <summary>
    /// El primer botón «Reproducir…» de la página (sin el de la barra del reproductor). Minimizada no se
    /// sabe dónde está cada cosa: ahí sólo vale uno con alguna palabra buscada.
    /// </summary>
    static AutomationElement? FindPlay(nint h, string[]? mustContain)
    {
        try
        {
            var minimized = WinUi.IsMinimized(h);
            if (minimized && (mustContain == null || mustContain.Length == 0)) return null;
            var win = WinUi.Bounds(h);
            // Nombre y posición de todos los botones en un solo pedido (la página de YouTube Music es grande).
            var cache = new CacheRequest();
            cache.Add(AutomationElement.NameProperty);
            cache.Add(AutomationElement.BoundingRectangleProperty);
            cache.Add(InvokePattern.Pattern);
            AutomationElementCollection buttons;
            using (cache.Activate())
            {
                var root = AutomationElement.FromHandle(h);
                buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            }
            AutomationElement? best = null;
            System.Windows.Rect bestRect = default;
            foreach (AutomationElement b in buttons)
            {
                string name;
                System.Windows.Rect r;
                try { name = (b.Cached.Name ?? "").Trim(); r = b.Cached.BoundingRectangle; }
                catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException) { continue; }
                if (!PlayButton().IsMatch(name)) continue;
                if (!minimized && (r.IsEmpty || r.Width < 4)) continue;
                // Fuera de la barra de arriba y de la del reproductor (abajo).
                if (!minimized && (r.Top < win.Top + 60 || r.Bottom > win.Bottom - 110)) continue;
                if (mustContain != null && !Matches(name, mustContain)) continue;
                if (best == null || r.Top < bestRect.Top - 4 || (Math.Abs(r.Top - bestRect.Top) <= 4 && r.Left < bestRect.Left))
                {
                    best = b;
                    bestRect = r;
                }
            }
            return best;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException or TimeoutException)
        {
            return null;
        }
    }
}
