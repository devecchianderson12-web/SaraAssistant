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

    [GeneratedRegex(@"\s*\(\d+\)\s*$")]
    private static partial Regex InstallCopy();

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
        // «YouTube Music (1)»: Chrome le agrega un número si se instaló dos veces; la ventana se llama «YouTube Music».
        var name = Core.Commands.NameMatcher.Normalize(InstallCopy().Replace(app.Name, ""));
        nint byTitle = 0, byProcess = 0;
        foreach (var h in WinUi.TopLevel())
        {
            var title = WinUi.Title(h);
            if (title.Length == 0) continue;
            var cls = WinUi.ClassName(h);
            if (cls == "Chrome_WidgetWin_1" && crx != null && WinUi.AppId(h) is { } a && WebAppId(a) == crx) return h;
            if (IsBrowserWindow(title)) continue;
            // Por el título (app de Chrome/Edge, app de la Tienda o app de escritorio de YouTube Music).
            if (byTitle == 0 && name.Length > 0 && (Core.Commands.NameMatcher.Normalize(title).Contains(name)
                || (name == "youtube music" && title.Contains("music.youtube.com", StringComparison.OrdinalIgnoreCase)))) byTitle = h;
            // O por el programa: «YouTube Music.exe» y parecidos (el título a veces es sólo la canción).
            if (byProcess == 0 && name.Length > 0 && ProcessName(h) is { } exe
                && Core.Commands.NameMatcher.Normalize(exe.Replace('-', ' ').Replace('_', ' ')).Contains(name)) byProcess = h;
        }
        if (byTitle != 0 || byProcess != 0) return byTitle != 0 ? byTitle : byProcess;
        // La ventana que Lucy abrió o usó la última vez (recién abierta todavía no tiene el título «YouTube Music»).
        lock (Remembered)
        {
            if (Remembered.TryGetValue(app.AppId, out var known) && WinUi.Exists(known) && WinUi.ClassName(known) == "Chrome_WidgetWin_1"
                && !IsBrowserWindow(WinUi.Title(known))) return known;
        }
        return 0;
    }

    static readonly Dictionary<string, nint> Remembered = [];

    /// <summary>Recuerda la ventana de esa app (la que Lucy abrió o encontró), para no abrir otra.</summary>
    public static void Remember(Modules.InstalledApp app, nint h)
    {
        if (h == 0) return;
        lock (Remembered) Remembered[app.AppId] = h;
    }

    /// <summary>Ventana común del navegador (con pestañas): su título termina en el nombre del navegador.</summary>
    static bool IsBrowserWindow(string title)
    {
        var t = title.Replace("\u200b", "").TrimEnd();
        return t.EndsWith("Google Chrome", StringComparison.OrdinalIgnoreCase) || t.EndsWith("Microsoft Edge", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("Brave", StringComparison.OrdinalIgnoreCase) || t.EndsWith("Opera", StringComparison.OrdinalIgnoreCase)
            || t.EndsWith("Mozilla Firefox", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ProcessName(nint h)
    {
        try
        {
            var pid = WinUi.ProcessId(h);
            if (pid == 0) return null;
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch (Exception) { return null; }
    }

    /// <summary>YouTube Music abierto como pestaña de Chrome/Edge (no como app): la ventana y la pestaña.</summary>
    public sealed record BrowserTab(nint Window, AutomationElement Tab);

    /// <summary>
    /// La pestaña de YouTube Music en una ventana de Chrome/Edge (aunque no sea la que se está viendo),
    /// o null. Recorre sólo la barra de pestañas, no el contenido de las páginas.
    /// </summary>
    public static BrowserTab? FindTab()
    {
        foreach (var h in WinUi.TopLevel())
        {
            if (WinUi.ClassName(h) != "Chrome_WidgetWin_1" || WinUi.Title(h).Length == 0) continue;
            try
            {
                var tab = FindTabItem(AutomationElement.FromHandle(h), 0);
                if (tab != null) return new BrowserTab(h, tab);
            }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        return null;
    }

    static AutomationElement? FindTabItem(AutomationElement e, int depth)
    {
        if (depth > 14) return null;
        var walker = TreeWalker.ControlViewWalker;
        for (var c = walker.GetFirstChild(e); c != null; c = walker.GetNextSibling(c))
        {
            ControlType type;
            string name;
            try { type = c.Current.ControlType; name = c.Current.Name ?? ""; }
            catch (ElementNotAvailableException) { continue; }
            if (type == ControlType.Document) continue; // el contenido de la página: no hay pestañas ahí
            if (type == ControlType.TabItem)
            {
                if (Core.Commands.NameMatcher.Normalize(name).Contains("youtube music")) return c;
                continue;
            }
            if (FindTabItem(c, depth + 1) is { } found) return found;
        }
        return null;
    }

    /// <summary>La pestaña que se está viendo en la misma barra que [tab].</summary>
    public static AutomationElement? SelectedTab(AutomationElement tab)
    {
        try
        {
            var walker = TreeWalker.ControlViewWalker;
            var strip = walker.GetParent(tab);
            if (strip == null) return null;
            for (var c = walker.GetFirstChild(strip); c != null; c = walker.GetNextSibling(c))
                if (c.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) && ((SelectionItemPattern)p).Current.IsSelected) return c;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return null;
    }

    /// <summary>
    /// Sin teclado (cuando Windows no deja traer la ventana al frente): abre [url] en una pestaña nueva
    /// del mismo navegador y cierra la pestaña vieja de YouTube Music con su botón «Cerrar» (así no
    /// suenan dos). Devuelve la pestaña nueva, o null.
    /// </summary>
    public static async Task<BrowserTab?> ReplaceTabAsync(BrowserTab old, string url, CancellationToken ct)
    {
        string? exe = null;
        try
        {
            var pid = WinUi.ProcessId(old.Window);
            if (pid != 0) { using var p = System.Diagnostics.Process.GetProcessById((int)pid); exe = p.MainModule?.FileName; }
        }
        catch (Exception) { }
        if (exe == null || !File.Exists(exe)) return null;
        var oldName = TabName(old.Tab);
        using (System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { url } })) { }
        // Espera la pestaña nueva (otra pestaña de YouTube Music distinta de la vieja).
        BrowserTab? fresh = null;
        for (var i = 0; i < 40 && fresh == null; i++)
        {
            await Task.Delay(250, ct);
            fresh = await Task.Run(() => AllTabs().FirstOrDefault(t => !SameElement(t.Tab, old.Tab)), ct);
        }
        if (fresh == null) return null;
        // Cierra la vieja con su botón (accesibilidad: no hace falta que la ventana esté al frente).
        await Task.Run(() => CloseTab(old.Tab), ct);
        Log.Write($"Música en pestaña: abrí la canción en otra pestaña y cerré «{oldName}»");
        return fresh;
    }

    static bool SameElement(AutomationElement a, AutomationElement b)
    {
        try { return Automation.Compare(a, b); }
        catch (Exception) { return false; }
    }

    /// <summary>Todas las pestañas de YouTube Music de Chrome/Edge.</summary>
    static List<BrowserTab> AllTabs()
    {
        var list = new List<BrowserTab>();
        foreach (var h in WinUi.TopLevel())
        {
            if (WinUi.ClassName(h) != "Chrome_WidgetWin_1" || WinUi.Title(h).Length == 0) continue;
            try
            {
                foreach (AutomationElement t in AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)))
                    if (Core.Commands.NameMatcher.Normalize(t.Current.Name ?? "").Contains("youtube music") || Core.Commands.NameMatcher.Normalize(t.Current.Name ?? "").Contains("music youtube"))
                        list.Add(new BrowserTab(h, t));
            }
            catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        }
        return list;
    }

    static bool CloseTab(AutomationElement tab)
    {
        try
        {
            foreach (AutomationElement b in tab.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button)))
            {
                var n = Core.Commands.NameMatcher.Normalize(b.Current.Name ?? "");
                if ((n.Contains("close") || n.Contains("cerrar")) && b.TryGetCurrentPattern(InvokePattern.Pattern, out var i)) { ((InvokePattern)i).Invoke(); return true; }
            }
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return false;
    }

    /// <summary>Pasa a esa pestaña (como hacer clic en ella).</summary>
    public static bool SelectTab(AutomationElement tab)
    {
        try
        {
            if (tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var s)) { ((SelectionItemPattern)s).Select(); return true; }
            if (tab.TryGetCurrentPattern(InvokePattern.Pattern, out var i)) { ((InvokePattern)i).Invoke(); return true; }
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { }
        return false;
    }

    public static bool IsSelected(AutomationElement tab)
    {
        try { return tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var p) && ((SelectionItemPattern)p).Current.IsSelected; }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return false; }
    }

    public static string TabName(AutomationElement tab)
    {
        try { return tab.Current.Name ?? ""; }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException) { return ""; }
    }

    /// <summary>Lleva la pestaña que se está viendo a [url] (Ctrl+L, la dirección y Enter), sin abrir otra.</summary>
    public static async Task<bool> NavigateAsync(nint h, string url, CancellationToken ct)
    {
        if (!await FocusAsync(h, ct)) return false;
        WinUi.Chord(WinUi.VK_CONTROL, WinUi.VK_L);
        await Task.Delay(200, ct);
        WinUi.Chord(WinUi.VK_CONTROL, WinUi.VK_A);
        WinUi.Type(url);
        await Task.Delay(120, ct);
        WinUi.Press(WinUi.VK_RETURN);
        return true;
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

    /// <summary>Espera a que la página muestre su buscador de verdad (no la barra de direcciones).</summary>
    public static async Task<bool> WaitSearchBoxAsync(nint h, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (await Task.Run(() => FindSearchBox(h), ct) != null) { await Task.Delay(300, ct); return true; }
            await Task.Delay(300, ct);
        }
        return false;
    }

    /// <summary>¿Quedó sonando OTRA canción? (la dirección pasa a un «/watch» distinto de [before]). Espera hasta [timeout].</summary>
    public static async Task<bool> NowPlayingAsync(nint h, string before, TimeSpan timeout, CancellationToken ct)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            var now = await Task.Run(() => Url(h), ct);
            if (now.Contains("/watch", StringComparison.Ordinal) && now != before) return true;
            await Task.Delay(250, ct);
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
        if (await TypeSearchAsync(h, query, ct)) return true;
        return await SearchWithoutKeyboardAsync(h, query, ct);
    }

    /// <summary>
    /// Sin teclado (Windows no dejó escribirle): pone el texto en el buscador con la accesibilidad y manda
    /// Enter como mensaje a la página. No hace falta que la ventana esté al frente.
    /// </summary>
    static async Task<bool> SearchWithoutKeyboardAsync(nint h, string query, CancellationToken ct)
    {
        var box = await Task.Run(() => FindSearchBox(h), ct);
        if (box == null) { Log.Write("Música: no encontré el buscador para escribir sin teclado"); return false; }
        try
        {
            if (!box.TryGetCurrentPattern(ValuePattern.Pattern, out var vp)) return false;
            try { box.SetFocus(); } catch (Exception) { }
            ((ValuePattern)vp).SetValue(query);
            await Task.Delay(150, ct);
            var page = WinUi.Child(h, "Chrome_RenderWidgetHostHWND");
            if (page == 0) page = h;
            WinUi.PostKey(page, WinUi.VK_RETURN, '\r');
            Log.Write("Música: escribí la búsqueda sin teclado (accesibilidad + Enter por mensaje)");
            return true;
        }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            Log.Write("Música: no pude escribir sin teclado: " + e.Message);
            return false;
        }
    }

    static string BoxValue(AutomationElement? box)
    {
        try { return box != null && box.TryGetCurrentPattern(ValuePattern.Pattern, out var v) ? ((ValuePattern)v).Current.Value ?? "" : ""; }
        catch (Exception) { return ""; }
    }

    /// <summary>Con el teclado, como una persona. false si el texto no llegó al buscador.</summary>
    static async Task<bool> TypeSearchAsync(nint h, string query, CancellationToken ct)
    {
        if (!await FocusAsync(h, ct)) { Log.Write("Música: Windows no dejó traer la ventana al frente para escribir"); return false; }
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
        // ¿Llegó lo tecleado? (si el buscador no se puede leer, se confía en el teclado)
        var readable = false;
        try { readable = box != null && box.TryGetCurrentPattern(ValuePattern.Pattern, out _); } catch (Exception) { }
        if (readable && !BoxValue(box).Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            Log.Write($"Música: lo tecleado no llegó al buscador (enviados {WinUi.LastSent}, frente «{WinUi.Title(WinUi.Foreground())}»)");
            return false;
        }
        WinUi.Press(WinUi.VK_RETURN);
        return true;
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
                if ((name.Contains("address", StringComparison.OrdinalIgnoreCase) || name.Contains("direcci", StringComparison.OrdinalIgnoreCase))
                    && e.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) return ((ValuePattern)v).Current.Value;
            }
        }
        catch (Exception) { }
        return "";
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
                if (name.Contains("address", StringComparison.OrdinalIgnoreCase) || name.Contains("direcci", StringComparison.OrdinalIgnoreCase)) continue;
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
