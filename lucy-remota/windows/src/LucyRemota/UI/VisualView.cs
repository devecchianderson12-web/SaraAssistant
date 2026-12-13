using System.Reflection;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LucyRemota.UI;

/// <summary>
/// Los visuales de Lucy (mapa mental, anillo, galaxia, cerebro…), los mismos del teléfono: una
/// página local dibujada con WebView2 (viene con Windows 10/11 por Edge). Sin internet: la página
/// se copia a la carpeta de datos y se abre como https://lucy.visuales/. Si WebView2 no está, queda
/// la esfera ASCII de siempre.
/// </summary>
sealed class VisualView : Panel, IMeasure
{
    const string Host = "lucy.visuales";
    readonly SphereView fallback;
    WebView2? web;
    bool ready;
    readonly List<string> pending = new();
    string visual;
    string lastState = "";
    readonly System.Windows.Forms.Timer back = new() { Interval = 1800 };

    /// <summary>Se eligió otro visual dentro de la página.</summary>
    public event Action<string>? VisualChosen;

    public static readonly (string Id, string Name)[] Options =
    [
        ("mapa", "Mapa mental"), ("anillo", "Anillo de Lucy"), ("galaxia", "Galaxia"), ("cerebro", "Globo cognitivo"),
        ("cortex", "Córtex"), ("reator", "Reactor"), ("holograma", "Holograma"), ("esfera", "Esfera"), ("aura", "Aura"), ("globo", "Globo"),
    ];

    public VisualView(SphereView fallback, string visual)
    {
        this.fallback = fallback;
        this.visual = Clean(visual);
        BackColor = Theme.Card;
        Height = 320;
        fallback.Dock = DockStyle.Fill;
        Controls.Add(fallback);
        back.Tick += (_, _) => { back.Stop(); State(idleState); };
        _ = StartAsync();
    }

    public int Measure(int width) => Height;

    static string Clean(string id) => new string((id ?? "").Where(char.IsLetterOrDigit).ToArray()) is { Length: > 0 } s ? s : "mapa";

    async Task StartAsync()
    {
        try
        {
            var folder = Extract();
            if (folder == null) return;
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Paths.Data, "WebView2"));
            var w = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Theme.Card };
            Controls.Add(w);
            await w.EnsureCoreWebView2Async(env);
            var core = w.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.SetVirtualHostNameToFolderMapping(Host, folder, CoreWebView2HostResourceAccessKind.Deny);
            // Sólo la página local: nada de navegar a otro lado ni abrir ventanas.
            core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.WebMessageReceived += (_, e) => OnMessage(e.WebMessageAsJson);
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) return;
                ready = true;
                foreach (var js in pending) _ = core.ExecuteScriptAsync(js);
                pending.Clear();
                Controls.Remove(fallback);
                w.BringToFront();
            };
            web = w;
            core.Navigate($"https://{Host}/lucy.html?visual={visual}");
        }
        catch (Exception e)
        {
            // Sin WebView2 (Windows muy viejo o Edge quitado): queda la esfera.
            Log.Write($"Visual: sin WebView2 ({e.GetType().Name}: {e.Message}); queda la esfera.");
            if (web != null) { Controls.Remove(web); web.Dispose(); web = null; }
        }
    }

    /// <summary>Copia la página (que viene adentro del .exe) a la carpeta de datos.</summary>
    internal static string? Extract()
    {
        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("visuales/", StringComparison.Ordinal)).ToList();
        if (names.Count == 0) return null;
        var dir = Path.Combine(Paths.Data, "visuales");
        Directory.CreateDirectory(dir);
        foreach (var n in names)
        {
            using var s = asm.GetManifestResourceStream(n)!;
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            var bytes = ms.ToArray();
            var path = Path.Combine(dir, Path.GetFileName(n));
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes)) continue;
            File.WriteAllBytes(path, bytes);
        }
        return dir;
    }

    void OnMessage(string json)
    {
        try
        {
            using var d = JsonDocument.Parse(json);
            if (d.RootElement.TryGetProperty("tipo", out var t) && t.GetString() == "visual" && d.RootElement.TryGetProperty("id", out var id))
            {
                visual = Clean(id.GetString() ?? "");
                VisualChosen?.Invoke(visual);
            }
        }
        catch (JsonException) { }
    }

    void Js(string code)
    {
        if (web?.CoreWebView2 is { } core && ready) _ = core.ExecuteScriptAsync(code);
        else if (pending.Count < 40) pending.Add(code);
    }

    static string Q(string s) => JsonSerializer.Serialize(s);

    string idleState = "idle";

    /// <summary>Estado base: «idle» (conectada o esperando) u «offline» (sin teléfono).</summary>
    public void Idle(bool online)
    {
        idleState = online ? "idle" : "offline";
        if (!back.Enabled) State(idleState);
    }

    /// <summary>idle, listening, thinking, speaking u offline.</summary>
    public void State(string s)
    {
        if (s == lastState) return;
        lastState = s;
        Js($"lucy.estado({Q(s)})");
    }

    /// <summary>Llegó una orden: la rama del mapa mental que corresponde se enciende.</summary>
    public void Order(string intent, bool ok)
    {
        fallback.Pulse();
        State("thinking");
        Js($"lucy.accion({Q(intent)}, {(ok ? "true" : "false")})");
        Js("lucy.nivel(0.5)");
        back.Stop();
        back.Start();
    }

    public void SetVisual(string id)
    {
        visual = Clean(id);
        Js($"lucy.visual({Q(visual)})");
    }

    /// <summary>Datos del mapa mental (nombre de esta PC).</summary>
    public void Data(string pc) => Js($"lucy.datos({{pc: {Q(pc)}}})");

    /// <summary>Abre la grilla para elegir el visual (con vistas previas animadas).</summary>
    public void Choose() => Js("lucy.elegir()");

    protected override void Dispose(bool disposing)
    {
        if (disposing) { back.Dispose(); web?.Dispose(); }
        base.Dispose(disposing);
    }
}
