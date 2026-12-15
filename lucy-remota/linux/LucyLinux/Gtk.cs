using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace LucyRemota.Linux;

/// <summary>
/// Lo poco de GTK que hace falta además de la ventana (Photino ya usa GTK): esconder y mostrar la
/// ventana, el globito flotante (dibujado igual que el de Windows) y el ícono de la bandeja.
/// Todo se llama desde el hilo de la ventana (<see cref="Ui.Run"/>).
/// </summary>
static unsafe partial class Gtk
{
    const string LibGtk = "libgtk-3.so.0", LibGdk = "libgdk-3.so.0", LibGObject = "libgobject-2.0.so.0", LibGLib = "libglib-2.0.so.0";
    const string LibCairo = "libcairo.so.2", LibPango = "libpango-1.0.so.0", LibPangoCairo = "libpangocairo-1.0.so.0";

    [LibraryImport(LibGtk)] internal static partial IntPtr gtk_window_list_toplevels();
    [LibraryImport(LibGtk)] internal static partial IntPtr gtk_window_get_title(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_hide(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_show_all(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_present(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_deiconify(IntPtr w);
    [LibraryImport(LibGtk)] [return: MarshalAs(UnmanagedType.I4)] internal static partial int gtk_widget_get_visible(IntPtr w);
    [LibraryImport(LibGtk)] [return: MarshalAs(UnmanagedType.I4)] internal static partial int gtk_window_is_active(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial IntPtr gtk_window_new(int type);
    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_window_set_title(IntPtr w, string t);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_decorated(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_keep_above(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_skip_taskbar_hint(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_skip_pager_hint(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_accept_focus(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_focus_on_map(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_type_hint(IntPtr w, int hint);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_default_size(IntPtr w, int width, int height);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_set_resizable(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_move(IntPtr w, int x, int y);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_get_position(IntPtr w, out int x, out int y);
    [LibraryImport(LibGtk)] internal static partial void gtk_window_begin_move_drag(IntPtr w, int button, int x, int y, uint time);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_set_app_paintable(IntPtr w, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_add_events(IntPtr w, int mask);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_queue_draw(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_set_opacity(IntPtr w, double v);
    [LibraryImport(LibGtk)] internal static partial IntPtr gtk_widget_get_screen(IntPtr w);
    [LibraryImport(LibGtk)] internal static partial void gtk_widget_set_visual(IntPtr w, IntPtr visual);
    [LibraryImport(LibGtk)] internal static partial IntPtr gtk_menu_new();
    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr gtk_menu_item_new_with_label(string label);
    [LibraryImport(LibGtk)] internal static partial IntPtr gtk_separator_menu_item_new();
    [LibraryImport(LibGtk)] internal static partial void gtk_menu_shell_append(IntPtr menu, IntPtr item);
    [LibraryImport(LibGtk)] internal static partial void gtk_menu_popup_at_pointer(IntPtr menu, IntPtr ev);
    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr gtk_status_icon_new_from_file(string path);
    [LibraryImport(LibGtk, StringMarshalling = StringMarshalling.Utf8)] internal static partial void gtk_status_icon_set_tooltip_text(IntPtr i, string text);
    [LibraryImport(LibGtk)] internal static partial void gtk_status_icon_set_visible(IntPtr i, int v);
    [LibraryImport(LibGtk)] internal static partial void gtk_menu_popup(IntPtr menu, IntPtr parentShell, IntPtr parentItem, IntPtr func, IntPtr data, uint button, uint time);
    [LibraryImport(LibGdk)] internal static partial IntPtr gdk_screen_get_rgba_visual(IntPtr screen);
    [LibraryImport(LibGdk)] internal static partial int gdk_screen_is_composited(IntPtr screen);
    [LibraryImport(LibGdk)] internal static partial IntPtr gdk_screen_get_default();
    [LibraryImport(LibGdk)] internal static partial int gdk_screen_get_width(IntPtr screen);
    [LibraryImport(LibGdk)] internal static partial int gdk_screen_get_height(IntPtr screen);
    [LibraryImport(LibGLib)] internal static partial void g_list_free(IntPtr list);
    [LibraryImport(LibGLib)] internal static partial uint g_timeout_add(uint ms, IntPtr fn, IntPtr data);
    [LibraryImport(LibGObject, StringMarshalling = StringMarshalling.Utf8)] internal static partial ulong g_signal_connect_data(IntPtr instance, string signal, IntPtr handler, IntPtr data, IntPtr destroy, int flags);
    [LibraryImport(LibGObject)] internal static partial void g_object_unref(IntPtr o);

    [LibraryImport(LibCairo)] internal static partial void cairo_set_source_rgba(IntPtr cr, double r, double g, double b, double a);
    [LibraryImport(LibCairo)] internal static partial void cairo_set_operator(IntPtr cr, int op);
    [LibraryImport(LibCairo)] internal static partial void cairo_paint(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_arc(IntPtr cr, double xc, double yc, double r, double a1, double a2);
    [LibraryImport(LibCairo)] internal static partial void cairo_new_path(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_new_sub_path(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_close_path(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_fill(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_fill_preserve(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_stroke(IntPtr cr);
    [LibraryImport(LibCairo)] internal static partial void cairo_set_line_width(IntPtr cr, double w);
    [LibraryImport(LibCairo)] internal static partial void cairo_move_to(IntPtr cr, double x, double y);
    [LibraryImport(LibPangoCairo)] internal static partial IntPtr pango_cairo_create_layout(IntPtr cr);
    [LibraryImport(LibPangoCairo)] internal static partial void pango_cairo_show_layout(IntPtr cr, IntPtr layout);
    [LibraryImport(LibPango, StringMarshalling = StringMarshalling.Utf8)] internal static partial void pango_layout_set_text(IntPtr layout, string text, int len);
    [LibraryImport(LibPango, StringMarshalling = StringMarshalling.Utf8)] internal static partial IntPtr pango_font_description_from_string(string desc);
    [LibraryImport(LibPango)] internal static partial void pango_font_description_free(IntPtr desc);
    [LibraryImport(LibPango)] internal static partial void pango_layout_set_font_description(IntPtr layout, IntPtr desc);
    [LibraryImport(LibPango)] internal static partial void pango_layout_set_width(IntPtr layout, int w);
    [LibraryImport(LibPango)] internal static partial void pango_layout_set_height(IntPtr layout, int h);
    [LibraryImport(LibPango)] internal static partial void pango_layout_set_ellipsize(IntPtr layout, int mode);
    [LibraryImport(LibPango)] internal static partial void pango_layout_set_wrap(IntPtr layout, int mode);
    [LibraryImport(LibPango)] internal static partial void pango_layout_set_spacing(IntPtr layout, int spacing);

    /// <summary>La ventana de GTK con ese título (las de Photino no dan su puntero en Linux).</summary>
    public static IntPtr FindWindow(string title)
    {
        var list = gtk_window_list_toplevels();
        var found = IntPtr.Zero;
        for (var p = list; p != IntPtr.Zero; p = Marshal.ReadIntPtr(p, IntPtr.Size))
        {
            var w = Marshal.ReadIntPtr(p);
            if (Marshal.PtrToStringUTF8(gtk_window_get_title(w)) == title) found = w;
        }
        g_list_free(list);
        return found;
    }

    /// <summary>Tamaño de la pantalla principal.</summary>
    public static (int w, int h) ScreenSize()
    {
        var s = gdk_screen_get_default();
        if (s != IntPtr.Zero) return (gdk_screen_get_width(s), gdk_screen_get_height(s));
        // Antes de que arranque GTK (al armar la ventana) se pregunta directo a X.
        return X11.Bounds() is { Width: > 0 } b ? (b.Width, b.Height) : (1366, 768);
    }

    // ------------------------------------------------------------------ callbacks (C → C#)

    static readonly Dictionary<IntPtr, Action> Clicks = [];

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnActivate(IntPtr item, IntPtr data)
    {
        if (Clicks.TryGetValue(item, out var a)) Safe(a);
    }

    internal static void Safe(Action a)
    {
        try { a(); } catch (Exception e) { Log.Write("Ventana: " + e.Message); }
    }

    /// <summary>Un menú de GTK con sus opciones (null: separador).</summary>
    public static IntPtr Menu(params (string? label, Action? click)[] items)
    {
        var menu = gtk_menu_new();
        foreach (var (label, click) in items)
        {
            var item = label == null ? gtk_separator_menu_item_new() : gtk_menu_item_new_with_label(label);
            if (label != null && click != null)
            {
                Clicks[item] = click;
                g_signal_connect_data(item, "activate", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnActivate, IntPtr.Zero, IntPtr.Zero, 0);
            }
            gtk_menu_shell_append(menu, item);
        }
        gtk_widget_show_all(menu);
        return menu;
    }

    // ------------------------------------------------------------------ bandeja

    static IntPtr trayIcon, trayMenu;
    static Action? trayOpen;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnTrayActivate(IntPtr icon, IntPtr data) { if (trayOpen != null) Safe(trayOpen); }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static void OnTrayMenu(IntPtr icon, uint button, uint time, IntPtr data)
    {
        if (trayMenu == IntPtr.Zero) return;
        var position = NativeLibrary.TryLoad(LibGtk, out var lib) && NativeLibrary.TryGetExport(lib, "gtk_status_icon_position_menu", out var fn) ? fn : IntPtr.Zero;
        gtk_menu_popup(trayMenu, IntPtr.Zero, IntPtr.Zero, position, icon, button, time);
    }

    /// <summary>El ícono de la bandeja (como el de Windows): clic abre, botón derecho muestra el menú.</summary>
    public static void Tray(string iconPath, Action open, IntPtr menu)
    {
        if (trayIcon != IntPtr.Zero) return;
        trayOpen = open;
        trayMenu = menu;
        trayIcon = gtk_status_icon_new_from_file(iconPath);
        if (trayIcon == IntPtr.Zero) return;
        gtk_status_icon_set_tooltip_text(trayIcon, "Lucy Remota");
        g_signal_connect_data(trayIcon, "activate", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, void>)&OnTrayActivate, IntPtr.Zero, IntPtr.Zero, 0);
        g_signal_connect_data(trayIcon, "popup-menu", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, uint, uint, IntPtr, void>)&OnTrayMenu, IntPtr.Zero, IntPtr.Zero, 0);
    }

    public static void TrayVisible(bool on) { if (trayIcon != IntPtr.Zero) gtk_status_icon_set_visible(trayIcon, on ? 1 : 0); }
}

/// <summary>
/// El globito flotante de Lucy (como MiniLucy de Windows): aparece arriba a la derecha cuando Lucy
/// te responde o espera tu respuesta. Se arrastra, doble clic abre Lucy Remota, botón derecho: menú.
/// </summary>
static unsafe class Globito
{
    const int W = 280, H = 104, Orb = 64;
    static IntPtr win, menu;
    static bool composited, visible;
    static string state = "offline", status = "", line = "";
    static float target, level, phase;
    static int lastX = int.MinValue, lastY = int.MinValue, ticks;
    public static Action? OpenRequested;

    /// <summary>Se arma una vez (desde el hilo de la ventana).</summary>
    public static void Create()
    {
        if (win != IntPtr.Zero) return;
        win = Gtk.gtk_window_new(0);
        Gtk.gtk_window_set_title(win, "Lucy");
        Gtk.gtk_window_set_decorated(win, 0);
        Gtk.gtk_window_set_keep_above(win, 1);
        Gtk.gtk_window_set_skip_taskbar_hint(win, 1);
        Gtk.gtk_window_set_skip_pager_hint(win, 1);
        Gtk.gtk_window_set_accept_focus(win, 0);
        Gtk.gtk_window_set_focus_on_map(win, 0);
        Gtk.gtk_window_set_type_hint(win, 5); // utilidad: no va a la barra de tareas ni a Alt+Tab
        Gtk.gtk_window_set_resizable(win, 0);
        Gtk.gtk_window_set_default_size(win, W, H);
        Gtk.gtk_widget_set_app_paintable(win, 1);
        var screen = Gtk.gtk_widget_get_screen(win);
        composited = Gtk.gdk_screen_is_composited(screen) != 0;
        var rgba = Gtk.gdk_screen_get_rgba_visual(screen);
        if (composited && rgba != IntPtr.Zero) Gtk.gtk_widget_set_visual(win, rgba);
        Gtk.gtk_widget_add_events(win, (1 << 8) | (1 << 9)); // botón apretado / soltado
        Gtk.g_signal_connect_data(win, "draw", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDraw, IntPtr.Zero, IntPtr.Zero, 0);
        Gtk.g_signal_connect_data(win, "button-press-event", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnButton, IntPtr.Zero, IntPtr.Zero, 0);
        Gtk.g_signal_connect_data(win, "delete-event", (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&OnDelete, IntPtr.Zero, IntPtr.Zero, 0);
        menu = Gtk.Menu(("Abrir Lucy Remota", () => OpenRequested?.Invoke()),
            ("Ocultar el globito", () => { AppSettings.Update(x => x.MiniWidget = false); Hide(); }));
        Place();
        Gtk.g_timeout_add(33, (IntPtr)(delegate* unmanaged[Cdecl]<IntPtr, int>)&OnTick, IntPtr.Zero);
    }

    static void Place()
    {
        var (sw, sh) = Gtk.ScreenSize();
        var s = AppSettings.Current;
        var x = s.MiniX; var y = s.MiniY;
        // Si quedó fuera de la pantalla (cambió el monitor), vuelve a la esquina.
        if (x < 0 || y < 0 || x > sw - 40 || y > sh - 40) { x = sw - W - 16; y = 16 + 28; }
        Gtk.gtk_window_move(win, x, y);
    }

    public static bool Visible => visible;

    public static void Show()
    {
        if (win == IntPtr.Zero || visible) return;
        Place();
        Gtk.gtk_widget_show_all(win);
        visible = true;
    }

    public static void Hide()
    {
        if (win == IntPtr.Zero || !visible) return;
        SavePosition();
        Gtk.gtk_widget_hide(win);
        visible = false;
    }

    public static void Opacity(double v) { if (win != IntPtr.Zero) Gtk.gtk_widget_set_opacity(win, Math.Clamp(v, 0.3, 1)); }

    public static void SetState(string s, string text) { state = s; status = text; }

    public static void SetLine(string who, string text)
    {
        if (who is "sistema" or "lucy") line = text;
        else if (who == "vos") line = "Vos: " + text;
    }

    public static void SetLevel(float v) => target = Math.Max(target, Math.Clamp(v, 0, 1));

    static void SavePosition()
    {
        Gtk.gtk_window_get_position(win, out var x, out var y);
        if (x == lastX && y == lastY) return;
        lastX = x; lastY = y;
        if (x != AppSettings.Current.MiniX || y != AppSettings.Current.MiniY) AppSettings.Update(s => { s.MiniX = x; s.MiniY = y; });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnTick(IntPtr data)
    {
        if (!visible) return 1;
        if (state == "speaking") target = Math.Max(target, 0.35f + 0.3f * MathF.Abs(MathF.Sin(phase * 2.3f) * MathF.Sin(phase * 0.8f)));
        level += (target - level) * (target > level ? 0.45f : 0.12f);
        target *= 0.85f;
        phase += 0.033f * (state == "thinking" ? 6 : 2.5f);
        Gtk.gtk_widget_queue_draw(win);
        if (++ticks % 60 == 0) Gtk.Safe(SavePosition); // si lo arrastraron, se acuerda dónde quedó
        return 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnDelete(IntPtr w, IntPtr ev, IntPtr data) { Gtk.Safe(Hide); return 1; }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnButton(IntPtr w, IntPtr ev, IntPtr data)
    {
        // GdkEventButton: type (0), time (20), x_root (64), y_root (72), button (52).
        var type = *(int*)ev;
        var time = *(uint*)((byte*)ev + 20);
        var button = *(uint*)((byte*)ev + 52);
        var xr = *(double*)((byte*)ev + 64);
        var yr = *(double*)((byte*)ev + 72);
        if (type == 5 && button == 1) { if (OpenRequested != null) Gtk.Safe(OpenRequested); return 1; } // doble clic
        if (type != 4) return 0;
        if (button == 1) Gtk.gtk_window_begin_move_drag(win, 1, (int)xr, (int)yr, time);
        else if (button == 3) Gtk.gtk_menu_popup_at_pointer(menu, ev);
        return 1;
    }

    static (double r, double g, double b) Main()
    {
        var jarvis = AppSettings.Current.Estetica == "jarvis";
        return state switch
        {
            "speaking" => jarvis ? (198, 240, 0) : (255, 180, 46),
            "thinking" => jarvis ? (14, 94, 90) : (150, 95, 255),
            "offline" => (110, 100, 140),
            _ => jarvis ? (47, 181, 168) : (255, 46, 166),
        };
    }

    static void Rgba(IntPtr cr, (double r, double g, double b) c, double a) => Gtk.cairo_set_source_rgba(cr, c.r / 255, c.g / 255, c.b / 255, a);

    static void Rounded(IntPtr cr, double x, double y, double w, double h, double r)
    {
        Gtk.cairo_new_sub_path(cr);
        Gtk.cairo_arc(cr, x + w - r, y + r, r, -Math.PI / 2, 0);
        Gtk.cairo_arc(cr, x + w - r, y + h - r, r, 0, Math.PI / 2);
        Gtk.cairo_arc(cr, x + r, y + h - r, r, Math.PI / 2, Math.PI);
        Gtk.cairo_arc(cr, x + r, y + r, r, Math.PI, 1.5 * Math.PI);
        Gtk.cairo_close_path(cr);
    }

    static void Text(IntPtr cr, string text, string font, double x, double y, int width, int lines, (double, double, double) color)
    {
        var layout = Gtk.pango_cairo_create_layout(cr);
        var desc = Gtk.pango_font_description_from_string(font);
        Gtk.pango_layout_set_font_description(layout, desc);
        Gtk.pango_layout_set_width(layout, width * 1024);
        Gtk.pango_layout_set_wrap(layout, 2); // palabra o letra
        Gtk.pango_layout_set_height(layout, -lines);
        Gtk.pango_layout_set_ellipsize(layout, 3);
        Gtk.pango_layout_set_text(layout, text, -1);
        Rgba(cr, color, 1);
        Gtk.cairo_move_to(cr, x, y);
        Gtk.pango_cairo_show_layout(cr, layout);
        Gtk.pango_font_description_free(desc);
        Gtk.g_object_unref(layout);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    static int OnDraw(IntPtr w, IntPtr cr, IntPtr data)
    {
        try { Draw(cr); } catch (Exception) { }
        return 1;
    }

    static void Draw(IntPtr cr)
    {
        var bg = (7.0, 4.0, 14.0);
        var main = Main();
        // Fondo: con compositor, esquinas redondeadas transparentes; sin compositor, todo oscuro.
        Gtk.cairo_set_operator(cr, 1); // SOURCE
        Gtk.cairo_set_source_rgba(cr, 0, 0, 0, composited ? 0 : 1);
        if (!composited) Rgba(cr, bg, 1);
        Gtk.cairo_paint(cr);
        Gtk.cairo_set_operator(cr, 2); // OVER
        Rounded(cr, 0.5, 0.5, W - 1, H - 1, 18);
        Rgba(cr, bg, 1);
        Gtk.cairo_fill(cr);
        Rounded(cr, 1.5, 1.5, W - 3, H - 3, 17);
        Rgba(cr, main, 90 / 255.0);
        Gtk.cairo_set_line_width(cr, 1.5);
        Gtk.cairo_stroke(cr);

        // La esfera: un anillo que respira con la voz y uno que gira mientras piensa.
        double cx = 14 + Orb / 2.0, cy = H / 2.0;
        var r = Orb / 2.0 * (0.78 + 0.22 * level);
        Gtk.cairo_new_path(cr);
        Gtk.cairo_arc(cr, cx, cy, r + 6 * level, 0, 2 * Math.PI);
        Rgba(cr, main, 60 / 255.0);
        Gtk.cairo_fill(cr);
        Gtk.cairo_arc(cr, cx, cy, r, 0, 2 * Math.PI);
        Rgba(cr, bg, 1);
        Gtk.cairo_fill_preserve(cr);
        Rgba(cr, main, 1);
        Gtk.cairo_set_line_width(cr, 2.5);
        Gtk.cairo_stroke(cr);
        if (state == "thinking")
        {
            var start = phase * 60 % 360 * Math.PI / 180;
            Gtk.cairo_new_path(cr);
            Gtk.cairo_arc(cr, cx, cy, r - 5, start, start + Math.PI / 2);
            Gtk.cairo_set_line_width(cr, 3);
            Gtk.cairo_stroke(cr);
        }
        var d = 4 + 8 * level;
        Gtk.cairo_new_path(cr);
        Gtk.cairo_arc(cr, cx, cy, d / 2, 0, 2 * Math.PI);
        Rgba(cr, main, 1);
        Gtk.cairo_fill(cr);

        var x = 14 + Orb + 14;
        Text(cr, "L  U  C  Y", "Sans Semi-Bold 10", x, 10, W - x - 12, 1, main);
        Text(cr, status, "Sans 9.5", x, 32, W - x - 12, 1, (236, 232, 255));
        Text(cr, line, "Sans 8.5", x, 54, W - x - 12, 2, (160, 150, 200));
    }
}
