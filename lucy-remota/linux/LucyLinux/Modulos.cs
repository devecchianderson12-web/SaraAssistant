using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using LucyRemota.Core.Commands;
using LucyRemota.Linux;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace LucyRemota.Modules;

/// <summary>
/// Volumen del sistema en cualquier Linux: PipeWire (wpctl), PulseAudio (pactl) o ALSA (amixer).
/// </summary>
static class Volumen
{
    enum Via { Wpctl, Pactl, Amixer, Nada }
    static Via? via;

    static Via Cual() => via ??= Sh.Has("wpctl") && Sh.Run("wpctl", "get-volume", "@DEFAULT_AUDIO_SINK@").ok ? Via.Wpctl
        : Sonido.HayPulse ? Via.Pactl
        : Sh.Has("amixer") ? Via.Amixer : Via.Nada;

    /// <summary>(nivel 0–100, silenciado). null si no hay cómo saberlo.</summary>
    public static (int level, bool muted)? Leer()
    {
        switch (Cual())
        {
            case Via.Wpctl:
            {
                var o = Sh.Run("wpctl", "get-volume", "@DEFAULT_AUDIO_SINK@").output;
                var m = Regex.Match(o, @"Volume:\s*([\d.]+)");
                if (!m.Success) return null;
                return ((int)Math.Round(double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 100), o.Contains("MUTED"));
            }
            case Via.Pactl:
            {
                var v = Regex.Match(Sh.Run("pactl", "get-sink-volume", "@DEFAULT_SINK@").output, @"(\d+)%");
                var mute = Sh.Run("pactl", "get-sink-mute", "@DEFAULT_SINK@").output;
                return v.Success ? (int.Parse(v.Groups[1].Value), Regex.IsMatch(mute, @":\s*(yes|sí|si)\b")) : null;
            }
            case Via.Amixer:
                foreach (var ctl in new[] { "Master", "PCM", "Speaker" })
                {
                    var o = Sh.Run("amixer", "get", ctl).output;
                    var m = Regex.Match(o, @"\[(\d+)%\](?:.*?\[(on|off)\])?");
                    if (m.Success) { control = ctl; return (int.Parse(m.Groups[1].Value), m.Groups[2].Value == "off"); }
                }
                return null;
        }
        return null;
    }

    static string control = "Master";

    public static bool Poner(int level)
    {
        level = Math.Clamp(level, 0, 100);
        return Cual() switch
        {
            Via.Wpctl => Sh.Run("wpctl", "set-volume", "@DEFAULT_AUDIO_SINK@", (level / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).ok,
            Via.Pactl => Sh.Run("pactl", "set-sink-volume", "@DEFAULT_SINK@", level + "%").ok,
            Via.Amixer => Sh.Run("amixer", "-q", "set", control, level + "%").ok,
            _ => false,
        };
    }

    public static bool Silenciar(bool on) => Cual() switch
    {
        Via.Wpctl => Sh.Run("wpctl", "set-mute", "@DEFAULT_AUDIO_SINK@", on ? "1" : "0").ok,
        Via.Pactl => Sh.Run("pactl", "set-sink-mute", "@DEFAULT_SINK@", on ? "1" : "0").ok,
        Via.Amixer => Sh.Run("amixer", "-q", "set", control, on ? "mute" : "unmute").ok,
        _ => false,
    };
}

/// <summary>Volumen y silencio (mismas órdenes que en Windows).</summary>
sealed class AudioModule : ISkillModule
{
    public string Name => "audio";

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("SET_VOLUME", "audio", "Cambia el volumen general: a un nivel (0–100) o sube/baja puntos.", Risk.Change,
            M.P(("level", new(ParamType.Int, Min: 0, Max: 100)), ("delta", new(ParamType.Int, Min: -100, Max: 100))), OneOf: ["level", "delta"]),
        new("MUTE_AUDIO", "audio", "Silencia o quita el silencio.", Risk.Change, M.P(("muted", new(ParamType.Bool, Required: true)))),
        new("GET_VOLUME", "audio", "Dice el volumen actual.", Risk.Info),
    ];

