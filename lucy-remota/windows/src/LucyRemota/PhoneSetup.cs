using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;

namespace LucyRemota;

/// <summary>
/// «Dar todos los permisos al teléfono»: con el teléfono conectado por USB (depuración USB
/// activada), le da a Sara y a Lucy todos los permisos de una vez con adb, incluido el acceso total
/// para que se vuelvan a prender solas la Accesibilidad y las notificaciones. adb (Platform Tools de
/// Google, gratis) se baja solo la primera vez.
/// </summary>
static class PhoneSetup
{
#if LINUX
    const string ToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-linux.zip";
    const string AdbName = "adb";
#else
    const string ToolsUrl = "https://dl.google.com/android/repository/platform-tools-latest-windows.zip";
    const string AdbName = "adb.exe";
#endif

    static readonly string[] Packages = ["com.sara.assistant", "com.lucyremota.emisor"];

    static readonly string[] Runtime =
    [
        "RECORD_AUDIO", "CAMERA", "READ_CONTACTS", "POST_NOTIFICATIONS", "ACCESS_COARSE_LOCATION", "ACCESS_FINE_LOCATION",
        "CALL_PHONE", "READ_CALENDAR", "BLUETOOTH_CONNECT", "BLUETOOTH_SCAN", "READ_PHONE_STATE", "ANSWER_PHONE_CALLS",
    ];

    static readonly string[] AppOps =
    [
        "ACCESS_RESTRICTED_SETTINGS", "SYSTEM_ALERT_WINDOW", "WRITE_SETTINGS", "GET_USAGE_STATS", "RUN_IN_BACKGROUND",
        "RUN_ANY_IN_BACKGROUND", "SCHEDULE_EXACT_ALARM", "REQUEST_INSTALL_PACKAGES",
    ];

    /// <summary>Hace todo y devuelve el resumen para mostrar.</summary>
    public static async Task<string> GrantAllAsync(Action<string> progress)
    {
        var adb = await EnsureAdbAsync(progress);
        progress("Buscando el teléfono…");
        var devices = (await Run(adb, "devices")).Split('\n').Skip(1).Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (devices.Count == 0)
            return "No encontré el teléfono.\n\n1. Conectalo por cable USB.\n2. En el teléfono: Opciones de desarrollador › Depuración USB (en Xiaomi/POCO también «Depuración USB (ajustes de seguridad)»).\n3. Volvé a tocar este botón.";
        if (devices.All(d => d.EndsWith("unauthorized")))
            return "El teléfono está conectado pero falta aceptar el aviso «¿Permitir depuración USB?». Tocá «Permitir» en el teléfono y volvé a tocar este botón.";
        if (devices.Count(d => d.EndsWith("\tdevice")) > 1) return "Hay más de un teléfono conectado: dejá sólo uno.";

        var report = new List<string>();
        var blockedBySecurity = false;
        var accessibility = (await Shell(adb, "settings get secure enabled_accessibility_services")).Trim();
        var services = accessibility is "" or "null" ? new List<string>() : accessibility.Split(':').ToList();
        foreach (var pkg in Packages)
        {
            if (!(await Shell(adb, $"pm list packages {pkg}")).Contains("package:" + pkg)) continue;
            var name = pkg.StartsWith("com.sara") ? "Sara" : "Lucy";
            progress($"Dando permisos a {name}…");
            var ok = 0;
            var failed = new List<string>();
            async Task Do(string label, string cmd)
            {
                var r = await Shell(adb, cmd);
                if (r.Contains("Exception") || r.Contains("Error") || r.Contains("not allowed"))
                {
                    failed.Add(label);
                    if (r.Contains("USB debugging") || r.Contains("ajustes de seguridad")) blockedBySecurity = true;
                }
                else ok++;
            }
            await Do("acceso total", $"pm grant {pkg} android.permission.WRITE_SECURE_SETTINGS");
            foreach (var p in Runtime) await Do(p, $"pm grant {pkg} android.permission.{p}");
            foreach (var op in AppOps) await Do(op, $"appops set {pkg} {op} allow");
            await Do("batería", $"dumpsys deviceidle whitelist +{pkg}");
            await Do("notificaciones", $"cmd notification allow_listener {pkg}/{pkg}.media.SaraNotificationListener");
            await Do("no molestar", $"cmd notification allow_dnd {pkg}");
            var service = $"{pkg}/{pkg}.apps.SaraAccessibilityService";
            if (!services.Contains(service)) services.Add(service);
            report.Add(failed.Count == 0 ? $"✔ {name}: todo listo ({ok} permisos)." : $"• {name}: {ok} permisos dados; Android no dejó: {string.Join(", ", failed)}.");
        }
        if (report.Count == 0) return "En el teléfono no están instaladas ni Sara ni Lucy.";
        progress("Prendiendo la Accesibilidad…");
        await Shell(adb, $"settings put secure enabled_accessibility_services {string.Join(':', services)}");
        await Shell(adb, "settings put secure accessibility_enabled 1");
        var text = string.Join("\n", report) + "\n\nYa podés desconectar el cable. Desde ahora, si el teléfono apaga la Accesibilidad (por ejemplo al actualizar), se vuelve a prender sola.";
        if (blockedBySecurity)
            text += "\n\nXiaomi/POCO bloqueó algunos: en Opciones de desarrollador activá «Depuración USB (ajustes de seguridad)» y volvé a tocar el botón.";
        return text;
    }

    static async Task<string> EnsureAdbAsync(Action<string> progress)
    {
        var dir = Path.Combine(Paths.Data, "platform-tools");
        var adb = Path.Combine(dir, AdbName);
        if (File.Exists(adb)) return adb;
#if LINUX
        // El adb del sistema (paquete «adb» o «android-tools-adb»), si está.
        if (Linux.Sh.Has("adb")) return "adb";
#endif
        progress("Bajando las herramientas de Android (una sola vez, ~10 MB)…");
        var zip = Path.Combine(Paths.Data, "platform-tools.zip");
        using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) })
        await using (var file = File.Create(zip))
            await (await http.GetStreamAsync(ToolsUrl)).CopyToAsync(file);
        ZipFile.ExtractToDirectory(zip, Paths.Data, overwriteFiles: true);
        File.Delete(zip);
#if LINUX
        if (File.Exists(adb)) File.SetUnixFileMode(adb, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#endif
        return File.Exists(adb) ? adb : throw new FileNotFoundException("No se pudo preparar adb.");
    }

    /// <summary>Comando dentro del teléfono (texto fijo de esta clase, nunca del teléfono).</summary>
    static Task<string> Shell(string adb, string command) => Run(adb, "shell " + command);

    static async Task<string> Run(string adb, string args)
    {
        var psi = new ProcessStartInfo(adb, args) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(30_000)) { try { p.Kill(); } catch (Exception) { } return "Error: no contestó"; }
        return await output + await error;
    }
}
