using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace MaisterPatch.UI;

internal enum IconKind { Check, Gear, Sliders, Gamepad, Apps, Warning, Pulse, Shield, Trash, Power, Person, Search, Chart }

/// <summary>Paleta, fontes, escala de DPI e utilitários de desenho no estilo Windows 11 (tema escuro).</summary>
internal static class Theme
{
    // ---------- Paleta ----------
    public static readonly Color Bg = Color.FromArgb(32, 32, 32);
    public static readonly Color Sidebar = Color.FromArgb(28, 28, 28);
    public static readonly Color Card = Color.FromArgb(43, 43, 43);
    public static readonly Color CardHover = Color.FromArgb(50, 50, 50);
    public static readonly Color CardPressed = Color.FromArgb(38, 38, 38);
    public static readonly Color Stroke = Color.FromArgb(58, 58, 58);
    public static readonly Color TextHi = Color.FromArgb(255, 255, 255);
    public static readonly Color TextDim = Color.FromArgb(206, 206, 206);
    public static readonly Color TextMute = Color.FromArgb(152, 152, 152);
    public static readonly Color Accent = Color.FromArgb(76, 194, 255);
    public static readonly Color AccentDim = Color.FromArgb(52, 130, 170);
    public static readonly Color AccentFill = Color.FromArgb(0, 120, 212);
    public static readonly Color Danger = Color.FromArgb(255, 99, 99);
    public static readonly Color Warn = Color.FromArgb(255, 200, 80);
    public static readonly Color Ok = Color.FromArgb(108, 203, 95);

    // ---------- Fontes ----------
    private static string Pick(string preferida, string alternativa)
    {
        try
        {
            using var fc = new InstalledFontCollection();
            foreach (var f in fc.Families)
                if (f.Name.Equals(preferida, StringComparison.OrdinalIgnoreCase)) return preferida;
        }
        catch { }
        return alternativa;
    }

    public static readonly string FamText = Pick("Segoe UI Variable Text", "Segoe UI");
    public static readonly string FamSemi = Pick("Segoe UI Semibold", "Segoe UI");