    public Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct) => Task.Run(() =>
    {
        if (Volumen.Leer() is not { } now) return Outcome.Fail("No encontré cómo manejar el volumen (falta wpctl, pactl o amixer).", "unsupported");
        switch (intent)
        {
            case "SET_VOLUME":
            {
                var before = now.level;
                var target = Math.Clamp(p.Int("level") ?? before + p.Int("delta")!.Value, 0, 100);
                if (!Volumen.Poner(target)) return Outcome.Fail("El sistema no cambió el volumen.");
                if (now.muted && target > 0) Volumen.Silenciar(false);
                var after = Volumen.Leer()?.level ?? target;
                var msg = p.Has("level") ? $"Listo, volumen al {after} %."
                    : after > before ? $"Listo, subí el volumen al {after} %."
                    : after < before ? $"Listo, bajé el volumen al {after} %."
                    : after >= 100 ? "Ya está al máximo." : after <= 0 ? "Ya está al mínimo." : $"El volumen quedó al {after} %.";
                return Outcome.Ok(msg, new JsonObject { ["level"] = after, ["previous"] = before });
            }
            case "MUTE_AUDIO":
                var on = p.Bool("muted")!.Value;
                if (!Volumen.Silenciar(on)) return Outcome.Fail(on ? "El sistema no la silenció." : "El sistema no quitó el silencio.");
                return Outcome.Ok(on ? "Listo, silencié la computadora." : $"Listo, volvió el sonido (volumen al {Volumen.Leer()?.level ?? now.level} %).", new JsonObject { ["muted"] = on });
            default:
                return Outcome.Ok(now.muted ? $"Está silenciada (volumen al {now.level} %)." : $"El volumen está al {now.level} %.",
                    new JsonObject { ["level"] = now.level, ["muted"] = now.muted });
        }
    }, ct);
}

/// <summary>
/// Sistema: páginas de configuración y carpetas, bloquear, pantalla, brillo, ventanas, suspender,
/// apagar y reiniciar. Prueba lo que haya en cada distribución (con systemd o sin él, como antiX).
/// </summary>
sealed class SystemModule : ISkillModule
{
    public string Name => "system";

    /// <summary>Lo que se abre para cada página: el primer programa instalado de la lista (o una carpeta).</summary>
    static readonly Dictionary<string, (string label, string[][] tries)> Pages = new()
    {
        ["settings"] = ("la configuración", Settings()),
        ["explorer"] = ("el administrador de archivos", [["@home"]]),
        ["this_pc"] = ("los discos de la computadora", [["xdg-open", "computer:///"], ["@home"]]),
        ["downloads"] = ("Descargas", [["@descargas"]]),
        ["documents"] = ("Documentos", [["@documentos"]]),
        ["pictures"] = ("Imágenes", [["@imagenes"]]),
        ["music"] = ("Música", [["@musica"]]),
        ["videos"] = ("Videos", [["@videos"]]),
        ["desktop"] = ("el Escritorio", [["@escritorio"]]),
        ["recycle_bin"] = ("la Papelera", [["gio", "open", "trash:///"], ["@papelera"]]),
        ["task_manager"] = ("el monitor del sistema", [["gnome-system-monitor"], ["mate-system-monitor"], ["xfce4-taskmanager"], ["plasma-systemmonitor"], ["ksysguard"], ["lxtask"], ["qps"], ["x-terminal-emulator", "-e", "htop"], ["x-terminal-emulator", "-e", "top"]]),
        ["control_panel"] = ("el centro de control", Settings()),
        ["bluetooth"] = ("la configuración de Bluetooth", [["gnome-control-center", "bluetooth"], ["blueman-manager"], ["systemsettings", "kcm_bluetooth"], ["blueberry"]]),
        ["wifi"] = ("la configuración de Wi-Fi", [["gnome-control-center", "wifi"], ["nm-connection-editor"], ["cmst"], ["connman-gtk"], ["systemsettings", "kcm_networkmanagement"], ["ceni"]]),
        ["network"] = ("la configuración de red", [["gnome-control-center", "network"], ["nm-connection-editor"], ["cmst"], ["connman-gtk"], ["systemsettings", "kcm_networkmanagement"], ["ceni"]]),
        ["sound"] = ("la configuración de sonido", [["gnome-control-center", "sound"], ["pavucontrol"], ["pavucontrol-qt"], ["systemsettings", "kcm_pulseaudio"], ["mate-volume-control"], ["x-terminal-emulator", "-e", "alsamixer"]]),
        ["display"] = ("la configuración de pantalla", [["gnome-control-center", "display"], ["cinnamon-settings", "display"], ["xfce4-display-settings"], ["mate-display-properties"], ["systemsettings", "kcm_kscreen"], ["arandr"], ["lxrandr"]]),
        ["apps"] = ("los programas instalados", [["gnome-software"], ["mintinstall"], ["plasma-discover"], ["synaptic-pkexec"], ["synaptic"]]),
        ["updates"] = ("las actualizaciones", [["update-manager"], ["mintupdate"], ["gnome-software", "--mode=updates"], ["plasma-discover", "--mode", "update"], ["synaptic-pkexec"]]),
        ["notifications"] = ("las notificaciones", [["gnome-control-center", "notifications"], ["xfce4-notifyd-config"], ["systemsettings", "kcm_notifications"]]),
        ["personalization"] = ("la apariencia", [["gnome-control-center", "background"], ["cinnamon-settings", "themes"], ["xfce4-appearance-settings"], ["mate-appearance-properties"], ["systemsettings", "kcm_lookandfeel"], ["lxappearance"]]),
        ["battery"] = ("la energía", [["gnome-control-center", "power"], ["xfce4-power-manager-settings"], ["mate-power-preferences"], ["systemsettings", "kcm_powerdevilprofilesconfig"]]),
        ["printers"] = ("las impresoras", [["system-config-printer"], ["gnome-control-center", "printers"], ["xdg-open", "http://localhost:631/"]]),
    };

