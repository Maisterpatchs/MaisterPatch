using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

namespace MaisterPatch.UI;

internal static class JanelaAtiva
{
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    public static IntPtr Handle() => GetForegroundWindow();

    public static int Pid()
    {
        try
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return 0;
            GetWindowThreadProcessId(h, out uint pid);
            return (int)pid;
        }
        catch { return 0; }
    }
}

internal sealed class FpsAmostra
{
    public int Pid;
    public string Processo = "";
    public int Fps;
    public double FrameMs;
    public int Low1;
}

// ======================================================================
//  Captura de FPS por ETW (mesma técnica do PresentMon): conta os eventos
//  de Present do DXGI (DirectX 10/11/12) e do Direct3D 9 de cada processo.
// ======================================================================
internal sealed class FpsMonitor : IDisposable
{
    private const string SessionName = "MaisterPatchFps";
    private static readonly Guid DxgiGuid = new Guid("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3d9Guid = new Guid("783ACA0A-790E-4D7F-8451-AA850511C6B9");

    private TraceEventSession? session;
    private Thread? thread;
    private readonly object gate = new object();
    private readonly Dictionary<long, Queue<long>> filas = new Dictionary<long, Queue<long>>();

    public bool Running { get; private set; }
    public string Erro { get; private set; } = "";

    public bool Start()
    {
        try
        {
            try { TraceEventSession.GetActiveSession(SessionName)?.Stop(); } catch { }

            session = new TraceEventSession(SessionName) { StopOnDispose = true };
            session.EnableProvider(DxgiGuid, TraceEventLevel.Verbose, ulong.MaxValue);
            try { session.EnableProvider(D3d9Guid, TraceEventLevel.Verbose, ulong.MaxValue); } catch { }

            var origem = session.Source;
            origem.AllEvents += OnEvento;
            thread = new Thread(() => { try { origem.Process(); } catch { } })
            {
                IsBackground = true,
                Name = "MaisterPatch-FPS"
            };
            thread.Start();
            Running = true;
            return true;
        }
        catch (Exception ex)
        {
            Erro = ex.Message;
            Dispose();
            return false;
        }
    }

    private void OnEvento(TraceEvent data)
    {
        int id = (int)data.ID;
        int api;
        if (id == 42 && data.ProviderGuid == DxgiGuid) api = 0;          // DXGI Present_Start
        else if (id == 1 && data.ProviderGuid == D3d9Guid) api = 1;      // D3D9 Present_Start
        else return;

        long chave = ((long)data.ProcessID << 1) | (long)api;
        long ts = Stopwatch.GetTimestamp();
        lock (gate)
        {
            if (!filas.TryGetValue(chave, out var q))
            {
                q = new Queue<long>();
                filas[chave] = q;
            }
            q.Enqueue(ts);
        }
    }

    private static string NomeProcesso(int pid)
    {
        try
        {
            using (var p = Process.GetProcessById(pid)) return p.ProcessName;
        }
        catch { return ""; }
    }

    public FpsAmostra? Calcular(int pidPreferido, int pidProprio)
    {
        long agora = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        var melhor = new Dictionary<int, (long Key, int C)>();

        lock (gate)
        {
            var vazias = new List<long>();
            foreach (var kv in filas)
            {
                var q = kv.Value;
                while (q.Count > 0 && agora - q.Peek() > 5 * freq) q.Dequeue();
                if (q.Count == 0) { vazias.Add(kv.Key); continue; }

                int c = 0;
                foreach (var t in q) if (agora - t <= freq) c++;

                int pid = (int)(kv.Key >> 1);
                if (!melhor.TryGetValue(pid, out var atual) || c > atual.C) melhor[pid] = (kv.Key, c);
            }
            foreach (var k in vazias) filas.Remove(k);
        }

        int escolhido = 0;
        if (pidPreferido != 0 && pidPreferido != pidProprio && melhor.TryGetValue(pidPreferido, out var pref) && pref.C >= 3)
        {
            escolhido = pidPreferido;
        }
        else
        {
            foreach (var kv in melhor.OrderByDescending(x => x.Value.C))
            {
                if (kv.Key == pidProprio || kv.Value.C < 5) continue;
                if (NomeProcesso(kv.Key).Equals("dwm", StringComparison.OrdinalIgnoreCase)) continue;
                escolhido = kv.Key;
                break;
            }
        }
        if (escolhido == 0) return null;

        var sel = melhor[escolhido];
        long[] ts;
        lock (gate) { ts = filas.TryGetValue(sel.Key, out var qs) ? qs.ToArray() : new long[0]; }

        var intervalos = new List<double>();
        for (int i = 1; i < ts.Length; i++) intervalos.Add((ts[i] - ts[i - 1]) * 1000.0 / freq);

        int fps = sel.C;
        int low = fps;
        if (intervalos.Count >= 30)
        {
            int qtd = Math.Max(1, intervalos.Count / 100);
            double pior = intervalos.OrderByDescending(x => x).Take(qtd).Average();
            if (pior > 0) low = (int)Math.Min(fps, Math.Round(1000.0 / pior));
        }

        return new FpsAmostra
        {
            Pid = escolhido,
            Processo = NomeProcesso(escolhido),
            Fps = fps,
            FrameMs = fps > 0 ? 1000.0 / fps : 0,
            Low1 = low
        };
    }

    public void Dispose()
    {
        Running = false;
        try { session?.Source?.StopProcessing(); } catch { }
        try { session?.Dispose(); } catch { }
        session = null;
        try { thread?.Join(1500); } catch { }
        thread = null;
    }
}

// ======================================================================
//  Overlay do FPS: janela sempre no topo, sem foco e que ignora cliques
// ======================================================================
internal sealed class FpsOverlay : Form
{
    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    private string l1 = "-- FPS", l2 = "", l3 = "";
    private Color cor = Theme.TextHi;

