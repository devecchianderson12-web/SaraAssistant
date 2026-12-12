using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;

namespace LucyRemota.UI;

// Piezas de la ventana con el diseño de DualScreen (barra lateral, páginas con tarjetas que se
// despliegan, filas de ajuste con el control a la derecha), en los colores de Lucy.

/// <summary>Un control que sabe qué alto necesita para un ancho dado.</summary>
interface IMeasure
{
    int Measure(int width);
}

static class Flow
{
    static readonly ConditionalWeakTable<Control, object> Hidden = new();
    static readonly Dictionary<(float, FontStyle), Font> Fonts = new();
    static readonly Dictionary<float, Font> IconFonts = new();
    static string? iconFamily;

    public static Font Font(float size, FontStyle style = FontStyle.Regular)
    {
        if (!Fonts.TryGetValue((size, style), out var f)) Fonts[(size, style)] = f = new Font("Segoe UI", size, style);
        return f;
    }

    /// <summary>Íconos de Windows (Segoe Fluent Icons en Windows 11, Segoe MDL2 Assets en Windows 10).</summary>
    public static Font Icons(float size)
    {
        iconFamily ??= FontFamily.Families.Any(f => f.Name == "Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        if (!IconFonts.TryGetValue(size, out var f)) IconFonts[size] = f = new Font(iconFamily, size);
        return f;
    }

    /// <summary>Mostrar u ocultar dentro de una página (lo recuerda aunque la página no se vea).</summary>
    public static void SetShown(Control c, bool shown)
    {
        if (shown) Hidden.Remove(c); else Hidden.AddOrUpdate(c, true);
        c.Visible = shown;
    }

    public static bool IsShown(Control c) => !Hidden.TryGetValue(c, out _);

    public static int HeightFor(Control c, int width) => c switch
    {
        IMeasure m => m.Measure(width),
        Label { AutoSize: false } l => TextRenderer.MeasureText(string.IsNullOrEmpty(l.Text) ? " " : l.Text, l.Font, new Size(Math.Max(1, width), int.MaxValue),
            TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPrefix).Height + 2,
        _ => c.Height,
    };

    public static int WidthOf(Control c) => c switch
    {
        PillButton p => p.GetPreferredSize(Size.Empty).Width,
        HBox h => h.NaturalWidth(),
        _ => c.Width,
    };

    /// <summary>Vuelve a acomodar la página donde está [c] (cambió un texto o se abrió una sección).</summary>
    public static void Relayout(Control c)
    {
        Control? top = null;
        for (var p = c.Parent; p != null; p = p.Parent)
        {
            if (p is VBox) top = p;
            if (p is Form) break;
        }
        c.Parent?.PerformLayout();
        top?.PerformLayout();
    }

    public static Label Text(string text, float size = 10f, Color? color = null, FontStyle style = FontStyle.Regular) => new()
    {
        Text = text, AutoSize = false, Font = Font(size, style), ForeColor = color ?? Theme.Text, BackColor = Color.Transparent,
        Margin = Padding.Empty, Padding = Padding.Empty, UseMnemonic = false,
    };

    public static Label Title(string text)
    {
        var l = Text(text, 22f, style: FontStyle.Bold);
        l.Margin = new Padding(0, 0, 0, 12);
        return l;
    }

    public static Label Subtitle(string text)
    {
        var l = Text(text, 12.5f, style: FontStyle.Bold);
        l.Margin = new Padding(2, 16, 0, 8);
        return l;
    }

    public static Label Caption(string text)
    {
        var l = Text(text, 9.5f, Theme.Muted);
        l.Margin = new Padding(0, 2, 0, 0);
        return l;
    }

    public static Label Glyph(string glyph, float size = 14f, Color? color = null) => new()
    {
        Text = glyph, AutoSize = false, Size = new Size(32, 32), Font = Icons(size), ForeColor = color ?? Theme.IconColor,
        BackColor = Color.Transparent, TextAlign = ContentAlignment.MiddleCenter, Margin = Padding.Empty, UseMnemonic = false,
    };

    /// <summary>Fila de ajuste (como en DualScreen): ícono, título y explicación; el control a la derecha.</summary>
    public static Columns Setting(string glyph, string title, string? caption, Control? right, bool boxed = true)
    {
        var text = new VBox();
        text.Controls.Add(Text(title, 10.5f));
        if (caption != null) text.Controls.Add(Caption(caption));
        return new Columns(Glyph(glyph), text, right) { Boxed = boxed, Margin = new Padding(0, 0, 0, 6) };
    }

    public static TextBox Field(int width) => new()
    {
        Width = width, BackColor = Theme.SurfaceSolid, ForeColor = Theme.Text, BorderStyle = BorderStyle.FixedSingle, Font = Font(10f),
    };

    public static ComboBox Combo(int width) => new()
    {
        Width = width, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Theme.SurfaceSolid,
        ForeColor = Theme.Text, Font = Font(10f),
    };
}

/// <summary>Íconos usados (Segoe Fluent Icons / MDL2).</summary>
static class Glyphs
{
    public const string Home = "", Phone = "", History = "", Mic = "", Update = "", Settings = "",
        Music = "", Link = "", Globe = "", Bell = "", Save = "", Pc = "", Power = "",
        Folder = "", Document = "", Usb = "", Rename = "", Eye = "", Hidden = "", Down = "",
        Up = "", Exit = "", Talk = "";
}

/// <summary>Columna vertical: acomoda a sus hijos uno debajo del otro, a todo el ancho.</summary>
class VBox : Panel, IMeasure
{
    /// <summary>Ancho máximo del contenido (0 = sin límite), como el MaxWidth de DualScreen.</summary>
    public int MaxContentWidth { get; set; }

