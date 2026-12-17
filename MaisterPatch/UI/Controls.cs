using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace MaisterPatch.UI;

internal interface IMeasurable { int GetHeightFor(int width); }

internal enum OptionKind { Toggle, Action }
internal enum Severity { Normal, Attention, High }
internal enum BtnStyle { Primary, Subtle, Danger }

/// <summary>Painel com buffer duplo (evita flicker ao redimensionar).</summary>
internal class BufferedPanel : Panel
{
    public BufferedPanel()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
}

// ======================================================================
//  Barra de rolagem fina (estilo Windows 11)
// ======================================================================
internal sealed class ThinScrollBar : Control
{
    private int content = 1, view = 1, value;
    private bool hover, drag;
    private int dragDelta;
    public event Action<int>? Scrolled;

    public ThinScrollBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Bg;
        Visible = false;
    }

    public void Configure(int contentHeight, int viewHeight, int val)
    {
        content = Math.Max(1, contentHeight);
        view = Math.Max(1, viewHeight);
        value = Math.Clamp(val, 0, Math.Max(0, content - view));
        bool need = content > view;
        if (Visible != need) Visible = need;
        Invalidate();
    }

    private int ThumbHeight() => Math.Max(this.Px(32), (int)((long)Height * view / content));

    private int ThumbTop()
    {
        int range = Height - ThumbHeight();
        int maxV = content - view;
        return maxV <= 0 ? 0 : (int)((long)range * value / maxV);
    }

    private void SetValue(int v)
    {
        int nv = Math.Clamp(v, 0, Math.Max(0, content - view));
        if (nv == value) return;
        value = nv;
        Invalidate();
        Scrolled?.Invoke(value);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        if (content <= view) return;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int w = (hover || drag) ? this.Px(6) : this.Px(3);
        var r = new RectangleF((Width - w) / 2f, ThumbTop() + 2, w, ThumbHeight() - 4);
        using var path = Theme.Round(r, w / 2f);
        using var b = new SolidBrush(Color.FromArgb(drag ? 190 : hover ? 150 : 100, 255, 255, 255));
        g.FillPath(b, path);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || content <= view) return;
        int tt = ThumbTop(), th = ThumbHeight();
        if (e.Y >= tt && e.Y <= tt + th) { drag = true; dragDelta = e.Y - tt; Capture = true; }
        else SetValue(value + (e.Y < tt ? -view : view));
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!drag) return;
        int range = Height - ThumbHeight();
        if (range <= 0) return;
        int top = Math.Clamp(e.Y - dragDelta, 0, range);
        SetValue((int)((long)top * (content - view) / range));
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        drag = false;
        Capture = false;
        Invalidate();
    }
}

// ======================================================================
//  Página rolável com grade responsiva (1 a N colunas conforme a largura)
// ======================================================================
internal sealed class PageView : Control
{
    private readonly List<Control> items = new();
    private readonly Dictionary<Control, int> tops = new();
    private readonly ThinScrollBar bar = new();
    private int scrollY, contentH;

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int MinColumnWidth { get; set; } = 430;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int MaxColumns { get; set; } = 4;