    static string[][] Settings() =>
        [["gnome-control-center"], ["cinnamon-settings"], ["xfce4-settings-manager"], ["mate-control-center"], ["systemsettings"], ["lxqt-config"], ["budgie-control-center"], ["antixcc.sh"], ["control-centre"]];

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("OPEN_SYSTEM_PAGE", "system", "Abre una página de configuración o una carpeta conocida.", Risk.Change,
            M.P(("page", new(ParamType.Enum, Required: true, Options: Pages.Keys.ToList())))),
        new("LOCK_SESSION", "system", "Bloquea la computadora.", Risk.Change),
        new("SCREEN_OFF", "system", "Apaga la pantalla (se prende al mover el mouse).", Risk.Change),
        new("SET_BRIGHTNESS", "system", "Cambia el brillo (notebooks).", Risk.Change,
            M.P(("level", new(ParamType.Int, Min: 0, Max: 100)), ("delta", new(ParamType.Int, Min: -100, Max: 100))), OneOf: ["level", "delta"]),
        new("MINIMIZE_WINDOWS", "windows", "Minimiza todas las ventanas (muestra el escritorio).", Risk.Change),
        new("RESTORE_WINDOWS", "windows", "Vuelve a mostrar las ventanas minimizadas.", Risk.Change),
        new("SLEEP", "system", "¿Suspendo la computadora?", Risk.Sensitive),
        new("SHUTDOWN", "system", "¿Apago la computadora?", Risk.Sensitive, M.P(("minutes", new(ParamType.Int, Min: 1, Max: 1440)))),
        new("RESTART", "system", "¿Reinicio la computadora?", Risk.Sensitive, M.P(("minutes", new(ParamType.Int, Min: 1, Max: 1440)))),
        new("CANCEL_SHUTDOWN", "system", "Cancela un apagado o reinicio pendiente.", Risk.Change),
    ];

    /// <summary>Apagado o reinicio con tiempo: lo cuenta Lucy (no hace falta ser administrador).</summary>
    static CancellationTokenSource? pending;

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        switch (intent)
        {
            case "OPEN_SYSTEM_PAGE":
            {
                var (label, tries) = Pages[p.Str("page")!];
                return Abrir(tries) ? Outcome.Ok($"Abriendo {label}.") : Outcome.Fail($"No encontré un programa para abrir {label} en este Linux.", "unsupported");
            }
            case "LOCK_SESSION":
                return await Bloquear() ? Outcome.Ok("Listo, bloqueé la computadora.") : Outcome.Fail("No encontré cómo bloquear (instalá light-locker, xscreensaver o i3lock).", "unsupported");
            case "SCREEN_OFF":
                if (!Sh.Has("xset") || !X11.Available) return Outcome.Fail("No puedo apagar la pantalla en este escritorio.", "unsupported");
                _ = Task.Run(async () => { await Task.Delay(700); Sh.Run("xset", "dpms", "force", "off"); });
                return Outcome.Ok("Listo, apago la pantalla.");
            case "SET_BRIGHTNESS":
                return await Task.Run(() => Brillo(p), ct);
            case "MINIMIZE_WINDOWS":
                return Escritorio(true) ? Outcome.Ok("Listo, minimicé todas las ventanas.") : Outcome.Fail("No pude minimizar las ventanas (falta wmctrl o xdotool).");
            case "RESTORE_WINDOWS":
                return Escritorio(false) ? Outcome.Ok("Listo, volví a mostrar las ventanas.") : Outcome.Fail("No pude volver a mostrar las ventanas.");
            case "SLEEP":
                _ = Task.Run(async () => { await Task.Delay(1500); await Energia("suspend"); });
                return Outcome.Ok("Suspendo la computadora.");
            case "SHUTDOWN":
            case "RESTART":
            {
                var minutes = p.Int("minutes");
                var seconds = minutes is { } m ? m * 60 : 30;
                var when = minutes switch { null => "30 segundos", 1 => "un minuto", 60 => "una hora", { } x when x % 60 == 0 => $"{x / 60} horas", { } x => $"{x} minutos" };
                var what = intent == "SHUTDOWN" ? "poweroff" : "reboot";
                if (!PuedeApagar()) return Outcome.Fail("Este Linux no me deja apagar ni reiniciar sin contraseña de administrador.", "permission");
                pending?.Cancel();
                var cts = pending = new CancellationTokenSource();
                _ = Task.Run(async () =>
                {
                    try { await Task.Delay(TimeSpan.FromSeconds(seconds), cts.Token); } catch (OperationCanceledException) { return; }
                    if (!await Energia(what)) Log.Write("Apagado: el sistema no lo permitió");
                });
                if (seconds >= 120) Plataforma.Notificar("Lucy", $"La computadora se {(what == "poweroff" ? "apaga" : "reinicia")} en {when}.");
                return Outcome.Ok($"{(intent == "SHUTDOWN" ? "Apago" : "Reinicio")} la computadora en {when}. Si te arrepentís, decime «cancelá el apagado».");
            }
            default:
                if (pending is not { IsCancellationRequested: false }) return Outcome.Ok("No había ningún apagado pendiente.");
                pending.Cancel();
                pending = null;
                return Outcome.Ok("Listo, cancelé el apagado.");
        }
    }

    static bool Abrir(string[][] tries)
    {
        foreach (var t in tries)
        {
            if (t[0].StartsWith('@'))
            {
                var key = t[0][1..];
                var dir = key == "home" ? Plataforma.Inicio
                    : key == "papelera" ? Path.Combine(Plataforma.Inicio, ".local", "share", "Trash", "files")
                    : FileGuard.Folders.GetValueOrDefault(key);
                if (dir == null) continue;
                Directory.CreateDirectory(dir);
                if (Sh.Open(dir)) return true;
                continue;
            }
            if (Sh.Has(t[0]) && Sh.Start(t[0], t[1..])) return true;
        }
        return false;
    }

    static async Task<bool> Bloquear()
    {
        if (Sh.Has("loginctl") && (await Sh.RunAsync("loginctl", ["lock-session"])).ok && Sh.Has("systemctl")) return true;
        foreach (var (exe, args) in new (string, string[])[]
        {
            ("xdg-screensaver", ["lock"]), ("dm-tool", ["lock"]), ("light-locker-command", ["-l"]), ("xscreensaver-command", ["-lock"]),
            ("cinnamon-screensaver-command", ["-l"]), ("mate-screensaver-command", ["-l"]), ("xflock4", []),
        })
            if (Sh.Has(exe) && (await Sh.RunAsync(exe, args, 5000)).ok) return true;
        // Bloqueadores que se quedan abiertos hasta poner la contraseña.
        foreach (var (exe, args) in new (string, string[])[] { ("i3lock", ["-c", "07040e"]), ("slock", []), ("xlock", ["-mode", "blank"]), ("xsecurelock", []) })
            if (Sh.Has(exe) && Sh.Start(exe, args)) return true;
        return false;
    }

    static bool PuedeApagar() =>
        Sh.Has("systemctl") && Directory.Exists("/run/systemd/system") || Sh.Has("loginctl") && Directory.Exists("/run/systemd/seats")
        || Sh.Has("dbus-send") || Sh.Has("sudo");

    /// <summary>poweroff / reboot / suspend: systemd, elogind, ConsoleKit o sudo sin contraseña (antiX).</summary>
    static async Task<bool> Energia(string what)
    {
        if (Sh.Has("systemctl") && Directory.Exists("/run/systemd/system") && (await Sh.RunAsync("systemctl", [what], 15000)).ok) return true;
        if (Sh.Has("loginctl") && (await Sh.RunAsync("loginctl", [what], 15000)).ok) return true;
        if (Sh.Has("dbus-send"))
        {
            var (iface, method) = what switch { "poweroff" => ("org.freedesktop.ConsoleKit.Manager", "Stop"), "reboot" => ("org.freedesktop.ConsoleKit.Manager", "Restart"), _ => ("", "") };
            if (method.Length > 0 && (await Sh.RunAsync("dbus-send", ["--system", "--print-reply", "--dest=org.freedesktop.ConsoleKit", "/org/freedesktop/ConsoleKit/Manager", $"{iface}.{method}"], 10000)).ok) return true;
            if (what == "suspend" && (await Sh.RunAsync("dbus-send", ["--system", "--print-reply", "--dest=org.freedesktop.UPower", "/org/freedesktop/UPower", "org.freedesktop.UPower.Suspend"], 10000)).ok) return true;
        }
        var cmd = what switch { "poweroff" => "/sbin/poweroff", "reboot" => "/sbin/reboot", _ => "/usr/sbin/pm-suspend" };
        if (Sh.Has("sudo") && File.Exists(cmd) && (await Sh.RunAsync("sudo", ["-n", cmd], 15000)).ok) return true;
        return false;
    }

    static bool Escritorio(bool show)
    {
        if (Sh.Has("wmctrl") && Sh.Run("wmctrl", "-k", show ? "on" : "off").ok) return true;
        if (show && Sh.Has("xdotool")) return Sh.Run("xdotool", "key", "super+d").ok;
        return false;
    }

    static Outcome Brillo(Params p)
    {
        // brightnessctl (sin ser administrador en la mayoría), xbacklight, o el brillo «por software» de xrandr.
        if (Sh.Has("brightnessctl"))
        {
            var info = Sh.Run("brightnessctl", "-m").output.Split(',');
            if (info.Length >= 4 && int.TryParse(info[3].TrimEnd('%'), out var cur))
            {
                var target = Math.Clamp(p.Int("level") ?? cur + p.Int("delta")!.Value, 1, 100);
                if (Sh.Run("brightnessctl", "-q", "set", target + "%").ok) return Outcome.Ok($"Listo, brillo al {target} %.", new JsonObject { ["level"] = target });
            }
        }
        if (Sh.Has("xbacklight") && double.TryParse(Sh.Run("xbacklight", "-get").output.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var xb))
        {
            var target = Math.Clamp(p.Int("level") ?? (int)xb + p.Int("delta")!.Value, 1, 100);
            if (Sh.Run("xbacklight", "-set", target.ToString()).ok) return Outcome.Ok($"Listo, brillo al {target} %.", new JsonObject { ["level"] = target });
        }
        if (Sh.Has("xrandr") && X11.Available)
        {
            var outputs = Regex.Matches(Sh.Run("xrandr", "--current").output, @"^(\S+) connected", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
            var cur = Regex.Match(Sh.Run("xrandr", "--verbose", "--current").output, @"Brightness:\s*([\d.]+)");
            var now = cur.Success ? (int)(double.Parse(cur.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) * 100) : 100;
            var target = Math.Clamp(p.Int("level") ?? now + p.Int("delta")!.Value, 20, 100);
            var ok = outputs.Count > 0;
            foreach (var o in outputs) ok &= Sh.Run("xrandr", "--output", o, "--brightness", (target / 100.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)).ok;
            if (ok) return Outcome.Ok($"Listo, brillo al {target} %.", new JsonObject { ["level"] = target });
        }
        return new Outcome(Status.Error, "Esta pantalla no deja cambiar el brillo desde Linux (instalá brightnessctl).", null, "unsupported_display");
    }
}

