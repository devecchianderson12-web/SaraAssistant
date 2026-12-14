using System.Runtime.InteropServices;
using System.Text;

namespace LucyRemota.Native;

/// <summary>Ventanas abiertas, su identidad de app (AUMID) y teclado simulado.</summary>
static class WinUi
{
    delegate bool EnumProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, nint lParam);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint hWnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint hWnd, StringBuilder text, int max);
    [DllImport("user32.dll")] static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool GetWindowRect(nint hWnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(nint hWnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVariant pv);

    [StructLayout(LayoutKind.Sequential)] public struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct PropertyKey { public Guid Fmtid; public uint Pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct PropVariant { [FieldOffset(0)] public ushort Vt; [FieldOffset(8)] public nint Ptr; }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
        [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
        [PreserveSig] int Commit();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeybdInput { public ushort Vk, Scan; public uint Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion { [FieldOffset(0)] public KeybdInput Ki; [FieldOffset(0)] public MouseFiller Pad; }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseFiller { public int Dx, Dy; public uint Data, Flags, Time; public nint Extra; }

    [StructLayout(LayoutKind.Sequential)]
    struct Input { public uint Type; public InputUnion U; }

    const uint INPUT_KEYBOARD = 1, KEYEVENTF_KEYUP = 0x2, KEYEVENTF_UNICODE = 0x4;
    public const ushort VK_RETURN = 0x0D, VK_ESCAPE = 0x1B, VK_CONTROL = 0x11, VK_A = 0x41, VK_L = 0x4C;

    /// <summary>Ventanas visibles de primer nivel.</summary>
    public static List<nint> TopLevel()
    {
        var list = new List<nint>();
        EnumWindows((h, _) => { if (IsWindowVisible(h)) list.Add(h); return true; }, 0);
        return list;
    }

    public static string Title(nint h)
    {
        var sb = new StringBuilder(512);
        GetWindowText(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static string ClassName(nint h)
    {
        var sb = new StringBuilder(256);
        GetClassName(h, sb, sb.Capacity);
        return sb.ToString();
    }

    public static Rect Bounds(nint h) => GetWindowRect(h, out var r) ? r : default;

    public static bool IsForeground(nint h) => GetForegroundWindow() == h;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern nint FindWindowEx(nint parent, nint after, string? cls, string? title);

    /// <summary>La ventana hija de esa clase (por ejemplo, la página dentro de Chrome), o 0.</summary>
    public static nint Child(nint h, string cls) => FindWindowEx(h, 0, cls, null);

    [DllImport("user32.dll")] static extern nint GetAncestor(nint h, uint flags);

    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint h, out uint pid);

    /// <summary>¿Las dos ventanas son del mismo programa?</summary>
    [DllImport("user32.dll")] static extern bool IsWindow(nint h);

    /// <summary>La ventana existe y se ve (o está minimizada).</summary>
    public static bool Exists(nint h) => h != 0 && IsWindow(h) && IsWindowVisible(h);

    public static uint ProcessId(nint h) => GetWindowThreadProcessId(h, out var pid) != 0 ? pid : 0;

    public static bool SameProcess(nint a, nint b) =>
        a != 0 && b != 0 && GetWindowThreadProcessId(a, out var pa) != 0 && GetWindowThreadProcessId(b, out var pb) != 0 && pa == pb;

    /// <summary>La ventana principal a la que pertenece (la misma si ya es principal).</summary>
    public static nint Root(nint h) => h == 0 ? 0 : GetAncestor(h, 2 /* GA_ROOT */);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] static extern nint GetWindowLongPtr(nint h, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] static extern nint SetWindowLongPtr(nint h, int index, nint value);
    [DllImport("user32.dll")] static extern bool SetLayeredWindowAttributes(nint h, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] static extern bool GetLayeredWindowAttributes(nint h, out uint key, out byte alpha, out uint flags);
    const int GWL_EXSTYLE = -20;
    const nint WS_EX_LAYERED = 0x80000;
    const uint LWA_ALPHA = 0x2;

    /// <summary>
    /// Vuelve una ventana (de cualquier programa) 100 % transparente mientras dure: se puede manejar
    /// sin que se vea nada. Al terminar queda exactamente como estaba.
    /// </summary>
    public sealed class Invisible : IDisposable
    {
        readonly nint h;
        readonly nint oldEx;
        readonly bool hadAlpha;
        readonly byte oldAlpha;
        readonly uint oldKey, oldFlags;
        bool done;

        public Invisible(nint h)
        {
            this.h = h;
            oldEx = GetWindowLongPtr(h, GWL_EXSTYLE);
            if ((oldEx & WS_EX_LAYERED) != 0 && GetLayeredWindowAttributes(h, out oldKey, out oldAlpha, out oldFlags)) hadAlpha = true;
            SetWindowLongPtr(h, GWL_EXSTYLE, oldEx | WS_EX_LAYERED);
            SetLayeredWindowAttributes(h, 0, 0, LWA_ALPHA);
        }

        public void Dispose()
        {
            if (done) return;
            done = true;
            Restore(h, oldEx, hadAlpha, oldKey, oldAlpha, oldFlags);
        }
    }


    static void Restore(nint h, nint oldEx, bool hadAlpha, uint key, byte alpha, uint flags)
    {
        if (hadAlpha) SetLayeredWindowAttributes(h, key, alpha, flags);
        else SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
        SetWindowLongPtr(h, GWL_EXSTYLE, oldEx);
    }

    /// <summary>¿Está invisible (transparente del todo)?</summary>
    public static bool IsTransparent(nint h) =>
        (GetWindowLongPtr(h, GWL_EXSTYLE) & WS_EX_LAYERED) != 0 && GetLayeredWindowAttributes(h, out _, out var a, out var f) && (f & LWA_ALPHA) != 0 && a == 0;

    /// <summary>
    /// Por si Lucy se cerró de golpe con una ventana de Chrome todavía invisible: al arrancar, toda
    /// ventana de Chrome/Edge transparente del todo vuelve a verse.
    /// </summary>
    public static int RescueInvisible()
    {
        var fixedCount = 0;
        EnumWindows((h, _) =>
        {
            if (ClassName(h) == "Chrome_WidgetWin_1" && IsTransparent(h))
            {
                SetLayeredWindowAttributes(h, 0, 255, LWA_ALPHA);
                SetWindowLongPtr(h, GWL_EXSTYLE, GetWindowLongPtr(h, GWL_EXSTYLE) & ~WS_EX_LAYERED);
                fixedCount++;
            }
            return true;
        }, 0);
        return fixedCount;
    }

    /// <summary>La ventana que está al frente ahora.</summary>
    public static nint Foreground() => GetForegroundWindow();

    [DllImport("user32.dll")] static extern bool IsIconic(nint hWnd);
    [DllImport("user32.dll")] static extern bool ShowWindow(nint hWnd, int cmd);

    /// <summary>¿Está minimizada?</summary>
    public static bool IsMinimized(nint h) => IsIconic(h);

    [DllImport("user32.dll")] static extern bool SetWindowPos(nint h, nint after, int x, int y, int cx, int cy, uint flags);

    /// <summary>La manda al fondo, detrás de todas, sin activarla.</summary>
    public static void SendToBack(nint h) => SetWindowPos(h, 1 /* HWND_BOTTOM */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 /* NOSIZE|NOMOVE|NOACTIVATE */);

    /// <summary>La muestra (si estaba minimizada) sin activarla: queda detrás de la que está al frente.</summary>
    public static void ShowQuiet(nint h) => ShowWindow(h, 4 /* SW_SHOWNOACTIVATE */);

    /// <summary>La minimiza sin activarla (no roba el foco).</summary>
    public static void MinimizeQuiet(nint h) => ShowWindow(h, 7 /* SW_SHOWMINNOACTIVE */);

    /// <summary>
    /// Manda una tecla a la ventana por mensaje (sin traerla al frente): la recibe aunque esté detrás de
    /// otras o minimizada. Sirve para Enter en un campo de texto que ya tiene el foco de la página.
    /// </summary>
    public static void PostKey(nint h, ushort vk, char? ch = null)
    {
        PostMessage(h, 0x0100 /* WM_KEYDOWN */, vk, 1);
        if (ch != null) PostMessage(h, 0x0102 /* WM_CHAR */, ch.Value, 1);
        PostMessage(h, 0x0101 /* WM_KEYUP */, vk, unchecked((nint)0xC0000001));
    }

    /// <summary>Escribe una letra por mensaje (sin traer la ventana al frente).</summary>
    public static void PostChar(nint h, char c) => PostMessage(h, 0x0102 /* WM_CHAR */, c, 1);

    [DllImport("user32.dll")] static extern bool PostMessage(nint hWnd, uint msg, nint wParam, nint lParam);

    /// <summary>Cierra la ventana como con la X.</summary>
    public static void Close(nint h) => PostMessage(h, 0x0010 /* WM_CLOSE */, 0, 0);

    /// <summary>Identidad de app de la ventana (la de una app web instalada: «Chrome._crx_…»).</summary>
    public static string? AppId(nint h)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(h, ref iid, out var store) != 0 || store == null) return null;
        try
        {
            var key = new PropertyKey { Fmtid = new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Pid = 5 };
            if (store.GetValue(ref key, out var pv) != 0) return null;
            try { return pv.Vt == 31 && pv.Ptr != 0 ? Marshal.PtrToStringUni(pv.Ptr) : null; }
            finally { PropVariantClear(ref pv); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    static Input Key(ushort vk, ushort scan, uint flags) => new() { Type = INPUT_KEYBOARD, U = new InputUnion { Ki = new KeybdInput { Vk = vk, Scan = scan, Flags = flags } } };

    /// <summary>Cuántos eventos aceptó Windows en el último envío (0 = bloqueado).</summary>
    public static uint LastSent { get; private set; }

    static void Send(params Input[] inputs) => LastSent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());

    public static void Press(ushort vk) => Send(Key(vk, 0, 0), Key(vk, 0, KEYEVENTF_KEYUP));

    public static void Chord(ushort modifier, ushort vk) =>
        Send(Key(modifier, 0, 0), Key(vk, 0, 0), Key(vk, 0, KEYEVENTF_KEYUP), Key(modifier, 0, KEYEVENTF_KEYUP));

    /// <summary>Escribe texto tal cual (con tildes y eñes), sin depender de la distribución del teclado.</summary>
    public static void Type(string text)
    {
        var inputs = new List<Input>();
        foreach (var ch in text)
        {
            inputs.Add(Key(0, ch, KEYEVENTF_UNICODE));
            inputs.Add(Key(0, ch, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }
        if (inputs.Count > 0) Send(inputs.ToArray());
    }
}

/// <summary>Carpetas conocidas de Windows («Archivos de programa»…) por su identificador.</summary>
static class KnownFolders
{
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPStruct)] Guid id, uint flags, nint token, out nint path);

    public static string? Path(Guid id)
    {
        if (SHGetKnownFolderPath(id, 0, 0, out var p) != 0) return null;
        try { return System.Runtime.InteropServices.Marshal.PtrToStringUni(p); }
        finally { System.Runtime.InteropServices.Marshal.FreeCoTaskMem(p); }
    }
}
