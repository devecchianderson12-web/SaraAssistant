using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LucyRemota.UI;

/// <summary>
/// «Integración completa»: Lucy ocupa toda la pantalla como un juego (sin bordes, por encima de la
/// barra de tareas) y no se la puede sacar con la tecla Windows, Alt+Tab, Alt+F4, Alt+Esc, Ctrl+Esc
/// ni Ctrl+Shift+Esc. La salida es Ctrl+Alt+Supr (Windows no deja que ningún programa lo bloquee):
/// con sólo apretarlo Lucy vuelve a su ventana normal (lo ve por el teclado y porque Windows pasa a
/// la pantalla segura); también si se abre el Administrador de tareas. Y el botón de Lucy local.
/// Cuando Lucy abre algo que le pediste (un programa, un juego, un archivo, una página), se corre y
/// te deja usarlo; al cerrarlo (queda el escritorio de fondo) vuelve sola a la pantalla.
/// Mientras está integrada, la PC no se suspende ni apaga la pantalla.
/// </summary>
sealed class Integracion : IDisposable
{
    readonly Form form;
    readonly System.Windows.Forms.Timer watch = new() { Interval = 600 };
    readonly HookProc hookProc;
    IntPtr hook;
    FormBorderStyle oldBorder;
    FormWindowState oldState;
    Rectangle oldBounds;
    bool oldTopMost;

    /// <summary>Lucy se corrió para que uses lo que abrió.</summary>
    bool away;
    DateTime awaySince;
    bool sawOther;
    DateTime? nothingSince;
    /// <summary>Administradores de tareas que ya estaban abiertos al entrar.</summary>
    HashSet<int> oldTaskmgr = new();
    volatile bool sasPressed;
    /// <summary>Si se puede saber cuál es el escritorio de entrada (si al entrar no se pudo, no se mira).</summary>
    bool desktopCheck;

    public bool Active { get; private set; }
    /// <summary>Cambió el estado (true: entró; false: salió). El texto dice por qué salió.</summary>
    public event Action<bool, string>? Changed;

    public Integracion(Form form)
    {
        this.form = form;
        hookProc = KeyboardHook;
        watch.Tick += (_, _) => Watch();
    }