    public PageView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        BackColor = Theme.Bg;
        Controls.Add(bar);
        bar.Scrolled += v => { scrollY = v; Reposition(); };
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x02000000; // WS_EX_COMPOSITED: rolagem e redimensionamento sem flicker
            return cp;
        }
    }

    public void AddItem(Control c)
    {
        items.Add(c);
        Controls.Add(c);
        bar.BringToFront();
        LayoutItems();
    }

    public void Relayout() => LayoutItems();

    public void Clear()
    {
        foreach (var it in items)
        {
            Controls.Remove(it);
            it.Dispose();
        }
        items.Clear();
        tops.Clear();
        scrollY = 0;
        LayoutItems();
    }

    public void ScrollBy(int delta)
    {
        int max = Math.Max(0, contentH - Height);
        int nv = Math.Clamp(scrollY + delta, 0, max);
        if (nv == scrollY) return;
        scrollY = nv;
        Reposition();
        bar.Configure(contentH, Height, scrollY);
    }

    private void Reposition()
    {
        foreach (var kv in tops)
        {
            int t = kv.Value - scrollY;
            if (kv.Key.Top != t) kv.Key.Top = t;
        }
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutItems(); }
    protected override void OnVisibleChanged(EventArgs e) { base.OnVisibleChanged(e); if (Visible) LayoutItems(); }

    private void LayoutItems()
    {
        if (Width <= 0 || Height <= 0) return;

        int gap = this.Px(12);
        int pad = Theme.PagePad(this, Width);
        int usable = Math.Max(this.Px(200), Width - pad * 2);
        int minCol = this.Px(MinColumnWidth);
        int cols = Math.Clamp((usable + gap) / (minCol + gap), 1, MaxColumns);
        int colW = (usable - gap * (cols - 1)) / cols;

        int y = this.Px(4);
        int rowH = 0;
        var row = new List<Control>();
        tops.Clear();

        void Flush()
        {
            if (row.Count == 0) return;
            int x = pad;
            foreach (var c in row)
            {
                tops[c] = y;
                c.SetBounds(x, y - scrollY, colW, rowH);
                x += colW + gap;
            }
            y += rowH + gap;
            row.Clear();
            rowH = 0;
        }

        foreach (var c in items)
        {
            if (c is SectionHeader sh)
            {
                Flush();
                y += this.Px(6);
                int h = sh.PreferredHeight(this);
                tops[c] = y;
                c.SetBounds(pad, y - scrollY, usable, h);
                y += h + this.Px(8);
            }
            else if (c is IMeasurable m)
            {
                row.Add(c);
                rowH = Math.Max(rowH, m.GetHeightFor(colW));
                if (row.Count == cols) Flush();
            }
        }
        Flush();

        contentH = y + pad;
        int maxScroll = Math.Max(0, contentH - Height);
        if (scrollY > maxScroll)
        {
            scrollY = maxScroll;
            Reposition();
        }

        int bw = this.Px(14);
        bar.SetBounds(Width - bw, 0, bw, Height);
        bar.Configure(contentH, Height, scrollY);
    }
}

