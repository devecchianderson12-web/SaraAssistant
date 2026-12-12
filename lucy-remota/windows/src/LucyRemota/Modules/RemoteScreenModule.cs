using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LucyRemota.Core.Commands;
using LucyRemota.Native;

namespace LucyRemota.Modules;

/// <summary>
/// «Lucy, mostrame la PC»: el teléfono ve la pantalla y la maneja con toques.
/// SCREEN_SHARE_START dice si DualScreen ya corre en la PC (no lo abre) y su nombre;
/// si no, el teléfono pide SCREEN_FRAME (cuadros JPEG) y manda REMOTE_INPUT (toques, teclas).
/// Cuadros y toques son «quietos»: no van al historial ni quedan guardados.
/// </summary>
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
        "SCREEN_SHARE_START" => await Start(),
        "SCREEN_FRAME" => await Task.Run(() => Frame(p.Int("width") ?? 1024, p.Int("quality") ?? 45, p.Str("last")), ct),
        _ => Input(p),
    };

    // ------------------------------------------------------------ DualScreen

    /// <summary>
    /// No abre nada en la PC: sólo avisa si DualScreen ya está corriendo acá y el nombre de la PC
    /// (el de Windows, y el que tenga puesto en DualScreen si lo cambiaron) para que el teléfono abra
    /// DualScreen conectado a esta misma PC.
    /// </summary>
    static Task<Outcome> Start()
    {
        var running = Process.GetProcessesByName("DualScreen").Length > 0;
        var alias = DualScreenHostName();
        var result = new JsonObject { ["dualscreen"] = running, ["name"] = Environment.MachineName };
        if (alias != null && !alias.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)) result["alias"] = alias;
        return Task.FromResult(Outcome.Ok(running ? "Abro DualScreen en el teléfono." : "Te muestro la pantalla.", result));
    }

    /// <summary>El nombre con el que DualScreen se anuncia (lo elige el usuario en DualScreen).</summary>
    static string? DualScreenHostName()
    {
        try
        {
            var file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DualScreen", "settings.json");
            if (!File.Exists(file)) return null;
            var n = JsonNode.Parse(File.ReadAllText(file))?["HostName"]?.GetValue<string>();
            return string.IsNullOrWhiteSpace(n) ? null : n;
        }
        catch (Exception) { return null; }
    }

    // ------------------------------------------------------------ cuadros

    static readonly ImageCodecInfo Jpeg = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);

    static Rectangle Bounds => System.Windows.Forms.Screen.PrimaryScreen?.Bounds ?? System.Windows.Forms.SystemInformation.VirtualScreen;

    /// <summary>
    /// Un cuadro. [last]: la huella del último que tiene el teléfono; si la pantalla no cambió se
    /// contesta «igual» sin imagen (pantalla quieta = casi nada de datos, y lo que se mueve llega antes).
    /// </summary>
    static Outcome Frame(int width, int quality, string? last)
    {
        var b = Bounds;
        using var full = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(full))
        {
            g.CopyFromScreen(b.Left, b.Top, 0, 0, b.Size);
            DrawCursor(g, b);
        }
        var w = Math.Min(width, b.Width);
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var print = Fingerprint(full);
        if (last == print) return Outcome.Ok("", new JsonObject { ["same"] = true, ["hash"] = print, ["t"] = stamp });
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var h = (int)Math.Round(b.Height * (w / (double)b.Width));
            using var small = new Bitmap(w, h, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(small))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                g.DrawImage(full, 0, 0, w, h);
            }
            using var ms = new MemoryStream();
            using var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, (long)quality);
            small.Save(ms, Jpeg, ep);
            if (ms.Length <= 170_000)
                return Outcome.Ok("", new JsonObject
                {
                    ["image"] = Convert.ToBase64String(ms.ToArray()), ["mime"] = "image/jpeg",
                    ["width"] = w, ["height"] = h, ["screen_width"] = b.Width, ["screen_height"] = b.Height,
                    ["hash"] = print, ["t"] = stamp,
                });
            w = w * 3 / 4;
            quality = Math.Max(15, quality - 10);
        }
        return Outcome.Fail("La pantalla no entró en un mensaje.", "too_big");
    }

    /// <summary>Huella rápida de la pantalla (una muestra de píxeles en grilla): cambia si algo se movió.</summary>
    static unsafe string Fingerprint(Bitmap bmp)
    {
        var data = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            ulong h = 1469598103934665603UL;
            var p = (byte*)data.Scan0;
            for (var y = 0; y < bmp.Height; y += 3)
            {
                var row = p + (long)y * data.Stride;
                for (var x = (y / 3) % 4; x < bmp.Width; x += 4)
                {
                    var px = row + x * 3;
                    h = (h ^ (uint)(px[0] | px[1] << 8 | px[2] << 16)) * 1099511628211UL;
                }
            }
            return h.ToString("x16");
        }
        finally { bmp.UnlockBits(data); }
    }

    [StructLayout(LayoutKind.Sequential)] struct Point32 { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct CursorInfo { public int Size, Flags; public nint Cursor; public Point32 Pos; }
    [DllImport("user32.dll")] static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] static extern bool DrawIcon(nint hdc, int x, int y, nint icon);
    [DllImport("user32.dll")] static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] static extern void mouse_event(uint flags, int dx, int dy, int data, nint extra);

    /// <summary>La captura no trae el puntero: se dibuja para que en el teléfono se vea dónde está.</summary>
    static void DrawCursor(Graphics g, Rectangle b)
    {
        try
        {
            var ci = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
            if (!GetCursorInfo(ref ci) || (ci.Flags & 1) == 0) return;
            var hdc = g.GetHdc();
            try { DrawIcon(hdc, ci.Pos.X - b.Left, ci.Pos.Y - b.Top, ci.Cursor); }
            finally { g.ReleaseHdc(hdc); }
        }
        catch (Exception) { }
    }

    // ------------------------------------------------------------ toques y teclas

    const uint LEFTDOWN = 0x02, LEFTUP = 0x04, RIGHTDOWN = 0x08, RIGHTUP = 0x10, WHEEL = 0x0800;

    static Outcome Input(Params p)
    {
        var b = Bounds;
        if (p.Int("x") is int nx && p.Int("y") is int ny)
            SetCursorPos(b.Left + (int)((long)nx * (b.Width - 1) / 10000), b.Top + (int)((long)ny * (b.Height - 1) / 10000));
        switch (p.Str("action"))
        {
            case "tap": Click(); break;
            case "double": Click(); Thread.Sleep(40); Click(); break;
            case "right": mouse_event(RIGHTDOWN, 0, 0, 0, 0); mouse_event(RIGHTUP, 0, 0, 0, 0); break;
            case "down": mouse_event(LEFTDOWN, 0, 0, 0, 0); break;
            case "up": mouse_event(LEFTUP, 0, 0, 0, 0); break;
            case "move": break;
            case "scroll": mouse_event(WHEEL, 0, 0, (p.Int("amount") ?? -1) * 120, 0); break;
            case "text": WinUi.Type(p.Str("text") ?? ""); break;
            case "key": PressKey(p.Str("key") ?? ""); break;
        }
        return Outcome.Ok("");
    }

    static void Click() { mouse_event(LEFTDOWN, 0, 0, 0, 0); mouse_event(LEFTUP, 0, 0, 0, 0); }

    static void PressKey(string key)
    {
        ushort vk = key switch
        {
            "enter" => 0x0D, "back" => 0x08, "esc" => 0x1B, "tab" => 0x09, "win" => 0x5B, "space" => 0x20,
            "left" => 0x25, "up" => 0x26, "right" => 0x27, "down" => 0x28, "delete" => 0x2E, _ => 0,
        };
        if (vk != 0) WinUi.Press(vk);
    }
}
