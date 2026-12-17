using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using MaisterPatch.UI;

namespace MaisterPatch;

public partial class Form1
{
    // ======================================================================
    //  Estado da guia Monitoramento e do monitor de FPS
    // ======================================================================
    [DllImport("user32.dll")] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int HotkeyId = 0x4D50;
    private const uint ModNoRepeat = 0x4000;
    private static readonly string[] NomesCantos = { "Superior esquerdo", "Superior direito", "Inferior esquerdo", "Inferior direito" };

    private Pagina? pMon;
    private SysMonitor? sysMon;
    private FpsMonitor? fps;
    private FpsOverlay? overlay;
    private readonly System.Windows.Forms.Timer fpsTimer = new System.Windows.Forms.Timer { Interval = 250 };

    private readonly InfoTile tCpu = new InfoTile("Processador");
    private readonly InfoTile tRam = new InfoTile("Memória RAM");
    private readonly InfoTile tGpu = new InfoTile("Vídeo (GPU)");
    private readonly InfoTile tRede = new InfoTile("Rede");
    private readonly InfoTile tDiscoAtiv = new InfoTile("Atividade do disco") { };
    private readonly InfoTile tFps = new InfoTile("FPS do aplicativo em primeiro plano");
    private readonly Dictionary<string, InfoTile> tilesDisco = new Dictionary<string, InfoTile>();
    private readonly Dictionary<string, (string Tipo, string Modelo)> tiposDisco = new Dictionary<string, (string Tipo, string Modelo)>();
    private bool tiposEmAndamento, tiposCarregados, psTentado;

    private OptionCard? cardFps, cardHotkey, cardPos;
    private readonly FluentButton btnFpsToggle = new FluentButton { Text = "Ligar FPS", Style = BtnStyle.Primary, Visible = false };
    private readonly FluentButton btnFpsHotkey = new FluentButton { Text = "Atalho: Ctrl + Alt + F", Style = BtnStyle.Subtle, Visible = false };
    private uint hkMods = 3;       // Ctrl + Alt
    private uint hkVk = 0x46;      // F
    private bool hotkeyOk;
    private int fpsCanto = 0;

    // ======================================================================
    //  Configurações (atalho e posição do overlay)
    // ======================================================================
    private static string ConfigFile => Path.Combine(DataDir, "config.txt");

    private void CarregarConfig()
    {
        try
        {
            if (!File.Exists(ConfigFile)) return;
            foreach (var linha in File.ReadAllLines(ConfigFile))
            {
                var p = linha.Split('=', 2);
                if (p.Length != 2) continue;
                if (p[0] == "hotkey")
                {
                    var q = p[1].Split(',');
                    if (q.Length == 2 && uint.TryParse(q[0], out var m) && uint.TryParse(q[1], out var v) && v != 0)
                    {
                        hkMods = m;
                        hkVk = v;
                    }
                }
                else if (p[0] == "fpsCanto" && int.TryParse(p[1], out var c))
                {
                    fpsCanto = Math.Clamp(c, 0, 3);
                }
            }
        }
        catch { }
    }

