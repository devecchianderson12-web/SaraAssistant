using System.Runtime.InteropServices;
using LucyRemota.Linux;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Point = System.Drawing.Point;
using Rectangle = System.Drawing.Rectangle;

namespace LucyRemota;

/// <summary>
/// Lo que hay en la pantalla, para que Lucy lo vea (JPEG achicado). En X11 (la mayoría: antiX, Mint,
/// Debian con Xfce/MATE/LXDE…) se lee directo del servidor gráfico; en Wayland (GNOME/KDE nuevos) se usa
/// la herramienta de capturas que haya (grim, gnome-screenshot, spectacle).
/// </summary>
static class ScreenEye
{
    public static Rectangle? LastBounds { get; private set; }

    /// <summary>La pantalla entera a tamaño real (null si no se pudo).</summary>
    public static Image<Rgb24>? Grab() => Plataforma.EsWayland ? Wayland() ?? X11.Grab() : X11.Grab() ?? Wayland();

    public static byte[] Capture(int maxWidth = 1600)
    {
        using var img = Grab();
        if (img == null) throw new UI.UserError("No pude ver la pantalla (en Wayland instalá «grim» o «gnome-screenshot»).");
        LastBounds = new Rectangle(0, 0, img.Width, img.Height);
        if (img.Width > maxWidth) img.Mutate(x => x.Resize(maxWidth, (int)((long)img.Height * maxWidth / img.Width)));
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms, new JpegEncoder { Quality = 70 });
        return ms.ToArray();
    }

    /// <summary>Captura con la herramienta de Wayland que esté instalada.</summary>
    static Image<Rgb24>? Wayland()
    {
        var file = Path.Combine(Paths.Data, "captura.png");
        try
        {
            File.Delete(file);
            var tries = new (string exe, string[] args)[]
            {
                ("grim", [file]),
                ("gnome-screenshot", ["-f", file]),
                ("spectacle", ["-b", "-n", "-f", "-o", file]),
                ("xfce4-screenshooter", ["-f", "-s", file]),
                ("scrot", ["-o", file]),
                ("import", ["-window", "root", file]),
            };
            foreach (var (exe, args) in tries)
            {
                if (!Sh.Has(exe)) continue;
                Sh.RunAsync(exe, args, 8000).GetAwaiter().GetResult();
                if (File.Exists(file) && new FileInfo(file).Length > 0) return Image.Load<Rgb24>(file);
            }
        }
        catch (Exception e) { Log.Write("Captura: " + e.Message); }
        finally { try { File.Delete(file); } catch (Exception) { } }
        return null;
    }
}

/// <summary>Lectura de la pantalla en X11 con XGetImage (sin programas aparte).</summary>
static unsafe partial class X11
{
    const string Lib = "libX11.so.6";
    [LibraryImport(Lib)] private static partial nint XOpenDisplay(nint name);
    [LibraryImport(Lib)] private static partial int XCloseDisplay(nint d);
    [LibraryImport(Lib)] private static partial nint XDefaultRootWindow(nint d);
    [LibraryImport(Lib)] private static partial int XDefaultScreen(nint d);
    [LibraryImport(Lib)] private static partial int XDisplayWidth(nint d, int screen);
    [LibraryImport(Lib)] private static partial int XDisplayHeight(nint d, int screen);
    [LibraryImport(Lib)] private static partial nint XGetImage(nint d, nint drawable, int x, int y, uint w, uint h, nuint planeMask, int format);
    [LibraryImport(Lib)] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool XQueryPointer(nint d, nint w, out nint root, out nint child, out int rx, out int ry, out int wx, out int wy, out uint mask);

