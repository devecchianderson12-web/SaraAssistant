using System.Diagnostics;
using LucyRemota.Core.Link;

namespace LucyRemota;

/// <summary>
/// La extensión «Lucy Remota · música invisible» (va dentro del .exe). Se escribe en la carpeta de datos
/// cada vez que arranca Lucy (así queda al día) y se instala una sola vez en Chrome o Edge
/// («Cargar descomprimida»). Con ella, Lucy cambia la canción de tu YouTube Music sin que se vea nada.
/// </summary>
static class ExtensionSetup
{
    public static string Folder => Path.Combine(Paths.Data, "extension-musica");

    /// <summary>Escribe (o actualiza) los archivos de la extensión.</summary>
    public static void Write()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var asm = typeof(ExtensionSetup).Assembly;
            foreach (var name in asm.GetManifestResourceNames().Where(n => n.StartsWith("Extension/", StringComparison.Ordinal)))
            {
                using var src = asm.GetManifestResourceStream(name)!;
                using var mem = new MemoryStream();
                src.CopyTo(mem);
                var target = Path.Combine(Folder, name["Extension/".Length..]);
                var bytes = mem.ToArray();
                if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(bytes)) continue;
                File.WriteAllBytes(target, bytes);
            }
        }
        catch (Exception e) { Log.Write("Extensión: no se pudo escribir: " + e.Message); }
    }

    /// <summary>
    /// Abre todo lo necesario para instalarla: la página de extensiones del navegador y la carpeta.
    /// Devuelve las instrucciones para mostrar (o null si no hay Chrome ni Edge).
    /// </summary>
    public static string? OpenInstall()
    {
        Write();
        var chrome = Modules.AppsModule.BrowserPath("chrome.exe");
        var edge = Modules.AppsModule.BrowserPath("msedge.exe");
        var exe = chrome ?? edge;
        if (exe == null) return null;
        var page = exe == chrome ? "chrome://extensions" : "edge://extensions";
        try { using var _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { page } }); } catch (Exception) { }
        try { using var _ = Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Folder}\"") { UseShellExecute = false }); } catch (Exception) { }
        var name = exe == chrome ? "Chrome" : "Edge";
        return $"Se abrieron las extensiones de {name} y la carpeta de la extensión. Una sola vez:\n\n" +
               "1. Activá «Modo de desarrollador» (arriba a la derecha).\n" +
               "2. Tocá «Cargar descomprimida» (o «Cargar desempaquetada»).\n" +
               $"3. Elegí esta carpeta:\n{Folder}\n\n" +
               "Listo: cuando Ajustes diga «conectada», Lucy pone la música en tu YouTube Music sin mostrar nada. " +
               "No borres esa carpeta.";
    }

    /// <summary>
    /// Si la extensión ya se usó y no está conectada (el navegador está cerrado), abre el navegador
    /// sin ninguna ventana, sólo para que la extensión despierte.
    /// </summary>
    public static async Task<bool> WakeAsync(ExtensionBridge bridge, CancellationToken ct)
    {
        if (bridge.Connected) return true;
        var which = AppSettings.Current.ExtensionBrowser;
        if (which.Length == 0) return false;
        var exe = Modules.AppsModule.BrowserPath(which == "edge" ? "msedge.exe" : "chrome.exe");
        if (exe == null) return false;
        try { using var _ = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { "--no-startup-window" } }); }
        catch (Exception) { return false; }
        return await bridge.WaitConnectedAsync(TimeSpan.FromSeconds(10), ct);
    }
}
