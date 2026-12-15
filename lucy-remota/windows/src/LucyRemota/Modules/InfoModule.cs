using System.Drawing;
using System.Drawing.Imaging;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Native;

namespace LucyRemota.Modules;

/// <summary>Consultas (hora, estado de la PC), capturas de pantalla y búsquedas en la web.</summary>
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

    /// <summary>Aviso en la bandeja; con pause_media, además pausa lo que suene (te están llamando).</summary>
    static async Task<Outcome> Notify(Params p)
    {
        var paused = false;
        if (p.Bool("pause_media") == true)
        {
            try
            {
                var manager = await Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                var session = manager.GetCurrentSession();
                if (session != null && session.GetPlaybackInfo().PlaybackStatus == Windows.Media.Control.GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                    paused = await session.TryPauseAsync();
            }
            catch (Exception) { }
        }
        var shown = PcNotices.Show(p.Str("title") ?? "Lucy", p.Str("text")!);
        return Outcome.Ok(shown ? "Avisé en la computadora." : "Listo.", new JsonObject { ["paused"] = paused });
    }

    /// <summary>
    /// La pantalla en JPEG chico (cabe en un mensaje del enlace, máx. ~170 KB). No se guarda en la PC.
    /// </summary>
    static Outcome Screen()
    {
        var bounds = System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? System.Windows.Forms.SystemInformation.VirtualScreen;
        using var full = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full)) g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
        var jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        foreach (var (width, quality) in new[] { (1600, 60L), (1280, 55L), (1024, 50L), (800, 45L), (640, 40L) })
        {
            var w = Math.Min(width, full.Width);
            var h = (int)Math.Round(full.Height * (w / (double)full.Width));
            using var small = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(full, 0, 0, w, h);
            }
            using var ms = new MemoryStream();
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
            small.Save(ms, jpeg, ep);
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
        var power = System.Windows.Forms.SystemInformation.PowerStatus;
        if (power.BatteryChargeStatus.HasFlag(System.Windows.Forms.BatteryChargeStatus.NoSystemBattery))
        {
            parts.Add("No tiene batería: está enchufada");
        }
        else
        {
            var pct = (int)Math.Round(power.BatteryLifePercent * 100);
            var charging = power.PowerLineStatus == System.Windows.Forms.PowerLineStatus.Online;
            parts.Add($"Tiene {pct} % de batería" + (charging ? ", cargando" : ""));
            result["battery"] = pct;
            result["charging"] = charging;
        }
        var drive = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!);
        var freeGb = drive.AvailableFreeSpace / 1_073_741_824.0;
        parts.Add($"{freeGb:0} GB libres de {drive.TotalSize / 1_073_741_824.0:0} en el disco");
        result["disk_free_gb"] = Math.Round(freeGb, 1);
        var mem = new Win32.MemoryStatusEx { Length = (uint)System.Runtime.InteropServices.Marshal.SizeOf<Win32.MemoryStatusEx>() };
        if (Win32.GlobalMemoryStatusEx(ref mem))
        {
            parts.Add($"y la memoria está usada al {mem.MemoryLoad} %");
            result["memory_load"] = (int)mem.MemoryLoad;
        }
        return Outcome.Ok(string.Join(", ", parts) + ".", result);
    }

    static Outcome Screenshot()
    {
        var bounds = System.Windows.Forms.SystemInformation.VirtualScreen;
        using var bmp = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(bmp)) g.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size);
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Lucy Remota");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"Captura {DateTime.Now:yyyy-MM-dd HH.mm.ss}.png");
        bmp.Save(file, ImageFormat.Png);
        return Outcome.Ok("Listo, saqué una captura. Está en Imágenes, carpeta Lucy Remota.", new JsonObject { ["path"] = file });
    }

    static Outcome Search(string query)
    {
        M.ShellOpen("https://www.google.com/search?q=" + Uri.EscapeDataString(query));
        return Outcome.Ok($"Te busqué «{query}» en Google.");
    }
}