/// <summary>Hora, estado de la PC, capturas, avisos del teléfono y búsquedas en la web.</summary>
sealed class InfoModule : ISkillModule
{
    public string Name => "info";

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("GET_TIME", "info", "Dice la hora de la computadora.", Risk.Info),
        new("GET_SYSTEM_INFO", "info", "Batería, disco y memoria de la computadora.", Risk.Info),
        new("TAKE_SCREENSHOT", "capture", "Saca una captura de toda la pantalla (se guarda en Imágenes › Lucy Remota).", Risk.Change),
        new("GET_SCREEN", "capture", "Manda al teléfono una imagen de la pantalla (para que Lucy te diga qué hay o la guarde).", Risk.Info),
        new("NOTIFY", "info", "Muestra un aviso del teléfono en la computadora (por ejemplo, quién te llama).", Risk.Change,
            M.P(("text", new(ParamType.String, Required: true, MaxLength: 200)), ("title", new(ParamType.String, MaxLength: 60)), ("pause_media", new(ParamType.Bool)))),
        new("WEB_SEARCH", "web", "Abre una búsqueda de Google en el navegador. SÓLO si la persona pide explícitamente verla en el navegador; para responder preguntas (el tiempo, datos, noticias) no se usa: se contesta hablando.", Risk.Change, M.P(("query", new(ParamType.String, Required: true, MaxLength: 200)))),
    ];

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct)
    {
        var blocked = FilePermissions.Check(intent);
        if (blocked != null) return Outcome.Fail(blocked, "permission");
        if (intent == "NOTIFY") return await Notify(p);
        return await Task.Run(() => intent switch
        {
            "GET_TIME" => Time(),
            "GET_SYSTEM_INFO" => SystemInfo(),
            "TAKE_SCREENSHOT" => Screenshot(),
            "GET_SCREEN" => Screen(),
            _ => Search(p.Str("query")!),
        }, ct);
    }

    static async Task<Outcome> Notify(Params p)
    {
        var paused = false;
        if (p.Bool("pause_media") == true && Sh.Has("playerctl"))
        {
            var (ok, status) = await Sh.RunAsync("playerctl", ["status"]);
            if (ok && status.Trim() == "Playing") paused = (await Sh.RunAsync("playerctl", ["pause"])).ok;
        }
        var shown = PcNotices.Show(p.Str("title") ?? "Lucy", p.Str("text")!);
        return Outcome.Ok(shown ? "Avisé en la computadora." : "Listo.", new JsonObject { ["paused"] = paused });
    }

    static Outcome Screen()
    {
        using var full = ScreenEye.Grab();
        if (full == null) return Outcome.Fail("No pude ver la pantalla.", "unsupported");
        foreach (var (width, quality) in new[] { (1600, 60), (1280, 55), (1024, 50), (800, 45), (640, 40) })
        {
            var w = Math.Min(width, full.Width);
            var h = (int)Math.Round(full.Height * (w / (double)full.Width));
            using var small = full.Clone(x => x.Resize(w, h));
            using var ms = new MemoryStream();
            small.SaveAsJpeg(ms, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = quality });
            if (ms.Length <= 170_000)
                return Outcome.Ok("Te mando la pantalla.", new JsonObject { ["image"] = Convert.ToBase64String(ms.ToArray()), ["mime"] = "image/jpeg", ["width"] = w, ["height"] = h });
        }
        return Outcome.Fail("La pantalla no entró en un mensaje.", "too_big");
    }

    static Outcome Time()
    {
        var now = DateTime.Now;
        var m = now.Minute switch { 0 => " en punto", 15 => " y cuarto", 30 => " y media", _ => $" y {now.Minute}" };
        var spoken = (now.Hour is 1 or 13 ? "Es la " : "Son las ") + now.Hour + m + ".";
        return Outcome.Ok(spoken, new JsonObject { ["time"] = now.ToString("HH:mm"), ["date"] = now.ToString("yyyy-MM-dd") });
    }

    static Outcome SystemInfo()
    {
        var parts = new List<string>();
        var result = new JsonObject();
        var bat = Directory.Exists("/sys/class/power_supply") ? Directory.GetDirectories("/sys/class/power_supply", "BAT*").FirstOrDefault() : null;
        if (bat == null || !File.Exists(Path.Combine(bat, "capacity"))) parts.Add("No tiene batería: está enchufada");
        else
        {
            var pct = int.TryParse(File.ReadAllText(Path.Combine(bat, "capacity")).Trim(), out var c) ? c : 0;
            var st = File.Exists(Path.Combine(bat, "status")) ? File.ReadAllText(Path.Combine(bat, "status")).Trim() : "";
            var charging = st is "Charging" or "Full";
            parts.Add($"Tiene {pct} % de batería" + (charging ? ", cargando" : ""));
            result["battery"] = pct;
            result["charging"] = charging;
        }
        var drive = new DriveInfo("/");
        var freeGb = drive.AvailableFreeSpace / 1_073_741_824.0;
        parts.Add($"{freeGb:0} GB libres de {drive.TotalSize / 1_073_741_824.0:0} en el disco");
        result["disk_free_gb"] = Math.Round(freeGb, 1);
        try
        {
            var info = File.ReadAllLines("/proc/meminfo").Select(l => l.Split(':')).Where(x => x.Length == 2)
                .ToDictionary(x => x[0], x => long.TryParse(Regex.Match(x[1], @"\d+").Value, out var v) ? v : 0);
            if (info.TryGetValue("MemTotal", out var total) && total > 0 && info.TryGetValue("MemAvailable", out var avail))
            {
                var load = (int)Math.Round(100.0 * (total - avail) / total);
                parts.Add($"y la memoria está usada al {load} %");
                result["memory_load"] = load;
            }
        }
        catch (Exception) { }
        return Outcome.Ok(string.Join(", ", parts) + ".", result);
    }

    static Outcome Screenshot()
    {
        using var img = ScreenEye.Grab();
        if (img == null) return Outcome.Fail("No pude sacar la captura.", "unsupported");
        var folder = Path.Combine(FileGuard.Folders.GetValueOrDefault("imagenes") ?? Plataforma.Inicio, "Lucy Remota");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"Captura {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
        img.SaveAsPng(file);
        return Outcome.Ok("Listo, saqué una captura. Está en Imágenes, carpeta Lucy Remota.", new JsonObject { ["path"] = file });
    }

    static Outcome Search(string query)
    {
        Sh.Open("https://www.google.com/search?q=" + Uri.EscapeDataString(query));
        return Outcome.Ok($"Te busqué «{query}» en Google.");
    }
}