    public VBox()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
        Margin = Padding.Empty;
        Padding = Padding.Empty;
    }

    int Inner(int width)
    {
        var w = width - Padding.Horizontal;
        if (MaxContentWidth > 0) w = Math.Min(w, MaxContentWidth);
        return Math.Max(40, w);
    }

    public virtual int Measure(int width)
    {
        var w = Inner(width);
        var h = Padding.Vertical;
        foreach (Control c in Controls)
        {
            if (!Flow.IsShown(c)) continue;
            h += Flow.HeightFor(c, w - c.Margin.Horizontal) + c.Margin.Vertical;
        }
        return h;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        var w = Inner(ClientSize.Width);
        var y = Padding.Top + (AutoScroll ? AutoScrollPosition.Y : 0);
        foreach (Control c in Controls)
        {
            if (!Flow.IsShown(c)) continue;
            var cw = w - c.Margin.Horizontal;
            var ch = Flow.HeightFor(c, cw);
            c.SetBounds(Padding.Left + c.Margin.Left, y + c.Margin.Top, cw, ch);
            y += ch + c.Margin.Vertical;
        }
        if (AutoScroll)
        {
            var total = y - AutoScrollPosition.Y + Padding.Bottom;
            if (AutoScrollMinSize.Height != total) AutoScrollMinSize = new Size(0, total);
            // Sin esto Windows nunca muestra la barra (la acomodada es a mano, no la de WinForms).
            AdjustFormScrollbars(true);
        }
    }

    /// <summary>Baja o sube la página (la rueda del mouse, esté donde esté el puntero adentro).</summary>
    public void ScrollBy(int pixels)
    {
        if (!AutoScroll) return;
        var max = Math.Max(0, AutoScrollMinSize.Height - ClientSize.Height);
        var y = Math.Clamp(-AutoScrollPosition.Y + pixels, 0, max);
        AutoScrollPosition = new Point(0, y);
    }

    public void Add(params Control[] cs)
    {
        foreach (var c in cs) Controls.Add(c);
    }
}

/// <summary>Página con scroll (fondo sólido para que el scroll no deje marcas).</summary>
sealed class Page : VBox
{
    public Page(string title)
    {
        AutoScroll = true;
        BackColor = Theme.ContentBack;
        Padding = new Padding(30, 20, 30, 28);
        MaxContentWidth = 880;
        Dock = DockStyle.Fill;
        Controls.Add(Flow.Title(title));
    }
}

/// <summary>Tarjeta redondeada.</summary>
class Card : VBox
{
    public Card()
    {
        Padding = new Padding(18, 14, 18, 14);
        Margin = new Padding(0, 0, 0, 10);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Theme.PaintCard(e.Graphics, ClientRectangle);
        base.OnPaint(e);
    }
}

/// <summary>
/// Tres columnas: algo a la izquierda (ícono, esfera), el texto en el medio y un control a la derecha,
/// centrados en vertical.
/// </summary>
sealed class Columns : Panel, IMeasure
{
    readonly Control? left;
    readonly Control middle;
    readonly Control? right;
    const int Gap = 14;

    /// <summary>Con fondo de tarjeta propia.</summary>
    public bool Boxed { get; set; }

    public int MinHeight { get; set; } = 40;