    public void Enter()
    {
        if (Active) return;
        Active = true;
        away = false;
        sasPressed = false;
        oldTaskmgr = TaskmgrPids();
        desktopCheck = InputDesktopIsOurs();
        oldBorder = form.FormBorderStyle;
        oldState = form.WindowState;
        oldBounds = form.WindowState == FormWindowState.Normal ? form.Bounds : form.RestoreBounds;
        oldTopMost = form.TopMost;
        form.Show();
        form.WindowState = FormWindowState.Normal;
        form.FormBorderStyle = FormBorderStyle.None;
        form.Bounds = (Screen.FromControl(form) ?? Screen.PrimaryScreen!).Bounds;
        form.TopMost = true;
        Grab();
        if (hook == IntPtr.Zero)
        {
            using var me = Process.GetCurrentProcess();
            hook = SetWindowsHookEx(WH_KEYBOARD_LL, hookProc, GetModuleHandle(me.MainModule?.ModuleName), 0);
            if (hook == IntPtr.Zero) Log.Write($"Integración completa: no pude bloquear las teclas (error {Marshal.GetLastWin32Error()})");
        }
        // Compañera todo el tiempo: ni suspender ni apagar la pantalla.
        SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED | ES_DISPLAY_REQUIRED);
        watch.Start();
        Log.Write("Integración completa: activada");
        Changed?.Invoke(true, "");
    }

    public void Exit(string why)
    {
        if (!Active) return;
        Active = false;
        away = false;
        watch.Stop();
        if (hook != IntPtr.Zero) { UnhookWindowsHookEx(hook); hook = IntPtr.Zero; }
        SetThreadExecutionState(ES_CONTINUOUS);
        form.TopMost = oldTopMost;
        form.FormBorderStyle = oldBorder;
        form.Bounds = oldBounds.Width > 200 ? oldBounds : new Rectangle(100, 100, 1000, 700);
        form.WindowState = oldState == FormWindowState.Minimized ? FormWindowState.Normal : oldState;
        Log.Write("Integración completa: desactivada (" + why + ")");
        Changed?.Invoke(false, why);
    }

    /// <summary>Lucy abrió algo que le pediste: se corre hasta que lo cierres.</summary>
    public void StepAside()
    {
        if (!Active) return;
        away = true;
        sawOther = false;
        nothingSince = null;
        awaySince = DateTime.Now;
        form.TopMost = false;
    }

    /// <summary>Vuelve al frente (por ejemplo, para preguntarte algo).</summary>
    public void ComeBack()
    {
        if (!Active) return;
        away = false;
        form.TopMost = true;
        Grab();
    }

    void Watch()
    {
        if (!Active) return;
        // Ctrl+Alt+Supr: lo vio el teclado, o Windows pasó a la pantalla segura (no se puede abrir el escritorio de entrada).
        if (sasPressed || (desktopCheck && !away && !InputDesktopIsOurs())) { Exit("apretaste Ctrl+Alt+Supr"); return; }
        // Se abrió un Administrador de tareas nuevo (aunque quede detrás de Lucy).
        if (TaskmgrPids().Any(p => !oldTaskmgr.Contains(p))) { Exit("abriste el Administrador de tareas"); return; }
        var fg = GetForegroundWindow();
        if (fg == form.Handle)
        {
            // Cerraste lo que abrió y Windows le devolvió el foco a Lucy; o no se abrió nada en 20 s.
            if (away && (sawOther || DateTime.Now - awaySince > TimeSpan.FromSeconds(20))) ComeBack();
            return;
        }
        var (pid, process) = Owner(fg);
        if (pid == Environment.ProcessId) return; // el globito u otra ventana de Lucy
        // Ctrl+Alt+Supr › Administrador de tareas: la salida.
        if (process.Equals("Taskmgr", StringComparison.OrdinalIgnoreCase)) { Exit("abriste el Administrador de tareas"); return; }
        var nothing = IsNothing(fg, process);
        if (away)
        {
            if (!nothing) { sawOther = true; nothingSince = null; return; }
            // Cerraste lo que abrió (quedó el escritorio): vuelve.
            nothingSince ??= DateTime.Now;
            if (DateTime.Now - nothingSince > TimeSpan.FromSeconds(1.2)) ComeBack();
            return;
        }
        // Algo se puso adelante sin que se lo pidieras (un aviso, el escritorio…): Lucy vuelve al frente.
        Grab();
    }

    static readonly HashSet<string> ShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "NotifyIconOverflowWindow", "TopLevelWindowForOverflowXamlIsland",
        "Windows.UI.Core.CoreWindow", "XamlExplorerHostIslandWindow", "ForegroundStaging", "MultitaskingViewFrame", "TaskListThumbnailWnd",
    };

    /// <summary>El escritorio, la barra de tareas, el menú Inicio… (no es un programa abierto).</summary>
    static bool IsNothing(IntPtr hwnd, string process)
    {
        if (hwnd == IntPtr.Zero) return true;
        var sb = new StringBuilder(128);
        GetClassName(hwnd, sb, sb.Capacity);
        if (ShellClasses.Contains(sb.ToString())) return true;
        return process is "StartMenuExperienceHost" or "SearchHost" or "SearchApp" or "ShellExperienceHost" or "LockApp";
    }

    static HashSet<int> TaskmgrPids()
    {
        var set = new HashSet<int>();
        foreach (var p in Process.GetProcessesByName("Taskmgr")) { set.Add(p.Id); p.Dispose(); }
        return set;
    }

    /// <summary>False mientras Windows muestra la pantalla segura (Ctrl+Alt+Supr, bloqueo, permisos de administrador).</summary>
    static bool InputDesktopIsOurs()
    {
        var d = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (d == IntPtr.Zero) return false;
        try
        {
            var sb = new StringBuilder(64);
            return !GetUserObjectInformation(d, UOI_NAME, sb, sb.Capacity * 2, out _) || sb.ToString().Equals("Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(d); }
    }

    static (int pid, string name) Owner(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return (0, "");
        GetWindowThreadProcessId(hwnd, out var pid);
        try { using var p = Process.GetProcessById((int)pid); return ((int)pid, p.ProcessName); }
        catch (Exception) { return ((int)pid, ""); }
    }

    /// <summary>Pone a Lucy al frente aunque Windows no quiera (se «engancha» al programa que tiene el foco).</summary>
    void Grab()
    {
        if (form.WindowState == FormWindowState.Minimized) form.WindowState = FormWindowState.Normal;
        if (!form.Visible) form.Show();
        var fg = GetForegroundWindow();
        var me = GetCurrentThreadId();
        var other = fg == IntPtr.Zero ? 0u : GetWindowThreadProcessId(fg, out _);
        var attached = other != 0 && other != me && AttachThreadInput(me, other, true);
        try
        {
            SetWindowPos(form.Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
            BringWindowToTop(form.Handle);
            SetForegroundWindow(form.Handle);
        }
        finally { if (attached) AttachThreadInput(me, other, false); }
        form.Activate();
    }

    // ------------------------------------------------------------------ teclas bloqueadas

    IntPtr KeyboardHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && Active)
        {
            var k = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
            if (IsExitCombo(k.vkCode, (k.flags & LLKHF_ALTDOWN) != 0 || (GetAsyncKeyState(VK_MENU) & 0x8000) != 0, (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0))
                sasPressed = true; // lo atiende el reloj (acá hay que contestar rápido)
            // Lo que teclea Lucy cuando maneja la PC (inyectado) pasa siempre.
            if ((k.flags & LLKHF_INJECTED) == 0 && Blocked(k)) return 1;
        }
        return CallNextHookEx(hook, code, wParam, lParam);
    }

    static bool Blocked(KBDLLHOOKSTRUCT k) =>
        BlocksKey(k.vkCode, (k.flags & LLKHF_ALTDOWN) != 0, (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0);

    /// <summary>Si esa tecla (con Alt / Ctrl apretados) se bloquea en integración completa.</summary>
    internal static bool BlocksKey(int vk, bool alt, bool ctrl) =>
        vk switch
        {
            VK_LWIN or VK_RWIN => true,                      // menú Inicio y todos los Win+algo
            VK_TAB => alt,                                   // Alt+Tab
            VK_ESCAPE => alt || ctrl,                        // Alt+Esc, Ctrl+Esc, Ctrl+Shift+Esc
            VK_F4 => alt,                                    // Alt+F4
            VK_SPACE => alt,                                 // menú de la ventana
            _ => false,
        };

    /// <summary>Ctrl+Alt+Supr (Supr del teclado numérico también).</summary>
    internal static bool IsExitCombo(int vk, bool alt, bool ctrl) => (vk == VK_DELETE || vk == VK_DECIMAL) && alt && ctrl;

    /// <summary>Para la autoprueba: si las teclas quedaron bloqueadas y si Lucy está corrida.</summary>
    internal bool Hooked => hook != IntPtr.Zero;
    internal bool Away => away;
    internal void Tick() => Watch();

    public void Dispose()
    {
        if (Active) Exit("Lucy se cerró");
        watch.Dispose();
    }

    // ------------------------------------------------------------------ Win32

    delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    struct KBDLLHOOKSTRUCT { public int vkCode; public int scanCode; public int flags; public int time; public IntPtr extra; }

    const int WH_KEYBOARD_LL = 13, LLKHF_INJECTED = 0x10, LLKHF_ALTDOWN = 0x20;
    const int VK_TAB = 0x09, VK_CONTROL = 0x11, VK_ESCAPE = 0x1B, VK_SPACE = 0x20, VK_LWIN = 0x5B, VK_RWIN = 0x5C, VK_F4 = 0x73, VK_MENU = 0x12, VK_DELETE = 0x2E, VK_DECIMAL = 0x6E;
    const uint DESKTOP_READOBJECTS = 0x1;
    const int UOI_NAME = 2;
    const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 0x1, ES_DISPLAY_REQUIRED = 0x2;
    static readonly IntPtr HWND_TOPMOST = new(-1);
    const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_SHOWWINDOW = 0x40;

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc fn, IntPtr mod, uint thread);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int max);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool BringWindowToTop(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint from, uint to, bool attach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder info, int length, out int needed);
    [DllImport("kernel32.dll")] static extern uint SetThreadExecutionState(uint flags);
}