    /// <summary>Hay un servidor X (DISPLAY) al que conectarse.</summary>
    public static bool Available => Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 };

    public static Image<Rgb24>? Grab()
    {
        if (!Available) return null;
        nint d = 0;
        try
        {
            d = XOpenDisplay(0);
            if (d == 0) return null;
            var screen = XDefaultScreen(d);
            int w = XDisplayWidth(d, screen), h = XDisplayHeight(d, screen);
            var ximg = XGetImage(d, XDefaultRootWindow(d), 0, 0, (uint)w, (uint)h, nuint.MaxValue, 2 /* ZPixmap */);
            if (ximg == 0) return null;
            try
            {
                var p = (byte*)ximg;
                var data = *(byte**)(p + 16);
                var bytesPerLine = *(int*)(p + 44);
                var bpp = *(int*)(p + 48);
                if (bpp != 32 && bpp != 24) { Log.Write($"Captura: profundidad de color {bpp} no soportada"); return null; }
                var step = bpp / 8;
                var img = new Image<Rgb24>(w, h);
                img.ProcessPixelRows(rows =>
                {
                    for (var y = 0; y < h; y++)
                    {
                        var row = rows.GetRowSpan(y);
                        var src = data + (long)y * bytesPerLine;
                        for (var x = 0; x < w; x++, src += step) row[x] = new Rgb24(src[2], src[1], src[0]); // BGRA
                    }
                });
                // Una imagen toda negra: compositor que no deja leer (Wayland con XWayland).
                return img;
            }
            finally
            {
                // XDestroyImage es una macro: la función está en el propio XImage (f.destroy_image).
                var destroy = *(delegate* unmanaged<nint, int>*)((byte*)ximg + 96);
                if (destroy != null) destroy(ximg);
            }
        }
        catch (Exception e) { Log.Write("Captura X11: " + e.Message); return null; }
        finally { if (d != 0) XCloseDisplay(d); }
    }

    /// <summary>Dónde está el puntero (null si no hay X11).</summary>
    public static Point? Pointer()
    {
        if (!Available) return null;
        nint d = 0;
        try
        {
            d = XOpenDisplay(0);
            if (d == 0) return null;
            return XQueryPointer(d, XDefaultRootWindow(d), out _, out _, out var x, out var y, out _, out _, out _) ? new Point(x, y) : null;
        }
        catch (Exception) { return null; }
        finally { if (d != 0) XCloseDisplay(d); }
    }

    /// <summary>Tamaño de la pantalla (todas las pantallas juntas).</summary>
    public static Rectangle? Bounds()
    {
        if (!Available) return null;
        nint d = 0;
        try
        {
            d = XOpenDisplay(0);
            if (d == 0) return null;
            var s = XDefaultScreen(d);
            return new Rectangle(0, 0, XDisplayWidth(d, s), XDisplayHeight(d, s));
        }
        catch (Exception) { return null; }
        finally { if (d != 0) XCloseDisplay(d); }
    }
}

/// <summary>
/// Lucy maneja la PC con mouse y teclado: xdotool en X11; en Wayland, ydotool si está instalado
/// (Wayland no deja que un programa mueva el mouse de otro sin esa herramienta).
/// </summary>
static class PcControl
{
    static Point? lastPut;

    static bool UsaYdotool => Plataforma.EsWayland && Sh.Has("ydotool");

    static void Need()
    {
        if (UsaYdotool) return;
        if (!Sh.Has("xdotool")) throw new UI.UserError("Para manejar el mouse y el teclado falta instalar xdotool.");
        if (Plataforma.EsWayland && !X11.Available) throw new UI.UserError("En Wayland necesito «ydotool» para manejar el mouse y el teclado.");
    }

    static Point Cursor() => X11.Pointer() ?? lastPut ?? new Point(0, 0);

    public static bool PersonTookOver()
    {
        if (lastPut is not { } p || UsaYdotool) return false;
        var c = Cursor();
        return Math.Abs(c.X - p.X) > 40 || Math.Abs(c.Y - p.Y) > 40;
    }

    public static void NewTask() => lastPut = null;

    public static Point ToScreen(double nx, double ny)
    {
        var b = ScreenEye.LastBounds ?? X11.Bounds() ?? new Rectangle(0, 0, 1920, 1080);
        nx = Math.Clamp(nx, 0, 1000);
        ny = Math.Clamp(ny, 0, 1000);
        return new Point(b.Left + (int)Math.Round(nx / 1000.0 * (b.Width - 1)), b.Top + (int)Math.Round(ny / 1000.0 * (b.Height - 1)));
    }

    public static void Move(Point p)
    {
        Need();
        if (UsaYdotool) Sh.Run("ydotool", "mousemove", "--absolute", "-x", p.X.ToString(), "-y", p.Y.ToString());
        else Sh.Run("xdotool", "mousemove", "--sync", p.X.ToString(), p.Y.ToString());
        lastPut = p;
    }

    public static async Task ClickAsync(Point p, bool right = false, bool twice = false)
    {
        Move(p);
        await Task.Delay(60);
        if (UsaYdotool)
        {
            var code = right ? "0xC1" : "0xC0";
            for (var i = 0; i < (twice ? 2 : 1); i++) { await Sh.RunAsync("ydotool", ["click", code]); if (twice) await Task.Delay(70); }
        }
        else await Sh.RunAsync("xdotool", twice ? ["click", "--repeat", "2", "--delay", "80", right ? "3" : "1"] : ["click", right ? "3" : "1"]);
    }