/// <summary>«Lucy, mostrame la PC»: el teléfono ve la pantalla y la maneja con toques.</summary>
sealed class RemoteScreenModule : ISkillModule
{
    public string Name => "screen";

    static readonly string[] Actions = ["tap", "double", "right", "down", "move", "up", "scroll", "text", "key"];
    static readonly string[] Keys = ["enter", "back", "esc", "tab", "win", "up", "down", "left", "right", "delete", "space"];

    public IReadOnlyList<IntentSpec> Intents { get; } =
    [
        new("SCREEN_SHARE_START", "screen", "Prepara la computadora para verla y manejarla desde el teléfono.", Risk.Info),
        new("SCREEN_FRAME", "screen", "Un cuadro de la pantalla en vivo.", Risk.Info,
            M.P(("width", new(ParamType.Int, Min: 320, Max: 1920)), ("quality", new(ParamType.Int, Min: 15, Max: 85)),
                ("last", new(ParamType.String, MaxLength: 32))), Quiet: true),
        new("REMOTE_INPUT", "screen", "Un toque, arrastre, rueda o tecla en la pantalla en vivo.", Risk.Change,
            M.P(("action", new(ParamType.Enum, Required: true, Options: Actions)),
                ("x", new(ParamType.Int, Min: 0, Max: 10000)), ("y", new(ParamType.Int, Min: 0, Max: 10000)),
                ("amount", new(ParamType.Int, Min: -50, Max: 50)),
                ("text", new(ParamType.String, MaxLength: 200)),
                ("key", new(ParamType.Enum, Options: Keys))), Quiet: true),
    ];

