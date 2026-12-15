using System.Diagnostics;
using LucyRemota.Core.Commands;

namespace LucyRemota.Modules;

/// <summary>Avisos que el teléfono manda para mostrar en la PC (la ventana los muestra en la bandeja).</summary>
static class PcNotices
{
    public static event Action<string, string>? Shown;
    public static bool Show(string title, string text)
    {
        var h = Shown;
        if (h == null) return false;
        h(title, text);
        return true;
    }
}

/// <summary>Atajos para declarar intenciones y abrir cosas de forma controlada.</summary>
static class M
{
    public static Dictionary<string, ParamSpec> P(params (string name, ParamSpec spec)[] ps) => ps.ToDictionary(p => p.name, p => p.spec);

    /// <summary>
    /// Abre un destino fijo (una dirección ms-settings:, una carpeta conocida, una URL armada acá).
    /// Nunca se arma con texto del teléfono sin validar: los módulos sólo pasan destinos de su lista
    /// o URLs https con el texto codificado.
    /// </summary>
    public static void ShellOpen(string target, string? args = null)
    {
#if LINUX
        // Linux: el programa predeterminado (xdg-open). «explorer.exe "carpeta"» abre la carpeta.
        var what = target == "explorer.exe" && args != null ? args.Trim('"') : target;
        if (!Linux.Sh.Open(what)) throw new InvalidOperationException("no encontré con qué abrirlo (falta xdg-utils)");
        return;
#endif
        var psi = new ProcessStartInfo(target) { UseShellExecute = true };
        if (args != null) psi.Arguments = args;
        using var _ = Process.Start(psi);
    }
}