// ======================================================================
//  Título de seção dentro de uma página
// ======================================================================
internal sealed class SectionHeader : Control
{
    public SectionHeader(string texto)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Bg;
        Text = texto;
    }

    public int PreferredHeight(Control escala) => escala.Px(22);

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Bg);
        var r = new Rectangle(this.Px(2), 0, Width - this.Px(2), Height);
        Theme.DrawText(e.Graphics, Text, Theme.FTitle, r, Theme.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

// ======================================================================
//  Cartão de opção: alternância (aplicar/desfazer) ou botão de ação
// ======================================================================
internal sealed class OptionCard : Control, IMeasurable
{
    private bool hover, pressed, isChecked, busy;
    private int cacheW = -1, cacheH;

    public string OptionId { get; }
    public string Titulo { get; private set; }
    public string? Descricao { get; private set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string AcaoTexto { get; set; } = "Executar";
    public OptionKind Kind { get; }
    public Severity Sev { get; }

    public OptionCard(string id, string titulo, string? descricao, OptionKind kind, Severity sev)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardDoubleClick, false);
        TabStop = true;
        BackColor = Theme.Bg;
        Cursor = Cursors.Hand;
        OptionId = id;
        Titulo = titulo;
        Descricao = descricao;
        Kind = kind;
        Sev = sev;
        Text = titulo;
        AccessibleName = titulo;
    }

    /// <summary>Troca o título e a descrição do cartão (ex.: mostrar a tecla de atalho atual).</summary>
    public void Atualizar(string titulo, string? descricao)
    {
        Titulo = titulo;
        Descricao = descricao;
        Text = titulo;
        cacheW = -1;
        Invalidate();
        (Parent as PageView)?.Relayout();
    }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Checked
    {
        get => isChecked;
        set { if (isChecked == value) return; isChecked = value; Invalidate(); }
    }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Busy
    {
        get => busy;
        set { busy = value; Cursor = value ? Cursors.WaitCursor : Cursors.Hand; Invalidate(); }
    }

    public string? EstadoTexto { get; private set; }
    public Color EstadoCor { get; private set; } = Theme.Accent;

    /// <summary>Selo com o estado real detectado no sistema (ex.: JÁ ATIVO, DIVERGENTE). Null remove o selo.</summary>
    public void DefinirEstado(string? texto, Color cor)
    {
        if (EstadoTexto == texto && EstadoCor.ToArgb() == cor.ToArgb()) return;
        EstadoTexto = texto;
        EstadoCor = cor;
        cacheW = -1;
        Invalidate();
    }

    private List<(string Texto, Color Cor)> Chips()
    {
        var l = new List<(string Texto, Color Cor)>();
        if (Sev == Severity.High) l.Add(("ALTO RISCO", Theme.Danger));
        else if (Sev == Severity.Attention) l.Add(("ATENÇÃO", Theme.Warn));
        if (!string.IsNullOrEmpty(EstadoTexto)) l.Add((EstadoTexto!, EstadoCor));
        return l;
    }

    private int ChipW(string t) => Theme.Measure(t, Theme.FTiny, 10000, TextFormatFlags.SingleLine).Width + this.Px(16);

    private int ChipsWidth()
    {
        int w = 0;
        foreach (var ch in Chips()) w += ChipW(ch.Texto) + this.Px(6);
        return w;
    }

    private int ControlWidth() => Kind == OptionKind.Toggle ? this.Px(40) : this.Px(92);

    private int TextWidth(int cardW)
    {
        int padX = this.Px(16);
        int right = padX + ControlWidth() + this.Px(12);
        int chips = ChipsWidth();
        if (chips > 0) right += chips + this.Px(6);
        return Math.Max(this.Px(80), cardW - padX - right);
    }

    public int GetHeightFor(int width)
    {
        if (width == cacheW) return cacheH;
        int tw = TextWidth(width);
        int titleH = Theme.Measure(Titulo, Theme.FTitle, tw).Height;
        int descH = string.IsNullOrEmpty(Descricao) ? 0 : Theme.Measure(Descricao!, Theme.FSmall, tw).Height + this.Px(2);
        cacheH = Math.Max(this.Px(60), this.Px(26) + titleH + descH);
        cacheW = width;
        return cacheH;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        Color fill = pressed ? Theme.CardPressed : hover ? Theme.CardHover : Theme.Card;
        using (var path = Theme.Round(r, this.Px(8)))
        {
            using var b = new SolidBrush(fill);
            g.FillPath(b, path);
            using var pen = new Pen(Focused && ShowFocusCues ? Theme.Accent : Theme.Stroke, 1f);
            g.DrawPath(pen, path);
        }

        int padX = this.Px(16);
        int tw = TextWidth(Width);
        int titleH = Theme.Measure(Titulo, Theme.FTitle, tw).Height;
        int descH = string.IsNullOrEmpty(Descricao) ? 0 : Theme.Measure(Descricao!, Theme.FSmall, tw).Height;
        int block = titleH + (descH > 0 ? descH + this.Px(2) : 0);
        int y = Math.Max(this.Px(12), (Height - block) / 2);
        const TextFormatFlags wrap = TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak;

        Theme.DrawText(g, Titulo, Theme.FTitle, new Rectangle(padX, y, tw, titleH), Theme.TextHi, wrap);
        if (descH > 0)
            Theme.DrawText(g, Descricao!, Theme.FSmall, new Rectangle(padX, y + titleH + this.Px(2), tw, descH), Theme.TextMute, wrap);

        int cx = Width - padX;
        int cw = ControlWidth();
        if (Kind == OptionKind.Toggle)
            DrawToggle(g, new Rectangle(cx - cw, (Height - this.Px(20)) / 2, cw, this.Px(20)));
        else
            DrawAction(g, new Rectangle(cx - cw, (Height - this.Px(28)) / 2, cw, this.Px(28)));
        cx -= cw + this.Px(12);

        var chips = Chips();
        for (int i = chips.Count - 1; i >= 0; i--)
        {
            Color cc = chips[i].Cor;
            int cwid = ChipW(chips[i].Texto);
            var cr = new Rectangle(cx - cwid, (Height - this.Px(20)) / 2, cwid, this.Px(20));
            using var cp = Theme.Round(cr, cr.Height / 2f);
            using var cb = new SolidBrush(Color.FromArgb(34, cc));
            g.FillPath(cb, cp);
            using var cpen = new Pen(Color.FromArgb(90, cc), 1f);
            g.DrawPath(cpen, cp);
            Theme.DrawText(g, chips[i].Texto, Theme.FTiny, cr, cc,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
            cx -= cwid + this.Px(6);
        }
    }

    private void DrawToggle(Graphics g, Rectangle r)
    {
        var rf = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
        using (var path = Theme.Round(rf, rf.Height / 2f))
        {
            if (isChecked)
            {
                using var b = new SolidBrush(busy ? Theme.AccentDim : Theme.Accent);
                g.FillPath(b, path);
            }
            else
            {
                using var pen = new Pen(Theme.TextDim, 1f);
                g.DrawPath(pen, path);
            }
        }
        int kd = (hover || pressed) ? this.Px(14) : this.Px(12);
        int kx = isChecked ? r.Right - this.Px(4) - kd : r.X + this.Px(4);
        int ky = r.Y + (r.Height - kd) / 2;
        using var kb = new SolidBrush(isChecked ? Color.FromArgb(24, 24, 24) : Theme.TextDim);
        g.FillEllipse(kb, kx, ky, kd, kd);
    }

    private void DrawAction(Graphics g, Rectangle r)
    {
        var rf = new RectangleF(r.X + 0.5f, r.Y + 0.5f, r.Width - 1f, r.Height - 1f);
        Color f = pressed ? Color.FromArgb(46, 46, 46) : hover ? Color.FromArgb(64, 64, 64) : Color.FromArgb(54, 54, 54);
        using var path = Theme.Round(rf, this.Px(6));
        using var b = new SolidBrush(f);
        g.FillPath(b, path);
        using var pen = new Pen(Color.FromArgb(78, 78, 78), 1f);
        g.DrawPath(pen, path);
        Theme.DrawText(g, busy ? "Executando…" : AcaoTexto, Theme.FSmall, r, Theme.TextHi,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); }
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; OnClick(EventArgs.Empty); }
        base.OnKeyDown(e);
    }
}

