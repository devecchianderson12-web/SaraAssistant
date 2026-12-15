using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace LucyRemota.UI;

/// <summary>
/// La ventana entera de Lucy con el diseño de Jarvis (visuales/panel.html): barra de arriba con
/// pestañas, paneles con cantoneras, línea de tiempo y el engranaje de ajustes. Se dibuja con WebView2
/// y habla con la PC por mensajes: la página pide {id, cmd, args} y recibe {id, ok, data|error};
/// la PC avisa con {evento, ...}. Sólo carga la página local (https://lucy.visuales/), sin internet.
/// </summary>
sealed class PanelView : Panel
{
    readonly WebView2 web = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(7, 4, 14) };
    const string Host = "lucy.visuales";
    static readonly JsonSerializerOptions Json = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    readonly Func<string, JsonElement, Task<object?>> handler;

    /// <summary>La página cargó y ya puede recibir avisos.</summary>
    public bool IsReady { get; private set; }

    /// <summary>No hay WebView2 o la página no cargó: hay que usar la ventana clásica.</summary>
    public event Action? Failed;

    public event Action? Ready;

    public PanelView(Func<string, JsonElement, Task<object?>> handler)
    {
        this.handler = handler;
        Dock = DockStyle.Fill;
        BackColor = Color.FromArgb(7, 4, 14);
        Controls.Add(web);
    }

    /// <summary>¿Está el motor de WebView2 (viene con Edge en Windows 10/11)?</summary>
    public static bool Available()
    {
        try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (Exception) { return false; }
    }

    /// <summary>
    /// Instala WebView2 (gratis, de Microsoft; el mismo motor de Edge) cuando falta: algunos Windows 10
    /// no lo traen. Sin ser administrador queda instalado para este usuario. Sólo corre el instalador si
    /// está firmado por Microsoft.
    /// </summary>
    public static async Task<bool> InstallAsync()
    {
        var file = Path.Combine(Paths.Data, "MicrosoftEdgeWebview2Setup.exe");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            await File.WriteAllBytesAsync(file, await http.GetByteArrayAsync("https://go.microsoft.com/fwlink/p/?LinkId=2124703"));
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
            if (!cert.Subject.Contains("O=Microsoft Corporation", StringComparison.Ordinal) || !cert.Verify())
                throw new InvalidOperationException("el instalador no está firmado por Microsoft");
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(file, "/silent /install") { UseShellExecute = false })
                ?? throw new InvalidOperationException("no arrancó el instalador");
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            await p.WaitForExitAsync(cts.Token);
        }
        finally { try { File.Delete(file); } catch (Exception) { } }
        return Available();
    }

    public async Task StartAsync(string visual)
    {
        try
        {
            var folder = VisualView.Extract() ?? throw new InvalidOperationException("faltan las páginas");
            var env = await CoreWebView2Environment.CreateAsync(null, Path.Combine(Paths.Data, "WebView2"));
            await web.EnsureCoreWebView2Async(env);
            var core = web.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = false;
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.IsZoomControlEnabled = false;
            core.Settings.AreBrowserAcceleratorKeysEnabled = false;
            core.Settings.IsPasswordAutosaveEnabled = false;
            core.Settings.IsGeneralAutofillEnabled = false;
            core.SetVirtualHostNameToFolderMapping(Host, folder, CoreWebView2HostResourceAccessKind.Deny);
            core.NavigationStarting += (_, e) => { if (!e.Uri.StartsWith($"https://{Host}/", StringComparison.OrdinalIgnoreCase)) e.Cancel = true; };
            core.NewWindowRequested += (_, e) => e.Handled = true;
            core.WebMessageReceived += (_, e) => _ = OnMessageAsync(e.WebMessageAsJson);
            core.NavigationCompleted += (_, e) =>
            {
                if (!e.IsSuccess) { Log.Write($"Ventana: no cargó la página ({e.WebErrorStatus})"); Failed?.Invoke(); return; }
                if (IsReady) return;
                IsReady = true;
                Ready?.Invoke();
            };
            core.ProcessFailed += (_, e) => Log.Write($"Ventana: el motor web falló ({e.ProcessFailedKind})");
            var clean = new string((visual ?? "").Where(char.IsLetterOrDigit).ToArray());
            core.Navigate($"https://{Host}/panel.html?visual={clean}");
        }
        catch (Exception e)
        {
            Log.Write($"Ventana: sin WebView2 ({e.GetType().Name}: {e.Message}); queda la ventana clásica.");
            Failed?.Invoke();
        }
    }

    async Task OnMessageAsync(string json)
    {
        int id = 0;
        object reply;
        try
        {
            using var d = JsonDocument.Parse(json);
            var root = d.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out id)) return;
            var cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() ?? "" : "";
            var args = root.TryGetProperty("args", out var a) && a.ValueKind == JsonValueKind.Object ? a.Clone() : JsonDocument.Parse("{}").RootElement.Clone();
            var data = await handler(cmd, args);
            reply = new { id, ok = true, data };
        }
        catch (JsonException) { return; }
        catch (Exception e)
        {
            Log.Write($"Ventana: {e.GetType().Name}: {e.Message}");
            reply = new { id, ok = false, error = e is UserError ? e.Message : "No se pudo: " + e.Message };
        }
        if (IsDisposed || web.CoreWebView2 == null) return;
        web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(reply, Json));
    }

    /// <summary>Un aviso para la página ({evento: "...", ...}).</summary>
    public void Push(object message)
    {
        // Antes de cargar no hace falta: la página pide todo junto al abrir («inicio»).
        if (IsReady && web.CoreWebView2 != null) web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(message, Json));
    }

    /// <summary>Para la autoprueba: corre algo en la página.</summary>
    public Task<string> RunAsync(string js) => web.CoreWebView2?.ExecuteScriptAsync(js) ?? Task.FromResult("null");

    /// <summary>El foco del teclado va a la página.</summary>
    public void FocusPage() => web.Focus();

    protected override void Dispose(bool disposing)
    {
        if (disposing) web.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Un error para mostrarle tal cual a la persona.</summary>
sealed class UserError(string message) : Exception(message);