    public Columns(Control? left, Control middle, Control? right)
    {
        this.left = left;
        this.middle = middle;
        this.right = right;
        DoubleBuffered = true;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer, true);
        BackColor = Color.Transparent;
        Padding = new Padding(16, 12, 18, 12);
        Margin = Padding.Empty;
        if (left != null) Controls.Add(left);
        Controls.Add(middle);
        if (right != null) Controls.Add(right);
    }

    int MiddleWidth(int width)
    {
        var w = width - Padding.Horizontal;
        if (left != null && Flow.IsShown(left)) w -= left.Width + Gap;
        if (right != null && Flow.IsShown(right)) w -= Flow.WidthOf(right) + Gap;
        return Math.Max(60, w);
    }

    public int Measure(int width)
    {
        var h = Flow.HeightFor(middle, MiddleWidth(width));
        if (left != null && Flow.IsShown(left)) h = Math.Max(h, left.Height);
        if (right != null && Flow.IsShown(right)) h = Math.Max(h, Flow.HeightFor(right, Flow.WidthOf(right)));
        return Math.Max(MinHeight, h) + Padding.Vertical;
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        var inner = ClientSize.Height - Padding.Vertical;
        var x = Padding.Left;
        if (left != null && Flow.IsShown(left))
        {
            left.Location = new Point(x, Padding.Top + (inner - left.Height) / 2);
            x += left.Width + Gap;
        }
        var mw = MiddleWidth(ClientSize.Width);
        var mh = Flow.HeightFor(middle, mw);
        middle.SetBounds(x, Padding.Top + (inner - mh) / 2, mw, mh);
        if (right != null && Flow.IsShown(right))
        {
            var rw = Flow.WidthOf(right);
            var rh = Flow.HeightFor(right, rw);
            right.SetBounds(ClientSize.Width - Padding.Right - rw, Padding.Top + (inner - rh) / 2, rw, rh);
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Boxed) Theme.PaintCard(e.Graphics, ClientRectangle);
        base.OnPaint(e);
    }
}

/// <summary>Fila de controles uno al lado del otro (botones); pasa al renglón siguiente si no entran.</summary>
sealed class HBox : Panel, IMeasure
{
    const int Gap = 8;

    public HBox(params Control[] items)
    {
        SetStyle(ControlStyles.SupportsTransparentBackColor, true);
        BackColor = Color.Transparent;
        Margin = Padding.Empty;
        foreach (var c in items) Controls.Add(c);
    }

    IEnumerable<Control> Items => Controls.Cast<Control>().Where(Flow.IsShown);

    public int NaturalWidth()
    {
        var items = Items.ToList();
        return items.Count == 0 ? 0 : items.Sum(Flow.WidthOf) + Gap * (items.Count - 1);
    }

    int Place(int width, bool apply)
    {
        int x = 0, y = 0, row = 0;
        foreach (var c in Items)
        {
            var w = Flow.WidthOf(c);
            if (x > 0 && x + w > width) { x = 0; y += row + Gap; row = 0; }
            if (apply) c.SetBounds(x, y, w, c.Height);
            x += w + Gap;
            row = Math.Max(row, c.Height);
        }
        return y + row;
    }

    public int Measure(int width) => Place(width, false);

    protected override void OnLayout(LayoutEventArgs e) => Place(ClientSize.Width, true);
}

/// <summary>Sección que se despliega (el Expander de DualScreen): encabezado con ícono, título y explicación.</summary>
sealed class Section : Card
{
    readonly SectionHeader header;
    public VBox Body { get; } = new() { Padding = new Padding(0, 4, 0, 2) };

    public Section(string glyph, string title, string caption, bool expanded = true)
    {
        Padding = new Padding(4, 4, 18, 12);
        header = new SectionHeader(glyph, title, caption) { Expanded = expanded };
        header.Click += (_, _) => Toggle();
        Controls.Add(header);
        Controls.Add(Body);
        Body.Margin = new Padding(12, 0, 0, 0);
        Flow.SetShown(Body, expanded);
    }

    void Toggle()
    {
        header.Expanded = !header.Expanded;
        header.Invalidate();
        Flow.SetShown(Body, header.Expanded);
        Padding = new Padding(4, 4, 18, header.Expanded ? 12 : 4);
        Flow.Relayout(this);
    }

    sealed class SectionHeader : Control, IMeasure
    {
        readonly string glyph, title, caption;
        bool hover;
        public bool Expanded { get; set; }

        public SectionHeader(string glyph, string title, string caption)
        {
            this.glyph = glyph;
            this.title = title;
            this.caption = caption;
            Cursor = Cursors.Hand;
            SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
            BackColor = Color.Transparent;
            Margin = Padding.Empty;
        }