// ======================================================================
//  Item de navegação da barra lateral
// ======================================================================
internal sealed class NavButton : Control
{
    private bool hover, selected, collapsed;

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public IconKind Icon { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color? IconColor { get; set; }

    public NavButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardDoubleClick, false);
        BackColor = Theme.Sidebar;
        Cursor = Cursors.Hand;
    }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Selected { get => selected; set { selected = value; Invalidate(); } }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Collapsed { get => collapsed; set { if (collapsed == value) return; collapsed = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Sidebar);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (selected || hover)
        {
            var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
            using var path = Theme.Round(r, this.Px(6));
            using var b = new SolidBrush(Color.FromArgb(selected ? 24 : 13, 255, 255, 255));
            g.FillPath(b, path);
        }
        if (selected)
        {
            var pill = new RectangleF(this.Px(1), (Height - this.Px(16)) / 2f, this.Px(3), this.Px(16));
            using var pp = Theme.Round(pill, this.Px(2));
            using var pb = new SolidBrush(Theme.Accent);
            g.FillPath(pb, pp);
        }

        int sz = this.Px(18);
        int ix = collapsed ? (Width - sz) / 2 : this.Px(16);
        Color ic = IconColor ?? (selected ? Theme.Accent : Theme.TextDim);
        Theme.DrawIcon(g, Icon, new RectangleF(ix, (Height - sz) / 2f, sz, sz), ic);

        if (!collapsed)
        {
            int tx = ix + sz + this.Px(12);
            Theme.DrawText(g, Text, Theme.FBody, new Rectangle(tx, 0, Width - tx - this.Px(8), Height),
                selected ? Theme.TextHi : Theme.TextDim,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; OnClick(EventArgs.Empty); }
        base.OnKeyDown(e);
    }
}

// ======================================================================
//  Medidor (RAM / CPU / disco) com barra fina
// ======================================================================
internal sealed class MetricBar : Control
{
    private int pct = -1;
    private string valor = "";

    private bool compacto;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Titulo { get; set; } = "";

    /// <summary>Modo compacto: só o texto (título e valor), sem a barra. Usado quando falta altura.</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Compacto { get => compacto; set { if (compacto == value) return; compacto = value; Invalidate(); } }

