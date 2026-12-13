using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace LucyRemota.UI;

/// <summary>
/// El globito flotante de la escucha continua: aparece cuando la ventana está minimizada (o en la
/// bandeja) y reacciona a tu voz y a la de Lucy, como el de Jarvis. Se arrastra a donde quieras;
/// doble clic abre la ventana. Colores lisos de la estética elegida (sin degradados).
/// </summary>
sealed class MiniLucy : Form
{
    const int W = 280, H = 104, Orb = 64;
    readonly System.Windows.Forms.Timer frame = new() { Interval = 33 };
    string state = "offline";
    string status = "";
    string line = "";
    float target, level, phase;
    Point? drag;

    public event Action? OpenRequested;

    public MiniLucy()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        Size = new Size(W, H);
        BackColor = Color.FromArgb(7, 4, 14);
        DoubleBuffered = true;
        Text = "Lucy";
        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 720);
        var s = AppSettings.Current;
        var pos = s.MiniX >= 0 && s.MiniY >= 0 ? new Point(s.MiniX, s.MiniY) : new Point(area.Right - W - 16, area.Top + 16);
        // Si quedó fuera de las pantallas (se desconectó un monitor), vuelve a la esquina.
        if (!Screen.AllScreens.Any(x => x.WorkingArea.IntersectsWith(new Rectangle(pos, Size)))) pos = new Point(area.Right - W - 16, area.Top + 16);
        Location = pos;
        using (var path = Rounded(new Rectangle(0, 0, W, H), 18)) Region = new Region(path);
        frame.Tick += (_, _) => Animate();
        MouseDown += (_, e) => { if (e.Button == MouseButtons.Left) drag = e.Location; };
        MouseMove += (_, e) => { if (drag is { } d) Location = new Point(Location.X + e.X - d.X, Location.Y + e.Y - d.Y); };
        MouseUp += (_, _) =>
        {
            if (drag == null) return;
            drag = null;
            AppSettings.Update(x => { x.MiniX = Location.X; x.MiniY = Location.Y; });
        };
        DoubleClick += (_, _) => OpenRequested?.Invoke();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir Lucy Remota", null, (_, _) => OpenRequested?.Invoke());
        menu.Items.Add("Ocultar el globito", null, (_, _) => { AppSettings.Update(x => x.MiniWidget = false); Hide(); });
        ContextMenuStrip = menu;
    }

    // No roba el foco al aparecer (seguís escribiendo donde estabas).
    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x08000000 | 0x00000080; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW (no aparece en Alt+Tab)
            return cp;
        }
    }

    public void SetState(string s, string text)
    {
        state = s;
        status = text;
        Invalidate();
    }

    public void SetLine(string who, string text)
    {
        if (who == "sistema" || who == "lucy") line = text;
        else if (who == "vos") line = "Vos: " + text;
        Invalidate();
    }

    public void SetLevel(float v) => target = Math.Max(target, Math.Clamp(v, 0, 1));

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        frame.Enabled = Visible;
    }

    void Animate()
    {
        if (state == "speaking") target = Math.Max(target, 0.35f + 0.3f * MathF.Abs(MathF.Sin(phase * 2.3f) * MathF.Sin(phase * 0.8f)));
        level += (target - level) * (target > level ? 0.45f : 0.12f);
        target *= 0.85f;
        phase += 0.033f * (state == "thinking" ? 6 : 2.5f);
        Invalidate(new Rectangle(0, 0, Orb + 28, H));
    }

    (Color main, Color soft) Colors()
    {
        var jarvis = AppSettings.Current.Estetica == "jarvis";
        var main = state switch
        {
            "speaking" => jarvis ? Color.FromArgb(198, 240, 0) : Color.FromArgb(255, 180, 46),
            "thinking" => jarvis ? Color.FromArgb(14, 94, 90) : Color.FromArgb(150, 95, 255),
            "offline" => Color.FromArgb(110, 100, 140),
            _ => jarvis ? Color.FromArgb(47, 181, 168) : Color.FromArgb(255, 46, 166),
        };
        return (main, Color.FromArgb(60, main));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        var (main, soft) = Colors();
        using (var border = new Pen(Color.FromArgb(90, main), 1.5f)) using (var path = Rounded(new Rectangle(1, 1, W - 3, H - 3), 17)) g.DrawPath(border, path);

        // La esfera: un anillo que respira con la voz y uno que gira mientras piensa.
        var c = new PointF(14 + Orb / 2f, H / 2f);
        var r = Orb / 2f * (0.78f + 0.22f * level);
        using (var halo = new SolidBrush(soft)) g.FillEllipse(halo, c.X - r - 6 * level, c.Y - r - 6 * level, (r + 6 * level) * 2, (r + 6 * level) * 2);
        using (var fill = new SolidBrush(Color.FromArgb(7, 4, 14))) g.FillEllipse(fill, c.X - r, c.Y - r, r * 2, r * 2);
        using (var ring = new Pen(main, 2.5f)) g.DrawEllipse(ring, c.X - r, c.Y - r, r * 2, r * 2);
        if (state == "thinking")
            using (var arc = new Pen(main, 3f)) g.DrawArc(arc, c.X - r + 5, c.Y - r + 5, (r - 5) * 2, (r - 5) * 2, phase * 60 % 360, 90);
        using (var dot = new SolidBrush(main)) { var d = 4 + 8 * level; g.FillEllipse(dot, c.X - d / 2, c.Y - d / 2, d, d); }

        var x = 14 + Orb + 14;
        using var title = new Font("Segoe UI Semibold", 10f);
        using var body = new Font("Segoe UI", 9.5f);
        using var small = new Font("Segoe UI", 8.5f);
        TextRenderer.DrawText(g, "L  U  C  Y", title, new Point(x, 12), main, TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, status, body, new Rectangle(x, 34, W - x - 12, 20), Color.FromArgb(236, 232, 255), TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        TextRenderer.DrawText(g, line, small, new Rectangle(x, 56, W - x - 12, 38), Color.FromArgb(160, 150, 200), TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
    }

    static GraphicsPath Rounded(Rectangle r, int radius)
    {
        var p = new GraphicsPath();
        var d = radius * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) frame.Dispose();
        base.Dispose(disposing);
    }
}