    public static async Task ScrollAsync(Point? at, bool down, int steps)
    {
        if (at is { } p) Move(p);
        Need();
        steps = Math.Clamp(steps, 1, 20);
        if (UsaYdotool) await Sh.RunAsync("ydotool", ["mousemove", "-w", "--", "0", down ? (-steps).ToString() : steps.ToString()]);
        else await Sh.RunAsync("xdotool", ["click", "--repeat", steps.ToString(), "--delay", "40", down ? "5" : "4"]);
    }

    public static void TypeText(string text)
    {
        Need();
        if (UsaYdotool) Sh.RunAsync("ydotool", ["type", "--", text], 30000).GetAwaiter().GetResult();
        else Sh.RunAsync("xdotool", ["type", "--delay", "8", "--", text], 30000).GetAwaiter().GetResult();
    }

    static readonly Dictionary<string, string> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = "ctrl", ["control"] = "ctrl", ["shift"] = "shift", ["mayus"] = "shift", ["alt"] = "alt", ["win"] = "super", ["windows"] = "super", ["super"] = "super",
        ["enter"] = "Return", ["intro"] = "Return", ["return"] = "Return", ["tab"] = "Tab", ["esc"] = "Escape", ["escape"] = "Escape",
        ["backspace"] = "BackSpace", ["retroceso"] = "BackSpace", ["delete"] = "Delete", ["del"] = "Delete", ["supr"] = "Delete", ["space"] = "space", ["espacio"] = "space",
        ["up"] = "Up", ["down"] = "Down", ["left"] = "Left", ["right"] = "Right", ["arriba"] = "Up", ["abajo"] = "Down", ["izquierda"] = "Left", ["derecha"] = "Right",
        ["home"] = "Home", ["inicio"] = "Home", ["end"] = "End", ["fin"] = "End", ["pageup"] = "Prior", ["pagedown"] = "Next",
    };

    /// <summary>Códigos de Linux (input-event-codes) para ydotool.</summary>
    static readonly Dictionary<string, int> Codes = new()
    {
        ["ctrl"] = 29, ["shift"] = 42, ["alt"] = 56, ["super"] = 125, ["Return"] = 28, ["Tab"] = 15, ["Escape"] = 1, ["BackSpace"] = 14, ["Delete"] = 111,
        ["space"] = 57, ["Up"] = 103, ["Down"] = 108, ["Left"] = 105, ["Right"] = 106, ["Home"] = 102, ["End"] = 107, ["Prior"] = 104, ["Next"] = 109,
    };

    static string? Key(string name)
    {
        name = name.Trim();
        if (Names.TryGetValue(name, out var k)) return k;
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return name.ToLowerInvariant();
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name[1..], out var f) && f is >= 1 and <= 12) return "F" + f;
        return null;
    }

    static int? Code(string key)
    {
        if (Codes.TryGetValue(key, out var c)) return c;
        if (key.Length == 1)
        {
            const string row1 = "1234567890", qwerty = "qwertyuiop", asdf = "asdfghjkl", zxcv = "zxcvbnm";
            if (row1.IndexOf(key[0]) is var a and >= 0) return 2 + a;
            if (qwerty.IndexOf(key[0]) is var b and >= 0) return 16 + b;
            if (asdf.IndexOf(key[0]) is var d and >= 0) return 30 + d;
            if (zxcv.IndexOf(key[0]) is var e and >= 0) return 44 + e;
        }
        if (key.StartsWith('F') && int.TryParse(key[1..], out var f)) return f <= 10 ? 58 + f : 76 + f;
        return null;
    }

    /// <summary>Atajos como «ctrl+s», «alt+tab», «enter», «win+d». null si alguna tecla no existe.</summary>
    public static string? PressKeys(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 4) return null;
        var keys = new List<string>();
        foreach (var part in parts)
            if (Key(part) is { } k) keys.Add(k); else return null;
        Need();
        if (UsaYdotool)
        {
            var codes = keys.Select(Code).ToList();
            if (codes.Any(c => c == null)) return null;
            var args = new List<string> { "key" };
            args.AddRange(codes.Select(c => $"{c}:1"));
            args.AddRange(Enumerable.Reverse(codes).Select(c => $"{c}:0"));
            Sh.RunAsync("ydotool", args).GetAwaiter().GetResult();
        }
        else Sh.Run("xdotool", "key", "--clearmodifiers", string.Join("+", keys));
        return string.Join("+", parts);
    }
}