    public MetricBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Sidebar;
    }

    public void Set(int percent, string texto)
    {
        if (pct == percent && valor == texto) return;
        pct = percent;
        valor = texto;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Sidebar);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var linha = new Rectangle(0, 0, Width, this.Px(18));
        Theme.DrawText(g, Titulo, Theme.FSmall, linha, Theme.TextDim,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);
        Theme.DrawText(g, valor, Theme.FSmall, linha, Theme.TextMute,
            TextFormatFlags.Right | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        if (compacto) return;

        float ty = this.Px(24), th = this.Px(5);
        var track = new RectangleF(0, ty, Width, th);
        using (var tp = Theme.Round(track, th / 2f))
        using (var tb = new SolidBrush(Color.FromArgb(64, 64, 64)))
            g.FillPath(tb, tp);

        if (pct > 0)
        {
            float fw = Math.Max(th, Width * Math.Clamp(pct, 0, 100) / 100f);
            Color c = pct >= 90 ? Theme.Danger : pct >= 75 ? Theme.Warn : Theme.Accent;
            using var fp = Theme.Round(new RectangleF(0, ty, fw, th), th / 2f);
            using var fb = new SolidBrush(c);
            g.FillPath(fb, fp);
        }
    }
}

// ======================================================================
//  Botão no estilo Fluent
// ======================================================================
internal sealed class FluentButton : Control
{
    private bool hover, pressed;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public BtnStyle Style { get; set; } = BtnStyle.Subtle;

    public FluentButton()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        SetStyle(ControlStyles.StandardDoubleClick, false);
        BackColor = Theme.Bg;
        Cursor = Cursors.Hand;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        Color fill, border, text;
        if (!Enabled)
        {
            fill = Color.FromArgb(48, 48, 48); border = Color.FromArgb(54, 54, 54); text = Color.FromArgb(125, 125, 125);
        }
        else if (Style == BtnStyle.Primary)
        {
            fill = pressed ? Color.FromArgb(0, 92, 168) : hover ? Color.FromArgb(24, 134, 222) : Theme.AccentFill;
            border = fill; text = Color.White;
        }
        else if (Style == BtnStyle.Danger)
        {
            fill = pressed ? Color.FromArgb(52, 36, 36) : hover ? Color.FromArgb(70, 44, 44) : Color.FromArgb(58, 40, 40);
            border = Color.FromArgb(100, 60, 60); text = Color.FromArgb(255, 140, 140);
        }
        else
        {
            fill = pressed ? Color.FromArgb(42, 42, 42) : hover ? Color.FromArgb(62, 62, 62) : Color.FromArgb(52, 52, 52);
            border = Color.FromArgb(76, 76, 76); text = Theme.TextHi;
        }

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.Round(r, this.Px(6));
        using var b = new SolidBrush(fill);
        g.FillPath(b, path);
        using var pen = new Pen(Focused && ShowFocusCues ? Theme.Accent : border, 1f);
        g.DrawPath(pen, path);
        Theme.DrawText(g, Text, Theme.FTitle, ClientRectangle, text,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) { pressed = true; Invalidate(); }
        base.OnMouseDown(e);
    }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }
    protected override void OnGotFocus(EventArgs e) { Invalidate(); base.OnGotFocus(e); }
    protected override void OnLostFocus(EventArgs e) { Invalidate(); base.OnLostFocus(e); }
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter) { e.Handled = true; OnClick(EventArgs.Empty); }
        base.OnKeyDown(e);
    }
}

// ======================================================================
//  Barra de progresso fina (determinada ou indeterminada)
// ======================================================================
internal sealed class SlimProgress : Control
{
    private int value;
    private bool indeterminate;
    private float phase = -0.3f;
    private readonly System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer { Interval = 25 };

    public SlimProgress()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Bg;
        anim.Tick += (s, e) =>
        {
            phase += 0.02f;
            if (phase > 1.0f) phase = -0.3f;
            Invalidate();
        };
    }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Value
    {
        get => value;
        set { int v = Math.Clamp(value, 0, 100); if (this.value == v) return; this.value = v; Invalidate(); }
    }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Indeterminate
    {
        get => indeterminate;
        set
        {
            if (indeterminate == value) return;
            indeterminate = value;
            if (value) anim.Start(); else anim.Stop();
            Invalidate();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) anim.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var track = new RectangleF(0, 0, Width, Height);
        using var tp = Theme.Round(track, Height / 2f);
        using (var tb = new SolidBrush(Color.FromArgb(62, 62, 62)))
            g.FillPath(tb, tp);

        using var fb = new SolidBrush(Theme.Accent);
        if (indeterminate)
        {
            g.SetClip(tp);
            g.FillRectangle(fb, Width * phase, 0, Width * 0.3f, Height);
            g.ResetClip();
        }
        else if (value > 0)
        {
            using var fp = Theme.Round(new RectangleF(0, 0, Math.Max(Height, Width * value / 100f), Height), Height / 2f);
            g.FillPath(fb, fp);
        }
    }
}