    public async Task<Outcome> ExecuteAsync(string intent, Params p, CancellationToken ct) => intent switch
    {
        // DualScreen es sólo de Windows: acá siempre se usa la pantalla en vivo de Lucy.
        "SCREEN_SHARE_START" => Outcome.Ok("Te muestro la pantalla.", new JsonObject { ["dualscreen"] = false, ["name"] = Environment.MachineName }),
        "SCREEN_FRAME" => await Task.Run(() => Frame(p.Int("width") ?? 1024, p.Int("quality") ?? 45, p.Str("last")), ct),
        _ => await Task.Run(() => Input(p), ct),
    };

    static Outcome Frame(int width, int quality, string? last)
    {
        using var full = ScreenEye.Grab();
        if (full == null) return Outcome.Fail("No pude ver la pantalla.", "unsupported");
        DrawCursor(full);
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var print = Fingerprint(full);
        if (last == print) return Outcome.Ok("", new JsonObject { ["same"] = true, ["hash"] = print, ["t"] = stamp });
        var w = Math.Min(width, full.Width);
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var h = (int)Math.Round(full.Height * (w / (double)full.Width));
            using var small = full.Clone(x => x.Resize(w, h, KnownResamplers.Triangle));
            using var ms = new MemoryStream();
            small.SaveAsJpeg(ms, new SixLabors.ImageSharp.Formats.Jpeg.JpegEncoder { Quality = quality });
            if (ms.Length <= 170_000)
                return Outcome.Ok("", new JsonObject
                {
                    ["image"] = Convert.ToBase64String(ms.ToArray()), ["mime"] = "image/jpeg",
                    ["width"] = w, ["height"] = h, ["screen_width"] = full.Width, ["screen_height"] = full.Height,
                    ["hash"] = print, ["t"] = stamp,
                });
            w = w * 3 / 4;
            quality = Math.Max(15, quality - 10);
        }
        return Outcome.Fail("La pantalla no entró en un mensaje.", "too_big");
    }

    static string Fingerprint(Image<Rgb24> img)
    {
        ulong h = 1469598103934665603UL;
        img.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < rows.Height; y += 3)
            {
                var row = rows.GetRowSpan(y);
                for (var x = (y / 3) % 4; x < row.Length; x += 4)
                    h = (h ^ (uint)(row[x].R | row[x].G << 8 | row[x].B << 16)) * 1099511628211UL;
            }
        });
        return h.ToString("x16");
    }

    /// <summary>La captura no trae el puntero: se dibuja una flecha para verlo en el teléfono.</summary>
    static void DrawCursor(Image<Rgb24> img)
    {
        if (X11.Pointer() is not { } c) return;
        for (var y = 0; y < 18; y++)
            for (var x = 0; x <= y * 2 / 3 && x < 12; x++)
            {
                int px = c.X + x, py = c.Y + y;
                if (px < 0 || py < 0 || px >= img.Width || py >= img.Height) continue;
                var edge = x == 0 || x == y * 2 / 3 || y == 17;
                img[px, py] = edge ? new Rgb24(0, 0, 0) : new Rgb24(255, 255, 255);
            }
    }

    static Outcome Input(Params p)
    {
        if (!Sh.Has("xdotool")) return Outcome.Fail("Para manejar la PC desde el teléfono falta xdotool.", "unsupported");
        var b = X11.Bounds() ?? new System.Drawing.Rectangle(0, 0, 1920, 1080);
        if (p.Int("x") is int nx && p.Int("y") is int ny)
            Sh.Run("xdotool", "mousemove", (b.Left + (int)((long)nx * (b.Width - 1) / 10000)).ToString(), (b.Top + (int)((long)ny * (b.Height - 1) / 10000)).ToString());
        switch (p.Str("action"))
        {
            case "tap": Sh.Run("xdotool", "click", "1"); break;
            case "double": Sh.Run("xdotool", "click", "--repeat", "2", "--delay", "40", "1"); break;
            case "right": Sh.Run("xdotool", "click", "3"); break;
            case "down": Sh.Run("xdotool", "mousedown", "1"); break;
            case "up": Sh.Run("xdotool", "mouseup", "1"); break;
            case "move": break;
            case "scroll":
                var amount = p.Int("amount") ?? -1;
                Sh.Run("xdotool", "click", "--repeat", Math.Max(1, Math.Abs(amount)).ToString(), amount < 0 ? "5" : "4");
                break;
            case "text": Sh.Run("xdotool", "type", "--delay", "8", "--", p.Str("text") ?? ""); break;
            case "key":
                var key = p.Str("key") switch
                {
                    "enter" => "Return", "back" => "BackSpace", "esc" => "Escape", "tab" => "Tab", "win" => "super", "space" => "space",
                    "left" => "Left", "up" => "Up", "right" => "Right", "down" => "Down", "delete" => "Delete", _ => null,
                };
                if (key != null) Sh.Run("xdotool", "key", key);
                break;
        }
        return Outcome.Ok("");
    }
}