    private void SalvarConfig()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllLines(ConfigFile, new[] { $"hotkey={hkMods},{hkVk}", $"fpsCanto={fpsCanto}" });
        }
        catch { }
    }

    // ======================================================================
    //  Atalho global (RegisterHotKey)
    // ======================================================================
    private void RegistrarHotkey()
    {
        if (!IsHandleCreated) return;
        try { UnregisterHotKey(Handle, HotkeyId); } catch { }
        hotkeyOk = RegisterHotKey(Handle, HotkeyId, hkMods | ModNoRepeat, hkVk);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x0312 && m.WParam.ToInt32() == HotkeyId)   // WM_HOTKEY
        {
            AlternarFps();
            return;
        }
        base.WndProc(ref m);
    }

    private string TextoHotkey() => HotkeyDialog.Formatar(hkMods, hkVk);

    // Mantém botões do cabeçalho e cartões da guia sincronizados (ligado/desligado e atalho atual)
    private void AtualizarBotoesFps()
    {
        bool ligado = fps != null;
        btnFpsToggle.Text = ligado ? "Desligar FPS" : "Ligar FPS";
        btnFpsToggle.Style = ligado ? BtnStyle.Danger : BtnStyle.Primary;
        btnFpsToggle.Invalidate();
        btnFpsHotkey.Text = "Atalho: " + TextoHotkey();
        btnFpsHotkey.Invalidate();
        if (cardFps != null) cardFps.Checked = ligado;
    }

    private void AtualizarCardHotkey()
    {
        AtualizarBotoesFps();
        cardHotkey?.Atualizar("Tecla de atalho (ligar/desligar): " + TextoHotkey(),
            hotkeyOk ? "Liga e desliga o contador mesmo com o jogo em primeiro plano. Clique em Definir tecla para alterar."
                     : "Não foi possível registrar este atalho (já está em uso por outro programa). Clique para escolher outro.");
    }

    private void AlterarHotkey()
    {
        using (var dlg = new HotkeyDialog(hkMods, hkVk))
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            hkMods = dlg.Mods;
            hkVk = dlg.Vk;
        }
        SalvarConfig();
        RegistrarHotkey();
        AtualizarCardHotkey();
        lbl.Text = hotkeyOk ? "Atalho do FPS definido: " + TextoHotkey()
                            : "Atalho indisponível, outro programa já usa " + TextoHotkey();
    }

    // ======================================================================
    //  Monitor de FPS (liga/desliga)
    // ======================================================================
    private void AlternarFps()
    {
        if (fps != null) PararFps(); else IniciarFps();
        AtualizarBotoesFps();
        try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
    }

    private void IniciarFps()
    {
        var mon = new FpsMonitor();
        if (!mon.Start())
        {
            Msg("Não foi possível iniciar o monitor de FPS.\n\n" + mon.Erro +
                "\n\nÉ necessário executar o programa como administrador.", "Monitor de FPS", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        fps = mon;
        overlay = new FpsOverlay { Canto = fpsCanto };
        overlay.Show();
        overlay.Posicionar();
        fpsTimer.Start();
        tFps.Atualizar("-- FPS", "Aguardando um jogo ou aplicativo gráfico (DirectX 9, 11 ou 12) em primeiro plano…", -1, null);
        lbl.Text = "Monitor de FPS ligado (" + TextoHotkey() + " para desligar).";
    }

    private void PararFps()
    {
        fpsTimer.Stop();
        try { overlay?.Close(); overlay?.Dispose(); } catch { }
        overlay = null;
        var mon = fps;
        fps = null;
        try { mon?.Dispose(); } catch { }
        tFps.Atualizar("Desligado", "Ligue o monitor para ver os FPS do aplicativo em primeiro plano.", -1, null);
        lbl.Text = "Monitor de FPS desligado.";
    }

    private void FpsTick()
    {
        if (fps == null || overlay == null) return;
        var s = fps.Calcular(JanelaAtiva.Pid(), Environment.ProcessId);
        if (s == null)
        {
            overlay.Atualizar("-- FPS", Theme.TextDim, "Aguardando um jogo…", TextoHotkey() + " desliga");
            tFps.Atualizar("-- FPS", "Aguardando um jogo ou aplicativo gráfico (DirectX 9, 11 ou 12) em primeiro plano…", -1, null);
        }
        else
        {
            Color cor = s.Fps >= 60 ? Theme.Ok : s.Fps >= 30 ? Theme.Warn : Theme.Danger;
            string proc = string.IsNullOrEmpty(s.Processo) ? "PID " + s.Pid : s.Processo;
            overlay.Atualizar($"{s.Fps} FPS", cor, $"1% low {s.Low1} · {s.FrameMs:F1} ms", proc);
            tFps.Atualizar($"{s.Fps} FPS", $"{proc} · 1% low {s.Low1} FPS · tempo de quadro {s.FrameMs:F1} ms", -1, s.Fps);
        }
        overlay.Posicionar();
        overlay.ReafirmarTopo();
    }

    private void EncerrarMonitores()
    {
        try { UnregisterHotKey(Handle, HotkeyId); } catch { }
        PararFps();
        fpsTimer.Dispose();
        sysMon?.Dispose();
        sysMon = null;
    }

    // ======================================================================
    //  Construção da guia
    // ======================================================================
    private static string Gb(double g) => g >= 1000 ? (g / 1024.0).ToString("F1", CultureInfo.CurrentCulture) + " TB" : g.ToString("F0", CultureInfo.CurrentCulture) + " GB";

    private static string Vel(double bytesPorSeg)
    {
        if (bytesPorSeg >= 1024 * 1024) return (bytesPorSeg / 1024 / 1024).ToString("F1", CultureInfo.CurrentCulture) + " MB/s";
        if (bytesPorSeg >= 1024) return (bytesPorSeg / 1024).ToString("F0", CultureInfo.CurrentCulture) + " KB/s";
        return bytesPorSeg.ToString("F0", CultureInfo.CurrentCulture) + " B/s";
    }

    private void ConstruirMonitoramento(Pagina pg)
    {
        pMon = pg;
        fpsTimer.Tick += (s, e) => FpsTick();

        // ---- Monitor de FPS (no topo, para ficar sempre à mão) ----
        Secao(pg, "Contador de FPS em tempo real");

        cardFps = new OptionCard("fps_toggle", "Habilitar contador de FPS em tempo real",
            "Mostra FPS, 1% low e tempo de quadro sobre o jogo. Funciona em DirectX 9, 11 e 12, em janela ou tela cheia sem bordas.",
            OptionKind.Toggle, Severity.Normal);
        cardFps.Click += (s, e) => AlternarFps();
        pg.View.AddItem(cardFps);

        cardHotkey = new OptionCard("fps_hotkey", "Tecla de atalho (ligar/desligar): " + TextoHotkey(),
            "Clique em Definir tecla e pressione a combinação desejada.", OptionKind.Action, Severity.Normal) { AcaoTexto = "Definir tecla" };
        cardHotkey.Click += (s, e) => AlterarHotkey();
        pg.View.AddItem(cardHotkey);

        cardPos = new OptionCard("fps_pos", "Posição do contador: " + NomesCantos[fpsCanto], "Clique para alternar entre os quatro cantos da tela.", OptionKind.Action, Severity.Normal) { AcaoTexto = "Alternar" };
        cardPos.Click += (s, e) =>
        {
            fpsCanto = (fpsCanto + 1) % 4;
            SalvarConfig();
            cardPos.Atualizar("Posição do contador: " + NomesCantos[fpsCanto], "Clique para alternar entre os quatro cantos da tela.");
            if (overlay != null) { overlay.Canto = fpsCanto; overlay.Posicionar(); }
        };
        pg.View.AddItem(cardPos);

        tFps.CorFixa = Theme.Ok;
        tFps.Atualizar("Desligado", "Ligue o contador para ver os FPS do aplicativo em primeiro plano.", -1, null);
        pg.View.AddItem(tFps);

        // ---- Visão geral ----
        Secao(pg, "Uso em tempo real");

        string cpu = cpuNome != "" ? cpuNome : "Processador";
        tCpu.Atualizar("--", $"{cpu} · {Environment.ProcessorCount} threads", -1, null);
        tRam.Atualizar("--", "Lendo memória…", -1, null);
        tGpu.Atualizar("--", "Lendo vídeo…", -1, null);
        tRede.Atualizar("--", "Lendo rede…", -1, null);
        tDiscoAtiv.Atualizar("--", "Leitura e gravação em todas as unidades", -1, null);
        tRede.AutoEscala = true;
        tRede.CorFixa = Theme.Accent;

        pg.View.AddItem(tCpu);
        pg.View.AddItem(tRam);
        pg.View.AddItem(tGpu);
        pg.View.AddItem(tRede);
        pg.View.AddItem(tDiscoAtiv);

        // ---- Discos: o tipo (SSD, HDD ou NVMe) aparece em destaque ----
        Secao(pg, "Armazenamento");
        try
        {
            foreach (var d in DriveInfo.GetDrives().Where(x => x.DriveType == DriveType.Fixed))
            {
                string letra = d.Name.Substring(0, 1).ToUpperInvariant();
                var t = new InfoTile($"Disco {letra}:");
                t.Atualizar("Detectando…", "Lendo informações da unidade…", -1, null);
                tilesDisco[letra] = t;
                pg.View.AddItem(t);
            }
        }
        catch { }

        AtualizarBotoesFps();
    }

    // ======================================================================
    //  Atualização periódica (só enquanto a guia está aberta)
    // ======================================================================
    private void PrepararMonitor()
    {
        sysMon ??= new SysMonitor();
        sysMon.Sample();    // primeira leitura só "arma" os contadores de CPU, rede e disco
        AtualizarCardHotkey();
        if (!tiposEmAndamento)
        {
            tiposEmAndamento = true;
            Task.Run(CarregarTiposDisco);
        }
    }

    private void AtualizarPaginaMonitor()
    {
        if (pMon == null || buscando || paginaAtual < 0 || paginas[paginaAtual] != pMon || sysMon == null) return;

        var m = sysMon;
        m.Sample();

        string cpu = cpuNome != "" ? cpuNome : "Processador";
        tCpu.Atualizar($"{m.CpuPct}%", $"{cpu} · {Environment.ProcessorCount} threads", m.CpuPct, m.CpuPct);

        string inst = m.RamInstaladaGb > 0 ? $" · Instalada: {m.RamInstaladaGb:F0} GB" : "";
        tRam.Atualizar($"{m.RamPct}%", $"{m.RamUsadaGb:F1} GB em uso de {m.RamTotalGb:F1} GB utilizáveis · Livre {(m.RamTotalGb - m.RamUsadaGb):F1} GB{inst}", m.RamPct, m.RamPct);

        string vram = m.VramGb > 0.05 ? $" · VRAM {Gb(m.VramGb)}" : "";
        if (m.GpuPct >= 0) tGpu.Atualizar($"{m.GpuPct}%", m.GpuNome + vram, m.GpuPct, m.GpuPct);
        else tGpu.Atualizar("N/D", m.GpuNome + vram + " · uso indisponível neste Windows", -1, null);

        int linkPct = -1;
        if (m.NetMbps > 0) linkPct = (int)Math.Clamp((m.NetDown + m.NetUp) * 8 / (m.NetMbps * 1e6) * 100, 0, 100);
        string link = m.NetMbps > 0 ? $" ({m.NetMbps:F0} Mbps)" : "";
        tRede.Atualizar("↓ " + Vel(m.NetDown), $"↑ {Vel(m.NetUp)} · {m.NetNome}{link}", linkPct, (float)m.NetDown);

        if (m.DiscoPct >= 0) tDiscoAtiv.Atualizar($"{m.DiscoPct}%", "Leitura e gravação em todas as unidades", m.DiscoPct, m.DiscoPct);
        else tDiscoAtiv.Atualizar("N/D", "Contador de disco indisponível", -1, null);

        foreach (var kv in tilesDisco)
        {
            try
            {
                var di = new DriveInfo(kv.Key);
                if (!di.IsReady) continue;
                double total = di.TotalSize / 1024.0 / 1024 / 1024;
                double livre = di.AvailableFreeSpace / 1024.0 / 1024 / 1024;
                double usado = total - livre;
                int pct = total > 0 ? (int)Math.Round(usado / total * 100) : 0;

                string tipo, modelo = "";
                lock (tiposDisco)
                {
                    if (tiposDisco.TryGetValue(kv.Key, out var t)) { tipo = t.Tipo; modelo = t.Modelo; }
                    else tipo = tiposCarregados ? "Não identificado" : "Detectando…";
                }
                kv.Value.Titulo = $"Disco {kv.Key}:";
                kv.Value.Atualizar(tipo,
                    $"{Gb(livre)} livres de {Gb(total)} · Usado {Gb(usado)} ({pct}%)" + (modelo != "" ? " · " + modelo : ""), pct, null);
            }
            catch { }
        }
    }

    // ======================================================================
    //  Identificação de SSD / HDD (via Storage do Windows)
    // ======================================================================
    private static string ClassificarDisco(string tipo, string bus)
    {
        bool nvme = bus.Equals("NVMe", StringComparison.OrdinalIgnoreCase);
        if (nvme) return "NVMe";
        if (tipo.Equals("SSD", StringComparison.OrdinalIgnoreCase)) return "SSD";
        if (tipo.Equals("HDD", StringComparison.OrdinalIgnoreCase)) return "HDD";
        if (tipo.Equals("SCM", StringComparison.OrdinalIgnoreCase)) return "SCM";
        return (bus != "" && !bus.Equals("Unknown", StringComparison.OrdinalIgnoreCase)) ? $"Tipo não identificado ({bus})" : "Tipo não identificado";
    }

    private void CarregarTiposDisco()
    {
        try
        {
            var achados = new Dictionary<string, (string Tipo, string Modelo)>();

            // 1) Consulta direta ao driver de armazenamento (rápida e confiável)
            foreach (var letra in tilesDisco.Keys.ToList())
            {
                var r = DiscoInfo.Detectar(letra);
                if (r.Tipo != "") achados[letra] = r;
            }

            // 2) Reserva: Storage do Windows via PowerShell, só para o que o driver não informou (uma vez por sessão)
            if (!psTentado && tilesDisco.Keys.Any(k => !achados.ContainsKey(k)))
            {
                psTentado = true;
                foreach (var kv in LerTiposPowerShell())
                    if (!achados.ContainsKey(kv.Key)) achados[kv.Key] = kv.Value;
            }

            lock (tiposDisco)
            {
                foreach (var kv in achados) tiposDisco[kv.Key] = kv.Value;
            }
        }
        catch { }
        finally
        {
            tiposCarregados = true;
            tiposEmAndamento = false;
        }
    }

    private Dictionary<string, (string Tipo, string Modelo)> LerTiposPowerShell()
    {
        var achados = new Dictionary<string, (string Tipo, string Modelo)>();
        try
        {
            string script = @"
$r = @()
Get-Partition -ErrorAction SilentlyContinue | Where-Object { $_.DriveLetter } | ForEach-Object {
  $n = $_.DiskNumber; $l = [string]$_.DriveLetter
  $pd = Get-PhysicalDisk -ErrorAction SilentlyContinue | Where-Object { [int]$_.DeviceId -eq $n } | Select-Object -First 1
  if ($pd) { $r += [pscustomobject]@{ Letra = $l; Tipo = [string]$pd.MediaType; Bus = [string]$pd.BusType; Modelo = [string]$pd.FriendlyName } }
}
ConvertTo-Json -InputObject @($r) -Compress";
            string json = PsOut(script).Trim();
            if (json.Length == 0) return achados;
            using (var doc = JsonDocument.Parse(json))
            {
                var raiz = doc.RootElement;
                var itens = raiz.ValueKind == JsonValueKind.Array ? raiz.EnumerateArray().ToList() : new List<JsonElement> { raiz };
                foreach (var el in itens)
                {
                    if (el.ValueKind != JsonValueKind.Object) continue;
                    string letra = el.GetProperty("Letra").GetString() ?? "";
                    string tipo = el.GetProperty("Tipo").GetString() ?? "";
                    string bus = el.GetProperty("Bus").GetString() ?? "";
                    string modelo = el.GetProperty("Modelo").GetString() ?? "";
                    if (letra != "") achados[letra.ToUpperInvariant()] = (ClassificarDisco(tipo, bus), modelo);
                }
            }
        }
        catch { }
        return achados;
    }
}
