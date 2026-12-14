using System.Runtime.InteropServices;

namespace LucyRemota;

/// <summary>
/// Lucy maneja la PC sola: mouse y teclado, como una persona. Las posiciones vienen de la última captura
/// de pantalla que vio (x e y de 0 a 1000: 0,0 arriba a la izquierda; 1000,1000 abajo a la derecha).
/// Si movés el mouse mientras Lucy trabaja, se frena (vos mandás).
/// </summary>
static partial class PcControl
{
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetCursorPos(int x, int y);

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput { public int Dx, Dy; public int Data; public uint Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseEvent { public uint Type; public MouseInput Mi; }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint count, MouseEvent[] inputs, int size);

    /// <summary>Cuántos eventos del mouse aceptó Windows la última vez (0 = bloqueado).</summary>
    public static uint LastSent { get; private set; }

    static void mouse_event(uint flags, int dx, int dy, int data, nuint extra) =>
        LastSent = SendInput(1, [new MouseEvent { Type = 0 /* INPUT_MOUSE */, Mi = new MouseInput { Dx = dx, Dy = dy, Data = data, Flags = flags } }], Marshal.SizeOf<MouseEvent>());

    [LibraryImport("user32.dll")]
    private static partial void keybd_event(byte vk, byte scan, uint flags, nuint extra);

    const uint LeftDown = 0x02, LeftUp = 0x04, RightDown = 0x08, RightUp = 0x10, Wheel = 0x0800;
    const uint KeyUp = 0x02, Extended = 0x01;

    /// <summary>Dónde dejó Lucy el mouse la última vez (para saber si lo movió la persona).</summary>
    static Point? lastPut;

    /// <summary>true si la persona movió el mouse desde la última acción de Lucy: se frena.</summary>
    public static bool PersonTookOver()
    {
        if (lastPut is not { } p) return false;
        var c = Cursor.Position;
        return Math.Abs(c.X - p.X) > 40 || Math.Abs(c.Y - p.Y) > 40;
    }

    /// <summary>Empieza un pedido nuevo: no cuenta lo que se movió el mouse antes.</summary>
    public static void NewTask() => lastPut = null;

    public static Point ToScreen(double nx, double ny)
    {
        var b = ScreenEye.LastBounds ?? Screen.PrimaryScreen!.Bounds;
        nx = Math.Clamp(nx, 0, 1000);
        ny = Math.Clamp(ny, 0, 1000);
        return new Point(b.Left + (int)Math.Round(nx / 1000.0 * (b.Width - 1)), b.Top + (int)Math.Round(ny / 1000.0 * (b.Height - 1)));
    }

    public static void Move(Point p)
    {
        SetCursorPos(p.X, p.Y);
        lastPut = p;
    }

    public static async Task ClickAsync(Point p, bool right = false, bool twice = false)
    {
        Move(p);
        await Task.Delay(60);
        for (var i = 0; i < (twice ? 2 : 1); i++)
        {
            mouse_event(right ? RightDown : LeftDown, 0, 0, 0, 0);
            await Task.Delay(30);
            mouse_event(right ? RightUp : LeftUp, 0, 0, 0, 0);
            if (twice) await Task.Delay(70);
        }
    }

    public static async Task ScrollAsync(Point? at, bool down, int steps)
    {
        if (at is { } p) Move(p);
        steps = Math.Clamp(steps, 1, 20);
        for (var i = 0; i < steps; i++) { mouse_event(Wheel, 0, 0, down ? -120 : 120, 0); await Task.Delay(40); }
    }

    public static void TypeText(string text) => Native.WinUi.Type(text);

    static readonly Dictionary<string, byte> Names = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = 0x11, ["control"] = 0x11, ["shift"] = 0x10, ["mayus"] = 0x10, ["alt"] = 0x12, ["win"] = 0x5B, ["windows"] = 0x5B,
        ["enter"] = 0x0D, ["intro"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B,
        ["backspace"] = 0x08, ["retroceso"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["supr"] = 0x2E, ["space"] = 0x20, ["espacio"] = 0x20,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27, ["arriba"] = 0x26, ["abajo"] = 0x28, ["izquierda"] = 0x25, ["derecha"] = 0x27,
        ["home"] = 0x24, ["inicio"] = 0x24, ["end"] = 0x23, ["fin"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
    };

    static readonly HashSet<byte> ExtendedKeys = [0x2E, 0x26, 0x28, 0x25, 0x27, 0x24, 0x23, 0x21, 0x22, 0x5B];

    static byte? Vk(string name)
    {
        name = name.Trim();
        if (Names.TryGetValue(name, out var vk)) return vk;
        if (name.Length == 1 && char.IsAsciiLetterOrDigit(name[0])) return (byte)char.ToUpperInvariant(name[0]);
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name[1..], out var f) && f is >= 1 and <= 12) return (byte)(0x6F + f);
        return null;
    }

    /// <summary>Atajos como «ctrl+s», «alt+tab», «enter», «win+d». null si alguna tecla no existe.</summary>
    public static string? PressKeys(string combo)
    {
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length is 0 or > 4) return null;
        var vks = new List<byte>();
        foreach (var part in parts)
            if (Vk(part) is { } v) vks.Add(v); else return null;
        foreach (var v in vks) keybd_event(v, 0, ExtendedKeys.Contains(v) ? Extended : 0, 0);
        for (var i = vks.Count - 1; i >= 0; i--) keybd_event(vks[i], 0, KeyUp | (ExtendedKeys.Contains(vks[i]) ? Extended : 0), 0);
        return string.Join("+", parts);
    }
}