    /// <summary>0 = superior esquerdo, 1 = superior direito, 2 = inferior esquerdo, 3 = inferior direito.</summary>
    [System.ComponentModel.Browsable(false), System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public int Canto { get; set; }

    public FpsOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        BackColor = Color.FromArgb(18, 18, 18);
        Opacity = 0.88;
        DoubleBuffered = true;
        Size = new Size(this.Px(210), this.Px(88));
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080;   // WS_EX_TOOLWINDOW
            cp.ExStyle |= 0x08000000;   // WS_EX_NOACTIVATE
            cp.ExStyle |= 0x00000020;   // WS_EX_TRANSPARENT (cliques passam para o jogo)
            return cp;
        }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        using (var p = Theme.Round(new RectangleF(0, 0, Width, Height), this.Px(10)))
        {
            var antiga = Region;
            Region = new Region(p);
            antiga?.Dispose();
        }
    }

    public void Atualizar(string linha1, Color corFps, string linha2, string linha3)
    {
        l1 = linha1; cor = corFps; l2 = linha2; l3 = linha3;
        Invalidate();
    }

    public void Posicionar()
    {
        IntPtr fg = JanelaAtiva.Handle();
        Screen tela = fg != IntPtr.Zero ? Screen.FromHandle(fg) : (Screen.PrimaryScreen ?? Screen.AllScreens[0]);
        Rectangle b = tela.Bounds;
        int m = this.Px(16);
        int x = (Canto == 1 || Canto == 3) ? b.Right - Width - m : b.Left + m;
        int y = (Canto == 2 || Canto == 3) ? b.Bottom - Height - m : b.Top + m;
        if (Location.X != x || Location.Y != y) Location = new Point(x, y);
    }

    public void ReafirmarTopo()
    {
        if (!IsHandleCreated) return;
        // HWND_TOPMOST, NOSIZE | NOMOVE | NOACTIVATE | SHOWWINDOW
        SetWindowPos(Handle, (IntPtr)(-1), 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        int pad = this.Px(14);
        int w = Width - pad * 2;
        const TextFormatFlags fl = TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis;
        Theme.DrawText(g, l1, Theme.FPageTitle, new Rectangle(pad, this.Px(6), w, this.Px(40)), cor, fl);
        Theme.DrawText(g, l2, Theme.FSmall, new Rectangle(pad, this.Px(46), w, this.Px(18)), Theme.TextDim, fl);
        Theme.DrawText(g, l3, Theme.FSmall, new Rectangle(pad, this.Px(64), w, this.Px(18)), Theme.TextMute, fl);
    }
}