        public int Measure(int width) => 62;

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (hover)
            {
                using var path = Theme.Round(new RectangleF(2, 2, Width - 4, Height - 4), 8);
                using var b = new SolidBrush(Theme.CardHover);
                g.FillPath(b, path);
            }
            TextRenderer.DrawText(g, glyph, Flow.Icons(16f), new Rectangle(12, 0, 34, Height), Theme.IconColor, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
            var textWidth = Width - 60 - 40;
            TextRenderer.DrawText(g, title, Flow.Font(12f, FontStyle.Bold), new Rectangle(60, 10, textWidth, 24), Theme.Text, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, caption, Flow.Font(9.5f), new Rectangle(60, 33, textWidth, 20), Theme.Muted, TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            TextRenderer.DrawText(g, Expanded ? Glyphs.Up : Glyphs.Down, Flow.Icons(10f), new Rectangle(Width - 40, 0, 30, Height), Theme.Muted, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        }
    }
}

/// <summary>Botón de la barra lateral: ícono y nombre; el elegido con fondo y una rayita violeta.</summary>
sealed class NavButton : Control
{
    readonly string glyph;
    bool hover;
    bool selected;

    public bool Selected { get => selected; set { selected = value; Invalidate(); } }

    /// <summary>Punto celeste (hay algo nuevo, como una actualización).</summary>
    public bool Badge { get; set; }

    public NavButton(string glyph, string text)
    {
        this.glyph = glyph;
        Text = text;
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        BackColor = Color.Transparent;
        Height = 40;
        Margin = new Padding(0, 0, 0, 2);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (selected || hover)
        {
            using var path = Theme.Round(new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f), 6);
            using var b = new SolidBrush(selected ? Theme.NavSelected : Theme.NavHover);
            g.FillPath(b, path);
        }
        if (selected)
        {
            using var bar = Theme.Round(new RectangleF(0, Height / 2f - 8, 3, 16), 1.5f);
            using var b = new SolidBrush(Theme.Accent);
            g.FillPath(b, bar);
        }
        TextRenderer.DrawText(g, glyph, Flow.Icons(12f), new Rectangle(10, 0, 30, Height), Theme.IconColor, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter);
        TextRenderer.DrawText(g, Text, Flow.Font(10.5f), new Rectangle(50, 0, Width - 70, Height), Theme.Text, TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        if (Badge)
        {
            using var b = new SolidBrush(Theme.Sky);
            g.FillEllipse(b, Width - 22, Height / 2f - 4, 8, 8);
        }
    }
}

/// <summary>Interruptor (como los de Windows 11 y DualScreen).</summary>
sealed class ToggleSwitch : Control
{
    bool on;
    bool hover;
    public event EventHandler? CheckedChanged;

    public bool Checked
    {
        get => on;
        set { if (on == value) return; on = value; Invalidate(); CheckedChanged?.Invoke(this, EventArgs.Empty); }
    }

    public ToggleSwitch()
    {
        Cursor = Cursors.Hand;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint, true);
        BackColor = Color.Transparent;
        Size = new Size(44, 22);
        TabStop = true;
    }

    protected override void OnClick(EventArgs e) { Checked = !Checked; base.OnClick(e); }
    protected override void OnKeyDown(KeyEventArgs e) { if (e.KeyCode == Keys.Space) Checked = !Checked; base.OnKeyDown(e); }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        using var track = Theme.Round(r, r.Height / 2);
        if (on)
        {
            using var b = new LinearGradientBrush(r, hover ? ControlPaint.Light(Theme.Accent, 0.15f) : Theme.Accent, Theme.Sky, LinearGradientMode.Horizontal);
            g.FillPath(b, track);
        }
        else
        {
            using var b = new SolidBrush(hover ? Theme.ButtonHover : Theme.SurfaceSolid);
            g.FillPath(b, track);
            using var pen = new Pen(Theme.Muted, 1.2f);
            g.DrawPath(pen, track);
        }
        var d = r.Height - 8;
        var x = on ? r.Right - d - 4 : r.X + 4;
        using var knob = new SolidBrush(on ? Color.White : Theme.Muted);
        g.FillEllipse(knob, x, r.Y + 4, d, d);
    }
}

/// <summary>El fondo del área de páginas: un poco más claro, con la esquina de arriba a la izquierda redondeada.</summary>
sealed class ContentHost : Panel
{
    public ContentHost()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Theme.BackBottom;
        Padding = new Padding(8, 8, 0, 0);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (Parent is { } p)
        {
            var state = e.Graphics.Save();
            e.Graphics.TranslateTransform(-Left, -Top);
            Theme.PaintBackground(e.Graphics, new Rectangle(0, 0, p.ClientSize.Width, p.ClientSize.Height));
            e.Graphics.Restore(state);
        }
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width + 20, Height + 20);
        using var path = Theme.Round(r, 12);
        using var b = new SolidBrush(Theme.ContentBack);
        e.Graphics.FillPath(b, path);
        using var pen = new Pen(Theme.Stroke);
        e.Graphics.DrawPath(pen, path);
    }
}