    public static readonly Font FBody = new Font(FamText, 9.5f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font FSmall = new Font(FamText, 8.5f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font FTitle = new Font(FamSemi, 10f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font FTiny = new Font(FamSemi, 7.5f, FontStyle.Regular, GraphicsUnit.Point);
    public static readonly Font FPageTitle = new Font(FamSemi, 20f, FontStyle.Regular, GraphicsUnit.Point);

    // ---------- Escala ----------
    public static int Px(this Control c, int v) => (int)Math.Round(v * c.DeviceDpi / 96.0);

    /// <summary>Margem lateral fluida: cresce junto com a largura da janela.</summary>
    public static int PagePad(Control c, int width) => Math.Clamp((int)(width * 0.03), c.Px(16), c.Px(56));

    // ---------- Desenho ----------
    public static GraphicsPath Round(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float rad = Math.Min(radius, Math.Min(r.Width, r.Height) / 2f);
        if (rad <= 0.5f) { p.AddRectangle(r); return p; }
        float d = rad * 2f;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void DrawText(Graphics g, string s, Font f, Rectangle r, Color c, TextFormatFlags flags)
        => TextRenderer.DrawText(g, s, f, r, c, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | flags);

    public static Size Measure(string s, Font f, int width, TextFormatFlags flags = TextFormatFlags.WordBreak)
        => TextRenderer.MeasureText(s, f, new Size(width, int.MaxValue / 4), TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | flags);

    /// <summary>Ícones vetoriais simples (sem depender de fontes de ícones). r deve ser quadrado.</summary>
    public static void DrawIcon(Graphics g, IconKind kind, RectangleF r, Color c)
    {
        var old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float u = r.Width / 20f, x = r.X, y = r.Y;
        using var pen = new Pen(c, 1.6f * u) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var br = new SolidBrush(c);

        switch (kind)
        {
            case IconKind.Check:
                g.DrawEllipse(pen, x + 2 * u, y + 2 * u, 16 * u, 16 * u);
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 6.2f * u, y + 10.2f * u),
                    new PointF(x + 9f * u, y + 13f * u),
                    new PointF(x + 14f * u, y + 7.2f * u)
                });
                break;

            case IconKind.Gear:
                g.DrawEllipse(pen, x + 6 * u, y + 6 * u, 8 * u, 8 * u);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * Math.PI / 4;
                    float cs = (float)Math.Cos(a), sn = (float)Math.Sin(a);
                    g.DrawLine(pen,
                        x + 10 * u + cs * 6.6f * u, y + 10 * u + sn * 6.6f * u,
                        x + 10 * u + cs * 8.6f * u, y + 10 * u + sn * 8.6f * u);
                }
                break;

            case IconKind.Sliders:
                foreach (var (ly, kx) in new[] { (5f, 7f), (10f, 13f), (15f, 8.5f) })
                {
                    g.DrawLine(pen, x + 3 * u, y + ly * u, x + 17 * u, y + ly * u);
                    g.FillEllipse(br, x + (kx - 2.2f) * u, y + (ly - 2.2f) * u, 4.4f * u, 4.4f * u);
                }
                break;

            case IconKind.Gamepad:
                using (var body = Round(new RectangleF(x + 2 * u, y + 5 * u, 16 * u, 10 * u), 4.5f * u))
                    g.DrawPath(pen, body);
                g.DrawLine(pen, x + 6 * u, y + 8 * u, x + 6 * u, y + 12 * u);
                g.DrawLine(pen, x + 4 * u, y + 10 * u, x + 8 * u, y + 10 * u);
                g.FillEllipse(br, x + 12 * u, y + 7.4f * u, 2.4f * u, 2.4f * u);
                g.FillEllipse(br, x + 14.4f * u, y + 10.2f * u, 2.4f * u, 2.4f * u);
                break;

            case IconKind.Apps:
                foreach (var (ax, ay) in new[] { (3f, 3f), (11f, 3f), (3f, 11f), (11f, 11f) })
                    using (var sq = Round(new RectangleF(x + ax * u, y + ay * u, 6 * u, 6 * u), 1.6f * u))
                        g.DrawPath(pen, sq);
                break;

            case IconKind.Warning:
                g.DrawPolygon(pen, new[]
                {
                    new PointF(x + 10 * u, y + 3 * u),
                    new PointF(x + 18 * u, y + 17 * u),
                    new PointF(x + 2 * u, y + 17 * u)
                });
                g.DrawLine(pen, x + 10 * u, y + 8 * u, x + 10 * u, y + 12 * u);
                g.FillEllipse(br, x + 9.1f * u, y + 13.3f * u, 1.8f * u, 1.8f * u);
                break;

            case IconKind.Pulse:
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 2 * u, y + 10 * u),
                    new PointF(x + 6 * u, y + 10 * u),
                    new PointF(x + 8.2f * u, y + 4.5f * u),
                    new PointF(x + 11.5f * u, y + 15.5f * u),
                    new PointF(x + 13.5f * u, y + 10 * u),
                    new PointF(x + 18 * u, y + 10 * u)
                });
                break;

            case IconKind.Shield:
                g.DrawPolygon(pen, new[]
                {
                    new PointF(x + 10 * u, y + 2.5f * u),
                    new PointF(x + 16.5f * u, y + 5 * u),
                    new PointF(x + 16.5f * u, y + 10.2f * u),
                    new PointF(x + 10 * u, y + 17.5f * u),
                    new PointF(x + 3.5f * u, y + 10.2f * u),
                    new PointF(x + 3.5f * u, y + 5 * u)
                });
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 7f * u, y + 10f * u),
                    new PointF(x + 9.2f * u, y + 12.2f * u),
                    new PointF(x + 13f * u, y + 7.8f * u)
                });
                break;

            case IconKind.Trash:
                g.DrawLine(pen, x + 3.5f * u, y + 5.5f * u, x + 16.5f * u, y + 5.5f * u);
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 8 * u, y + 5.5f * u),
                    new PointF(x + 8 * u, y + 3.2f * u),
                    new PointF(x + 12 * u, y + 3.2f * u),
                    new PointF(x + 12 * u, y + 5.5f * u)
                });
                g.DrawLines(pen, new[]
                {
                    new PointF(x + 5.2f * u, y + 5.5f * u),
                    new PointF(x + 6 * u, y + 16.8f * u),
                    new PointF(x + 14 * u, y + 16.8f * u),
                    new PointF(x + 14.8f * u, y + 5.5f * u)
                });
                g.DrawLine(pen, x + 8.6f * u, y + 8.5f * u, x + 8.8f * u, y + 14f * u);
                g.DrawLine(pen, x + 11.4f * u, y + 8.5f * u, x + 11.2f * u, y + 14f * u);
                break;

            case IconKind.Power:
                g.DrawArc(pen, x + 4 * u, y + 4.5f * u, 12 * u, 12 * u, -60, 300);
                g.DrawLine(pen, x + 10 * u, y + 2.5f * u, x + 10 * u, y + 9.5f * u);
                break;

            case IconKind.Person:
                g.DrawEllipse(pen, x + 7 * u, y + 3 * u, 6 * u, 6 * u);
                g.DrawArc(pen, x + 4 * u, y + 11 * u, 12 * u, 10 * u, 180, 180);
                break;

            case IconKind.Chart:
                g.DrawLine(pen, x + 4.5f * u, y + 17 * u, x + 4.5f * u, y + 11 * u);
                g.DrawLine(pen, x + 10 * u, y + 17 * u, x + 10 * u, y + 4 * u);
                g.DrawLine(pen, x + 15.5f * u, y + 17 * u, x + 15.5f * u, y + 8 * u);
                break;

            case IconKind.Search:
                g.DrawEllipse(pen, x + 3 * u, y + 3 * u, 10 * u, 10 * u);
                g.DrawLine(pen, x + 11.4f * u, y + 11.4f * u, x + 17 * u, y + 17 * u);
                break;
        }
        g.SmoothingMode = old;
    }

    // ---------- Janela (barra de título escura, estilo Windows 11) ----------
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static void StyleWindow(IntPtr handle)
    {
        try
        {
            int on = 1;
            DwmSetWindowAttribute(handle, 20, ref on, sizeof(int));   // modo escuro (Win10 20H1+/Win11)
            DwmSetWindowAttribute(handle, 19, ref on, sizeof(int));   // modo escuro (builds antigas)
            int cap = Bg.R | (Bg.G << 8) | (Bg.B << 16);
            DwmSetWindowAttribute(handle, 35, ref cap, sizeof(int));  // cor da barra de título (Win11)
            int txt = 0x00FFFFFF;
            DwmSetWindowAttribute(handle, 36, ref txt, sizeof(int));  // cor do texto da barra (Win11)
            int canto = 2;
            DwmSetWindowAttribute(handle, 33, ref canto, sizeof(int)); // cantos arredondados
        }
        catch { }
    }
}