// ======================================================================
//  Cabeçalho da página (título + subtítulo)
// ======================================================================
internal sealed class PageHeader : Control
{
    private string titulo = "", subtitulo = "";

    /// <summary>Largura (a partir da borda direita) ocupada por controles do cabeçalho; limita só o título.</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int ReservaDireita { get; set; }

    public PageHeader()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Bg;
    }

    public void Definir(string t, string s)
    {
        titulo = t;
        subtitulo = s;
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        int pad = Theme.PagePad(this, Width);
        int w = Math.Max(10, Width - pad * 2);
        int wt = ReservaDireita > 0 ? Math.Max(10, Width - ReservaDireita - pad - this.Px(16)) : w;
        Theme.DrawText(g, titulo, Theme.FPageTitle, new Rectangle(pad, this.Px(20), wt, this.Px(40)), Theme.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        Theme.DrawText(g, subtitulo, Theme.FBody, new Rectangle(pad, this.Px(62), w, this.Px(22)), Theme.TextMute,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
    }
}

// ======================================================================
//  Roteia a roda do mouse para a página ativa (mesmo com o mouse sobre um cartão)
// ======================================================================
internal sealed class WheelRouter : IMessageFilter
{
    private readonly Form owner;
    private readonly Func<PageView?> active;

    public WheelRouter(Form owner, Func<PageView?> active)
    {
        this.owner = owner;
        this.active = active;
    }

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg != 0x020A) return false;               // WM_MOUSEWHEEL
        if (Form.ActiveForm != owner) return false;
        var view = active();
        if (view == null || !view.Visible) return false;
        if (!view.RectangleToScreen(view.ClientRectangle).Contains(Cursor.Position)) return false;

        int delta = unchecked((short)(m.WParam.ToInt64() >> 16));
        view.ScrollBy(-delta * view.Px(70) / 120);
        return true;
    }
}

// ======================================================================
//  Caixa de busca com filtro atrasado (debounce)
// ======================================================================
internal sealed class SearchBox : Control
{
    private readonly TextBox tb = new TextBox { BorderStyle = BorderStyle.None };
    private readonly System.Windows.Forms.Timer deb = new System.Windows.Forms.Timer { Interval = 220 };
    public event EventHandler? QueryChanged;

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, string lParam);

    public SearchBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Bg;
        tb.BackColor = Theme.Card;
        tb.ForeColor = Theme.TextHi;
        tb.Font = Theme.FBody;
        Controls.Add(tb);

        tb.HandleCreated += (s, e) => SendMessage(tb.Handle, 0x1501, (IntPtr)1, "Buscar tweaks…  (Ctrl+F)");
        tb.TextChanged += (s, e) => { deb.Stop(); deb.Start(); };
        tb.GotFocus += (s, e) => Invalidate();
        tb.LostFocus += (s, e) => Invalidate();
        tb.KeyDown += (s, e) =>
        {
            if (e.KeyCode == Keys.Escape) { e.SuppressKeyPress = true; Clear(); }
        };
        deb.Tick += (s, e) => { deb.Stop(); QueryChanged?.Invoke(this, EventArgs.Empty); };
    }

    public string Query => tb.Text;

    public void Clear()
    {
        bool tinha = tb.Text.Length > 0;
        tb.Text = "";
        deb.Stop();
        if (tinha) QueryChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FocusBox()
    {
        tb.Focus();
        tb.SelectAll();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        int x = this.Px(38);
        tb.SetBounds(x, Math.Max(0, (Height - tb.Height) / 2), Math.Max(10, Width - x - this.Px(12)), tb.Height);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) deb.Dispose();
        base.Dispose(disposing);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using var path = Theme.Round(r, this.Px(6));
        using var b = new SolidBrush(Theme.Card);
        g.FillPath(b, path);
        using var pen = new Pen(tb.Focused ? Theme.Accent : Theme.Stroke, 1f);
        g.DrawPath(pen, path);
        int sz = this.Px(16);
        Theme.DrawIcon(g, IconKind.Search, new RectangleF(this.Px(12), (Height - sz) / 2f, sz, sz), Theme.TextMute);
    }
}

// ======================================================================
//  Cartão de métrica (valor grande + detalhe + barra + mini gráfico)
// ======================================================================
internal sealed class InfoTile : Control, IMeasurable
{
    private readonly List<float> hist = new List<float>();
    private string titulo = "";
    private string valor = "--", detalhe = "";
    private int pct = -1;

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AutoEscala { get; set; }
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public float EscalaMax { get; set; } = 100f;
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public Color? CorFixa { get; set; }

    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string Titulo
    {
        get => titulo;
        set { if (titulo == value) return; titulo = value; Invalidate(); }
    }

    public InfoTile(string titulo)
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint |
                 ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        SetStyle(ControlStyles.Selectable, false);
        BackColor = Theme.Bg;
        this.titulo = titulo;
    }

    public int GetHeightFor(int width) => this.Px(132);

    /// <summary>percent &lt; 0 oculta a barra; amostra (se houver) entra no mini gráfico.</summary>
    public void Atualizar(string v, string d, int percent, float? amostra)
    {
        valor = v;
        detalhe = d;
        pct = percent;
        if (amostra.HasValue)
        {
            hist.Add(amostra.Value);
            if (hist.Count > 60) hist.RemoveAt(0);
        }
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Theme.Bg);
        g.SmoothingMode = SmoothingMode.AntiAlias;

        var r = new RectangleF(0.5f, 0.5f, Width - 1.5f, Height - 1.5f);
        using (var path = Theme.Round(r, this.Px(8)))
        {
            using var b = new SolidBrush(Theme.Card);
            g.FillPath(b, path);
            using var pen = new Pen(Theme.Stroke, 1f);
            g.DrawPath(pen, path);
        }

        int pad = this.Px(16);
        int w = Width - pad * 2;
        Color cor = CorFixa ?? (pct >= 90 ? Theme.Danger : pct >= 75 ? Theme.Warn : Theme.Accent);

        Theme.DrawText(g, titulo, Theme.FSmall, new Rectangle(pad, this.Px(12), w, this.Px(18)), Theme.TextMute,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        int vy = this.Px(32), vh = this.Px(40);
        int leftW = (int)(w * 0.52f);
        Theme.DrawText(g, valor, Theme.FPageTitle, new Rectangle(pad, vy, leftW, vh), Theme.TextHi,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);

        // mini gráfico à direita do valor
        if (hist.Count >= 2)
        {
            float gx = pad + leftW + this.Px(12), gw = w - leftW - this.Px(12);
            float gy = vy, gh = vh;
            float max = AutoEscala ? Math.Max(hist.Max(), 1f) : EscalaMax;
            float passo = gw / 59f;
            var pts = new PointF[hist.Count];
            for (int i = 0; i < hist.Count; i++)
            {
                float x = gx + gw - (hist.Count - 1 - i) * passo;
                float y = gy + gh - Math.Clamp(hist[i] / max, 0f, 1f) * gh;
                pts[i] = new PointF(x, y);
            }
            var area = new PointF[pts.Length + 2];
            Array.Copy(pts, area, pts.Length);
            area[pts.Length] = new PointF(pts[pts.Length - 1].X, gy + gh);
            area[pts.Length + 1] = new PointF(pts[0].X, gy + gh);
            using (var fb = new SolidBrush(Color.FromArgb(46, cor))) g.FillPolygon(fb, area);
            using (var lp = new Pen(cor, 1.6f)) { lp.LineJoin = LineJoin.Round; g.DrawLines(lp, pts); }
        }

        int barH = this.Px(5);
        int barY = Height - pad + this.Px(2) - barH;
        int dy = vy + vh + this.Px(2);
        int dh = Math.Max(this.Px(16), barY - dy - this.Px(6));
        Theme.DrawText(g, detalhe, Theme.FSmall, new Rectangle(pad, dy, w, dh), Theme.TextDim,
            TextFormatFlags.Left | TextFormatFlags.Top | TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis);

        if (pct >= 0)
        {
            using (var tp = Theme.Round(new RectangleF(pad, barY, w, barH), barH / 2f))
            using (var tb = new SolidBrush(Color.FromArgb(64, 64, 64)))
                g.FillPath(tb, tp);
            float fw = Math.Max(barH, w * Math.Clamp(pct, 0, 100) / 100f);
            using (var fp = Theme.Round(new RectangleF(pad, barY, fw, barH), barH / 2f))
            using (var fb2 = new SolidBrush(cor))
                g.FillPath(fb2, fp);
        }
    }
}
