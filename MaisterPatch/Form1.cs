using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using MaisterPatch.UI;

namespace MaisterPatch;

public partial class Form1 : Form
{
    // ---------- P/Invoke ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

    private static ulong ToULong(FILETIME ft) => ((ulong)(uint)ft.dwHighDateTime << 32) | (uint)ft.dwLowDateTime;

    // ---------- Modelo de dados ----------
    private sealed record Opcao(string Id, string Texto, Action Aplicar, Action? Desfazer, bool Lote);

    private sealed class BackupItem
    {
        public string Id { get; set; } = "";
        public string Tipo { get; set; } = "";     // reg | svc | nota
        public string Caminho { get; set; } = "";
        public string Nome { get; set; } = "";
        public string Valor { get; set; } = "";
        public string Extra { get; set; } = "";     // reg: tipo do valor ou "absent" | svc: DelayedAutostart
    }

    private static readonly string DataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "MaisterPatch");
    private static readonly string BackupFile = Path.Combine(DataDir, "backup.json");
    private static readonly string AppliedFile = Path.Combine(DataDir, "aplicados.txt");
    private static readonly Regex GuidRegex = new Regex("[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}");
    private static readonly Regex VersaoPastaRegex = new Regex(@"^\d+\.\d+\.\d+\.\d+$");

    // Cores de severidade usadas na aba QualityInfo (e em qualquer outro item marcado como arriscado)
    private static readonly Color CorAmarelo = Color.FromArgb(255, 210, 90);
    private static readonly Color CorVermelho = Color.FromArgb(255, 95, 95);

    private readonly object gate = new object();
    private List<BackupItem> backups = new List<BackupItem>();
    private HashSet<string> aplicados = new HashSet<string>();
    private readonly List<Opcao> opcoes = new List<Opcao>();

    // ---------- Interface ----------
    private sealed class Pagina
    {
        public string Nome = "";
        public string Sub = "";
        public PageView View = null!;
        public NavButton Nav = null!;
    }

    private readonly List<Pagina> paginas = new List<Pagina>();
    private readonly List<OptionCard> cards = new List<OptionCard>();
    private readonly Dictionary<string, string> descricoes = new Dictionary<string, string>();
    private int paginaAtual = -1;
    private bool ocupado = false;

    private readonly BufferedPanel sidebar = new BufferedPanel { Dock = DockStyle.Left, BackColor = Theme.Sidebar };
    private readonly BufferedPanel mainPanel = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    private readonly BufferedPanel pagesHost = new BufferedPanel { Dock = DockStyle.Fill, BackColor = Theme.Bg };
    private readonly BufferedPanel footer = new BufferedPanel { Dock = DockStyle.Bottom, BackColor = Theme.Bg };
    private readonly PageHeader header = new PageHeader { Dock = DockStyle.Top };
    private readonly ToolTip tip = new ToolTip();

    // ---------- Monitor em tempo real (barra lateral) ----------
    private readonly MetricBar mRam = new MetricBar { Titulo = "RAM" };
    private readonly MetricBar mCpu = new MetricBar { Titulo = "CPU" };
    private readonly MetricBar mDisk = new MetricBar { Titulo = "Disco (C:)" };
    private readonly Label lblCpuInfo = new Label { AutoSize = false, AutoEllipsis = true, ForeColor = Theme.TextMute, BackColor = Theme.Sidebar, Font = Theme.FSmall };
    private readonly Label lblHardware = new Label { AutoSize = false, AutoEllipsis = true, ForeColor = Theme.Accent, BackColor = Theme.Sidebar, Font = Theme.FSmall };
    private string cpuNome = "";

    // ---------- Rodapé ----------
    private readonly Label lbl = new Label { AutoSize = false, AutoEllipsis = true, Text = "Pronto para otimizar.", ForeColor = Theme.TextDim, BackColor = Theme.Bg, Font = Theme.FBody };
    private readonly SlimProgress pBar = new SlimProgress();
    private readonly FluentButton btnM = new FluentButton { Text = "Aplicar todas as otimizações", Style = BtnStyle.Primary };
    private readonly FluentButton btnR = new FluentButton { Text = "Desfazer tudo", Style = BtnStyle.Danger };

    private System.Windows.Forms.Timer? ramTimer;
    private System.Windows.Forms.Timer? monitorTimer;
    private WheelRouter? wheelRouter;
    private DateTime ultimaLimpezaAuto = DateTime.MinValue;

    // Estado interno do cálculo de CPU (comparação entre duas leituras)
    private ulong prevIdle, prevKernel, prevUser;
    private bool cpuInicializado = false;


    // ======================================================================
    //  Execução de comandos
    // ======================================================================
    private void Cmd(string c)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c " + c,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false
            };
            using (Process? p = Process.Start(psi)) { p?.WaitForExit(); }
        }
        catch { }
    }

    private static string PsArgs(string script)
        => "-NoProfile -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

    private void Ps(string script) => Exec("powershell.exe", PsArgs(script));

    private string PsOut(string script) => Exec("powershell.exe", PsArgs(script));

    private string Exec(string file, string args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = args,
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true
            };
            using (Process? p = Process.Start(psi))
            {
                if (p == null) return "";
                string o = p.StandardOutput.ReadToEnd();
                p.WaitForExit();
                return o;
            }
        }
        catch { return ""; }
    }

    // Abre uma janela de cmd visível e a mantém aberta (usado por SFC e DISM, que demoram e geram saída longa)
    private void CmdJanela(string comando)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/k " + comando,
                UseShellExecute = false,
                CreateNoWindow = false,
                WindowStyle = ProcessWindowStyle.Normal
            };
            Process.Start(psi);
        }
        catch { }
    }

    // Gera um .bat temporário e o executa em uma janela visível (evita problemas de aspas aninhadas)
    private void AbrirCmdOffice(string dir)
    {
        try
        {
            string bat = Path.Combine(Path.GetTempPath(), "maisterpatch_office_" + Guid.NewGuid().ToString("N") + ".bat");
            string conteudo =
                "@echo off\r\n" +
                "cd /d \"" + dir + "\"\r\n" +
                "cscript ospp.vbs /dstatus\r\n" +
                "echo.\r\n" +
                "echo Para remover a chave, utilize o comando: cscript ospp.vbs /unpkey:{Ultimos 5 digitos da chave}\r\n" +
                "pause\r\n";
            File.WriteAllText(bat, conteudo, Encoding.ASCII);
            Process.Start(new ProcessStartInfo { FileName = bat, UseShellExecute = true });
        }
        catch { }
    }

    // ======================================================================
    //  Estado persistente (backup dos valores originais + itens aplicados)
    // ======================================================================
    private void CarregarEstado()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            if (File.Exists(BackupFile))
                backups = JsonSerializer.Deserialize<List<BackupItem>>(File.ReadAllText(BackupFile)) ?? new List<BackupItem>();
            if (File.Exists(AppliedFile))
                aplicados = new HashSet<string>(File.ReadAllLines(AppliedFile).Where(l => l.Length > 0));
        }
        catch { }
    }

    private void SalvarEstado()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(BackupFile, JsonSerializer.Serialize(backups));
            File.WriteAllLines(AppliedFile, aplicados);
        }
        catch { }
    }

    private void MarcarAplicado(string id)
    {
        lock (gate) { aplicados.Add(id); SalvarEstado(); }
    }

    private void MarcarRevertido(string id)
    {
        lock (gate) { aplicados.Remove(id); SalvarEstado(); }
    }

    // ---------- Registro ----------
    private static RegistryKey Hive(string path, out string sub)
    {
        int i = path.IndexOf('\\');
        string h = path.Substring(0, i);
        sub = path.Substring(i + 1);
        var hive = h.Equals("HKCU", StringComparison.OrdinalIgnoreCase) ? RegistryHive.CurrentUser : RegistryHive.LocalMachine;
        return RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
    }

    private void RegBackup(string id, string path, string name)
    {
        lock (gate)
        {
            if (backups.Any(x => x.Id == id && x.Tipo == "reg" && x.Caminho == path && x.Nome == name)) return;
            var item = new BackupItem { Id = id, Tipo = "reg", Caminho = path, Nome = name };
            try
            {
                using (var raiz = Hive(path, out var sub))
                using (var k = raiz.OpenSubKey(sub, false))
                {
                    object? cur = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    if (k == null || cur == null) item.Extra = "absent";
                    else
                    {
                        item.Extra = k.GetValueKind(name).ToString();
                        item.Valor = cur.ToString() ?? "";
                    }
                }
            }
            catch { item.Extra = "absent"; }
            backups.Add(item);
            SalvarEstado();
        }
    }

    private void RegSet(string id, string path, string name, int valor)
    {
        RegBackup(id, path, name);
        try
        {
            using (var raiz = Hive(path, out var sub))
            using (var w = raiz.CreateSubKey(sub, true))
            {
                w.SetValue(name, valor, RegistryValueKind.DWord);
            }
        }
        catch { }
    }

    private void RegDelete(string id, string path, string name)
    {
        RegBackup(id, path, name);
        try
        {
            using (var raiz = Hive(path, out var sub))
            using (var k = raiz.OpenSubKey(sub, true))
            {
                k?.DeleteValue(name, false);
            }
        }
        catch { }
    }

    private BackupItem? RegBackupGet(string id, string name)
    {
        lock (gate) { return backups.FirstOrDefault(x => x.Id == id && x.Tipo == "reg" && x.Nome == name); }
    }

    private void RegRestore(string id)
    {
        List<BackupItem> itens;
        lock (gate) { itens = backups.Where(x => x.Id == id && x.Tipo == "reg").ToList(); }

        foreach (var it in itens)
        {
            try
            {
                using (var raiz = Hive(it.Caminho, out var sub))
                {
                    if (it.Extra == "absent")
                    {
                        using (var k = raiz.OpenSubKey(sub, true)) { k?.DeleteValue(it.Nome, false); }
                    }
                    else
                    {
                        using (var k = raiz.CreateSubKey(sub, true))
                        {
                            var kind = Enum.Parse<RegistryValueKind>(it.Extra);
                            if (kind == RegistryValueKind.DWord) k.SetValue(it.Nome, int.Parse(it.Valor), kind);
                            else k.SetValue(it.Nome, it.Valor, kind);
                        }
                    }
                }
            }
            catch { }
        }

        lock (gate) { backups.RemoveAll(x => x.Id == id && x.Tipo == "reg"); SalvarEstado(); }
    }

    // ---------- Serviços ----------
    private void SvcSet(string id, string svc, string modo, bool parar)
    {
        lock (gate)
        {
            if (!backups.Any(x => x.Id == id && x.Tipo == "svc" && x.Caminho == svc))
            {
                try
                {
                    using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + svc))
                    {
                        if (k != null)
                        {
                            backups.Add(new BackupItem
                            {
                                Id = id,
                                Tipo = "svc",
                                Caminho = svc,
                                Valor = (k.GetValue("Start") ?? 3).ToString() ?? "3",
                                Extra = (k.GetValue("DelayedAutostart") ?? 0).ToString() ?? "0"
                            });
                            SalvarEstado();
                        }
                    }
                }
                catch { }
            }
        }

        if (parar) Cmd($"sc stop {svc}");
        Cmd($"sc config {svc} start= {modo}");
    }

    private void SvcRestore(string id)
    {
        List<BackupItem> itens;
        lock (gate) { itens = backups.Where(x => x.Id == id && x.Tipo == "svc").ToList(); }

        foreach (var it in itens)
        {
            string modo = it.Valor switch
            {
                "2" => it.Extra == "1" ? "delayed-auto" : "auto",
                "3" => "demand",
                "4" => "disabled",
                _ => ""
            };
            if (modo != "") Cmd($"sc config {it.Caminho} start= {modo}");
            if (it.Valor == "2") Cmd($"sc start {it.Caminho}");
        }

        lock (gate) { backups.RemoveAll(x => x.Id == id && x.Tipo == "svc"); SalvarEstado(); }
    }

    // ---------- Notas (valores avulsos, ex: GUID de plano de energia) ----------
    private void NotaSet(string id, string nome, string valor)
    {
        lock (gate)
        {
            backups.RemoveAll(x => x.Id == id && x.Tipo == "nota" && x.Nome == nome);
            backups.Add(new BackupItem { Id = id, Tipo = "nota", Nome = nome, Valor = valor });
            SalvarEstado();
        }
    }

    private void NotaSetSeAusente(string id, string nome, string valor)
    {
        if (NotaGet(id, nome) == null) NotaSet(id, nome, valor);
    }

    private BackupItem? NotaGet(string id, string nome)
    {
        lock (gate) { return backups.FirstOrDefault(x => x.Id == id && x.Tipo == "nota" && x.Nome == nome); }
    }

    private void NotaRemove(string id)
    {
        lock (gate) { backups.RemoveAll(x => x.Id == id && x.Tipo == "nota"); SalvarEstado(); }
    }

    // ======================================================================
    //  Interface
    // ======================================================================
    private Pagina NovaPagina(string nome, string sub, IconKind icone, Color? corIcone = null)
    {
        var pg = new Pagina
        {
            Nome = nome,
            Sub = sub,
            View = new PageView { Dock = DockStyle.Fill, Visible = false },
            Nav = new NavButton { Text = nome, Icon = icone, IconColor = corIcone, AccessibleName = nome }
        };
        int idx = paginas.Count;
        pg.Nav.Click += (s, e) => { LimparBuscaSeAtiva(); Selecionar(idx); };
        paginas.Add(pg);
        pagesHost.Controls.Add(pg.View);
        sidebar.Controls.Add(pg.Nav);
        return pg;
    }

    private void Secao(Pagina pg, string titulo) => pg.View.AddItem(new SectionHeader(titulo));

    // Gravidade (selo no cartão): vermelho = alto risco; amarelo (ou qualquer item com confirmação) = atenção.
    // avisoSucesso: false quando a ação já se explica sozinha (abre uma janela própria, é só informativa, etc.).
    // desc: texto curto sob o título; se omitido, usa o texto cadastrado em InicializarDescricoes.
    private void AddO(Pagina pg, string id, string tx, Action ac, Action? undo = null, bool lote = true, string? confirm = null, Color? cor = null, bool avisoSucesso = true, string? desc = null)
    {
        desc ??= descricoes.TryGetValue(id, out var dd) ? dd : null;

        var sev = Severity.Normal;
        if (cor.HasValue && cor.Value.ToArgb() == CorVermelho.ToArgb()) sev = Severity.High;
        else if ((cor.HasValue && cor.Value.ToArgb() == CorAmarelo.ToArgb()) || confirm != null) sev = Severity.Attention;

        var kind = undo != null ? OptionKind.Toggle : OptionKind.Action;
        Func<OptionCard, Task> ativar = c => AoAtivar(c, id, tx, ac, undo, confirm, avisoSucesso);

        var card = new OptionCard(id, tx, desc, kind, sev);
        card.Checked = undo != null && aplicados.Contains(id);
        card.Click += async (s, e) => await ativar(card);

        pg.View.AddItem(card);
        cards.Add(card);
        defs.Add(new CardDef(id, tx, desc, kind, sev, ativar, pg.Nome));
        paginaDe[id] = pg.Nome;
        if (sev != Severity.Normal) riscoIds.Add(id);
        opcoes.Add(new Opcao(id, tx, ac, undo, lote));
    }

    // Atalho para itens que apenas alteram o modo de inicialização de um ou mais serviços.
    private void AddSvc(Pagina pg, string id, string tx, string[] servicos, bool lote = true, string? confirm = null, Color? cor = null)
    {
        detectores[id] = () => TodosDesativados(servicos);
        AddO(pg, id, tx,
            () => { foreach (var sv in servicos) SvcSet(id, sv, "disabled", true); },
            () => SvcRestore(id),
            lote, confirm, cor);
    }

    private void InicializarDescricoes(int hvci)
    {
        var d = descricoes;
        // Básico
        d["winupdate"] = "Pede ao Windows para procurar atualizações agora.";
        d["ram"] = "Reduz a memória usada por processos em segundo plano. Efeito imediato, porém temporário.";
        d["green"] = "Evita que a placa de rede entre em modo de economia, reduzindo oscilações de ping.";
        d["temp"] = "Apaga arquivos temporários, caches e a pasta Prefetch.";
        d["visual"] = "Prioriza desempenho no lugar de animações e transparências.";
        // Serviços
        d["fax"] = "Necessário apenas para enviar e receber fax pelo PC.";
        d["wallet"] = "Usado pela Carteira da Microsoft. Seguro desativar se você não paga pelo Windows.";
        d["retaildemo"] = "Modo de demonstração de lojas. Sem utilidade em PCs de uso normal.";
        d["maps"] = "Baixa mapas offline em segundo plano. Só importa para apps de mapas.";
        d["legados"] = "Topologia de rede (LLTD), AllJoyn, compartilhamento do Media Player, Work Folders, Arquivos Offline, BranchCache e Windows Insider.";
        d["diag"] = "Desativa o Relatório de Erros do Windows, o roteamento WAP Push e o coletor do Diagnostics Hub.";
        d["telemetria"] = "Interrompe a coleta e o envio de dados de uso à Microsoft (DiagTrack).";
        d["delivery"] = "O PC deixa de enviar e receber atualizações de outros PCs (P2P), poupando rede e CPU. As atualizações continuam pela Microsoft.";
        d["sysmain"] = "Pré-carrega apps na memória. Útil em HDD; em SSD o ganho é pequeno e desativar reduz uso de disco e RAM.";
        d["spooler"] = "Sem este serviço o PC não imprime. Indicado apenas para quem não usa impressora.";
        d["geoloc"] = "Impede apps de obter a localização. Afeta clima, mapas e Encontrar meu dispositivo.";
        d["bluetooth"] = "Desative apenas se o PC não usa teclado, mouse, fone ou outros dispositivos Bluetooth.";
        d["smartcard"] = "Leitores de cartão e tokens de certificado digital (A3) deixam de funcionar.";
        d["xbox"] = "Pode impedir login no app Xbox, Game Pass e jogos da Microsoft Store. Steam e Epic não são afetados.";
        // Avançado
        d["edge"] = "Evita que o Edge fique pré-carregado ocupando RAM mesmo fechado.";
        d["wsearch"] = "Menos uso de disco e CPU, porém a busca do Windows fica mais lenta.";
        // Games
        d["hibernacao"] = "Remove o hiberfil.sys e libera vários GB no SSD. Também desativa o Início Rápido.";
        d["dns"] = "Define Cloudflare (1.1.1.1) e Google (8.8.4.4) como DNS em todas as conexões.";
        d["nagle"] = "Envia os pacotes TCP imediatamente, reduzindo a latência em jogos online.";
        d["lso"] = "Desativa offloads de rede que podem causar picos de latência.";
        d["gpu"] = "Ajusta chaves de energia do driver de vídeo Nvidia/AMD. Requer reiniciar.";
        d["gamedvr"] = "Impede a gravação em segundo plano que consome GPU e CPU.";
        d["throttling"] = "Impede o Windows de limitar a CPU de apps em segundo plano.";
        d["plano"] = "Cria e ativa o plano Desempenho Máximo. Ao desfazer, volta ao plano anterior.";
        // Terceiros
        d["anydesk"] = "Deixa o serviço do AnyDesk em modo manual para evitar atualizações em segundo plano.";
        d["java"] = "Desativa o serviço que verifica atualizações do Java.";
        d["adobe"] = "Desativa o serviço de atualização do Adobe Acrobat/Reader.";
        d["chrome"] = "Desativa os serviços de atualização do Google Chrome.";
        d["copilot"] = "Desativa o Copilot por política e remove o app do sistema.";
        d["skype"] = "Remove o Skype (Microsoft Store e versão clássica). Não é revertido pelo Desfazer tudo.";
        d["onedrive"] = "Remove o cliente do OneDrive. Arquivos já baixados continuam no PC.";
        d["ninite"] = "Executa o ninite.exe que estiver na mesma pasta deste programa.";
        // Arriscados
        d["spectre"] = "Ganho pequeno em CPUs recentes, com mais exposição a ataques de execução especulativa. Requer reiniciar.";
        d["hvci"] = "Isolamento de núcleo/VBS. " + (hvci == 1 ? "Estado atual: ativado (pode reduzir o FPS)." : "Estado atual: já desativado.");
        d["startup"] = "Remove todas as entradas das chaves Run. Um backup é guardado para o Desfazer.";
        d["bitlocker"] = "Inicia a descriptografia do disco C:, que pode levar horas. Guarde a chave de recuperação.";
        d["defender"] = "Desativa o Defender por registro e serviço. Exige desligar a Proteção contra Adulteração antes.";
        d["edge_remove"] = "Remove o navegador do sistema. Widgets, Pesquisa e outros recursos podem depender do WebView2.";
        // QualityInfo
        d["sfc"] = "Verifica e repara arquivos de sistema corrompidos. Abre uma janela de comando.";
        d["dism"] = "Repara a imagem do Windows usando o Windows Update. Abre uma janela de comando.";
        d["office_x64"] = "Abre o ospp.vbs e mostra o status da licença do Office de 64 bits.";
        d["office_x86"] = "Abre o ospp.vbs e mostra o status da licença do Office de 32 bits.";
        d["rdp_notif"] = "Desativa as notificações da Central de Segurança (inclui o aviso de RDP suspeito).";
        d["print_sharing_all"] = "Ativa o compartilhamento de arquivos e impressoras em todos os perfis de rede.";
        d["print_share"] = "Reverte proteções do PrintNightmare para corrigir o erro 0x00000bcb. Só em redes confiáveis.";
        d["smb_insecure"] = "Permite logon de convidado e dispensa assinatura SMB, para NAS e compartilhamentos antigos.";
        d["smb1"] = "Ativa o SMB 1.0 para dispositivos muito antigos. Protocolo considerado inseguro.";
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Theme.StyleWindow(Handle);
        RegistrarHotkey();
    }

    public Form1()
    {
        CarregarEstado();
        CarregarConfig();
        SuspendLayout();

        Text = $"MaisterPatch versão ({Application.ProductVersion})";
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Theme.Bg;
        ForeColor = Theme.TextHi;
        Font = Theme.FBody;
        DoubleBuffered = true;
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(this.Px(860), this.Px(620));
        var wa = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1280, 800);
        ClientSize = new Size(Math.Min(this.Px(1120), wa.Width - this.Px(60)), Math.Min(this.Px(740), wa.Height - this.Px(100)));
        try
        {
            var ic = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            if (ic != null) Icon = ic;
        }
        catch { }

        // Rodapé: status, progresso e botões principais
        footer.Height = this.Px(84);
        footer.Controls.Add(lbl);
        footer.Controls.Add(pBar);
        footer.Controls.Add(btnR);
        footer.Controls.Add(btnM);
        footer.Paint += (s, e) =>
        {
            using var p = new Pen(Theme.Stroke);
            e.Graphics.DrawLine(p, 0, 0, footer.Width, 0);
        };
        footer.Resize += (s, e) => LayoutFooter();

        // Conteúdo principal (o controle com Fill é adicionado primeiro para o Dock funcionar corretamente)
        header.Height = this.Px(92);
        ConfigurarCabecalho();
        mainPanel.Controls.Add(pagesHost);
        mainPanel.Controls.Add(header);
        mainPanel.Controls.Add(footer);

        // Barra lateral
        sidebar.Width = this.Px(236);
        sidebar.Paint += PintarSidebar;
        sidebar.Resize += (s, e) => LayoutSidebar();
        sidebar.Controls.Add(mRam);
        sidebar.Controls.Add(mCpu);
        sidebar.Controls.Add(mDisk);
        sidebar.Controls.Add(lblCpuInfo);
        sidebar.Controls.Add(lblHardware);

        Controls.Add(mainPanel);
        Controls.Add(sidebar);

        DetectarEfetivarHardware();
        cpuNome = ObterNomeProcessador();
        lblCpuInfo.Text = cpuNome != "" ? cpuNome : "CPU não identificada";
        tip.SetToolTip(lblCpuInfo, lblCpuInfo.Text);

        // Valor padrão 0: se a chave não existir, o HVCI está desativado
        int hvci = 0;
        try
        {
            var v = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0);
            if (v is int i) hvci = i;
        }
        catch { }
        InicializarDescricoes(hvci);
        InicializarDescricoesExtras();
        InicializarDetectores();

        // Ordem de cada aba: do menor ganho (topo) para o maior ganho (base)

        // ------------------------------------------------------------------
        // 1. ABA BÁSICO
        // ------------------------------------------------------------------
        Pagina tBas = NovaPagina("Básico", "Ajustes seguros e rápidos para o dia a dia.", IconKind.Check);

        AddO(tBas, "winupdate", "Forçar verificação de atualizações do Windows",
            () => Cmd("usoclient StartScan"));

        AddO(tBas, "ram", "Liberar memória RAM em uso (limpeza manual)",
            () => LimparCacheRAM());

        AddO(tBas, "green", "Desativar economia de energia da rede (Ethernet verde)",
            () => Ps("Set-NetAdapterAdvancedProperty -Name * -RegistryKeyword '*Green*' -RegistryValue 0 -ErrorAction SilentlyContinue"),
            () => Ps("Set-NetAdapterAdvancedProperty -Name * -RegistryKeyword '*Green*' -RegistryValue 1 -ErrorAction SilentlyContinue"));

        AddO(tBas, "temp", "Limpar arquivos temporários e caches do sistema",
            () => Cmd("del /q /f /s %temp%\\* & del /q /f /s C:\\Windows\\Temp\\* & del /q /f /s C:\\Windows\\Prefetch\\*"));

        AddO(tBas, "visual", "Desativar efeitos visuais do Windows",
            () => RegSet("visual", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 2),
            () => RegRestore("visual"));

        // ------------------------------------------------------------------
        // 2. ABA SERVIÇOS (reúne os tweaks de desativação de serviços)
        // ------------------------------------------------------------------
        Pagina tSvc = NovaPagina("Serviços", "Desative serviços desnecessários para liberar memória e CPU. Todos podem ser desfeitos.", IconKind.Gear);

        Secao(tSvc, "Recursos que quase ninguém usa");

        AddSvc(tSvc, "fax", "Parar e desativar o serviço de Fax", new[] { "Fax" });

        AddSvc(tSvc, "wallet", "Parar e desativar o serviço Wallet", new[] { "WalletService" });

        AddSvc(tSvc, "retaildemo", "Desativar o modo de demonstração para lojas", new[] { "RetailDemo" });

        AddSvc(tSvc, "maps", "Desativar o gerenciador de mapas baixados", new[] { "MapsBroker" });

        AddSvc(tSvc, "legados", "Desativar serviços legados de rede e compartilhamento",
            new[] { "lltdsvc", "AJRouter", "WMPNetworkSvc", "workfolderssvc", "CscService", "PeerDistSvc", "wisvc" });

        Secao(tSvc, "Telemetria e diagnóstico");

        AddSvc(tSvc, "diag", "Desativar relatório de erros e serviços de diagnóstico",
            new[] { "WerSvc", "dmwappushservice", "diagnosticshub.standardcollector.service" });

        AddSvc(tSvc, "telemetria", "Parar e desativar a telemetria do Windows", new[] { "DiagTrack" });

        Secao(tSvc, "Desempenho e rede");

        AddO(tSvc, "delivery", "Desativar o compartilhamento P2P de atualizações (Otimização de Entrega)",
            () => RegSet("delivery", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
            () => RegRestore("delivery"));

        AddSvc(tSvc, "sysmain", "Parar e desativar o serviço SysMain (SuperFetch)", new[] { "SysMain" });

        Secao(tSvc, "Opcionais: dependem do seu uso (não entram em Aplicar tudo)");

        AddSvc(tSvc, "spooler", "Desativar o serviço de impressão (Spooler)", new[] { "Spooler" },
            lote: false, cor: CorAmarelo,
            confirm: "Isso desativa o serviço de impressão (Spooler).\n\n" +
                     "• O PC deixa de imprimir e de compartilhar impressoras.\n" +
                     "• Não use se este PC imprime ou serve impressoras na rede.\n" +
                     "• O botão DESFAZER TUDO restaura o serviço.\n\n" +
                     "Deseja continuar?");

        AddSvc(tSvc, "geoloc", "Desativar o serviço de localização", new[] { "lfsvc" },
            lote: false, cor: CorAmarelo,
            confirm: "Isso desativa o serviço de localização do Windows.\n\n" +
                     "• Apps de clima, mapas e o recurso Encontrar meu dispositivo deixam de saber onde você está.\n" +
                     "• O botão DESFAZER TUDO restaura o serviço.\n\n" +
                     "Deseja continuar?");

        AddSvc(tSvc, "bluetooth", "Desativar o suporte a Bluetooth", new[] { "bthserv" },
            lote: false, cor: CorAmarelo,
            confirm: "Isso desativa o serviço de suporte a Bluetooth.\n\n" +
                     "• Teclados, mouses, fones e outros dispositivos Bluetooth deixam de funcionar.\n" +
                     "• Use apenas se este PC não usa Bluetooth.\n" +
                     "• O botão DESFAZER TUDO restaura o serviço.\n\n" +
                     "Deseja continuar?");

        AddSvc(tSvc, "smartcard", "Desativar os serviços de cartão inteligente", new[] { "SCardSvr", "ScDeviceEnum", "SCPolicySvc" },
            lote: false, cor: CorAmarelo,
            confirm: "Isso desativa os serviços de cartão inteligente.\n\n" +
                     "• Leitores de cartão e tokens de certificado digital (A3) deixam de funcionar.\n" +
                     "• Alguns logins corporativos por cartão também são afetados.\n" +
                     "• O botão DESFAZER TUDO restaura os serviços.\n\n" +
                     "Deseja continuar?");

        AddSvc(tSvc, "xbox", "Desativar os serviços do Xbox", new[] { "XblAuthManager", "XblGameSave", "XboxGipSvc", "XboxNetApiSvc" },
            lote: false, cor: CorAmarelo,
            confirm: "Isso desativa os serviços do Xbox (login, salvamento na nuvem, acessórios e rede).\n\n" +
                     "• O app Xbox, o Game Pass e vários jogos da Microsoft Store podem deixar de funcionar ou de salvar o progresso.\n" +
                     "• Jogos do Steam e da Epic não são afetados.\n" +
                     "• O botão DESFAZER TUDO restaura os serviços.\n\n" +
                     "Deseja continuar?");

        // ------------------------------------------------------------------
        // 2b. ABA PRIVACIDADE (telemetria, anúncios, coleta de dados, Widgets e IA)
        // ------------------------------------------------------------------
        Pagina tPriv = NovaPagina("Privacidade", "Reduza telemetria, anúncios e coleta de dados. Tudo pode ser desfeito.", IconKind.Shield);
        ConstruirPrivacidade(tPriv);

        // ------------------------------------------------------------------
        // 2c. ABA LIMPEZA (liberar espaço em disco)
        // ------------------------------------------------------------------
        Pagina tLimp = NovaPagina("Limpeza", "Libere espaço em disco. Itens de limpeza profunda não entram em Aplicar tudo.", IconKind.Trash);
        ConstruirLimpeza(tLimp);

        // ------------------------------------------------------------------
        // 3. ABA AVANÇADO
        // ------------------------------------------------------------------
        Pagina tAvc = NovaPagina("Avançado", "Ajustes que pedem um pouco mais de atenção.", IconKind.Sliders);

        AddO(tAvc, "edge", "Impedir o Microsoft Edge de iniciar em segundo plano",
            () =>
            {
                Cmd("taskkill /F /IM msedge.exe");
                RegSet("edge", @"HKLM\SOFTWARE\Policies\Microsoft\MicrosoftEdge\Main", "AllowPrelaunch", 0);
            },
            () => RegRestore("edge"));

        AddO(tAvc, "wsearch", "Desativar a indexação de arquivos do Windows (Search)",
            () => SvcSet("wsearch", "WSearch", "disabled", true),
            () => SvcRestore("wsearch"));

        // ------------------------------------------------------------------
        // 4. ABA GAMES (inclui os tweaks que antes estavam na aba ReetFPS)
        // ------------------------------------------------------------------
        Pagina tGame = NovaPagina("Games", "Menos latência, mais FPS e rede otimizada para jogos.", IconKind.Gamepad);

        AddO(tGame, "hibernacao", "Desativar a hibernação do sistema (libera espaço no SSD)",
            () =>
            {
                RegBackup("hibernacao", @"HKLM\SYSTEM\CurrentControlSet\Control\Power", "HibernateEnabled");
                Cmd("powercfg -h off");
            },
            () =>
            {
                var orig = RegBackupGet("hibernacao", "HibernateEnabled");
                if (orig != null && orig.Valor == "1") Cmd("powercfg -h on");
                RegRestore("hibernacao");
            });

        AddO(tGame, "dns", "Usar DNS otimizado para jogos (Cloudflare e Google)",
            () => Ps("Set-DnsClientServerAddress -InterfaceAlias * -ServerAddresses ('1.1.1.1','8.8.4.4')"),
            () => Ps("Set-DnsClientServerAddress -InterfaceAlias * -ResetServerAddresses"));

        AddO(tGame, "nagle", "Desativar o algoritmo de Nagle (reduz o ping)",
            () =>
            {
                const string baseIf = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";
                string[] ifs;
                using (var k = Registry.LocalMachine.OpenSubKey(baseIf))
                    ifs = k?.GetSubKeyNames() ?? Array.Empty<string>();
                foreach (var guid in ifs)
                {
                    RegSet("nagle", @"HKLM\" + baseIf + "\\" + guid, "TcpAckFrequency", 1);
                    RegSet("nagle", @"HKLM\" + baseIf + "\\" + guid, "TCPNoDelay", 1);
                }
            },
            () => RegRestore("nagle"));

        AddO(tGame, "lso", "Otimizar a pilha de rede (desativar LSO e TCP Chimney)",
            () =>
            {
                Ps("Disable-NetAdapterLso -Name * -IPv4 -ErrorAction SilentlyContinue; Disable-NetAdapterLso -Name * -IPv6 -ErrorAction SilentlyContinue");
                Cmd("netsh int tcp set global chimney=disabled & netsh int tcp set global netdma=disabled");
            },
            () =>
            {
                Ps("Enable-NetAdapterLso -Name * -IPv4 -ErrorAction SilentlyContinue; Enable-NetAdapterLso -Name * -IPv6 -ErrorAction SilentlyContinue");
                Cmd("netsh int tcp set global chimney=default & netsh int tcp set global netdma=enabled");
            });

        AddO(tGame, "gpu", "Otimizar configurações da GPU Nvidia/AMD",
            () =>
            {
                const string k = @"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000";
                RegSet("gpu", k, "PowerMizerEnable", 1);
                RegSet("gpu", k, "PerfLevelSrc", 11154);
                RegSet("gpu", k, "PP_AllGraphicsPowerLimit", 10);
            },
            () => RegRestore("gpu"));

        AddO(tGame, "gamedvr", "Desativar a gravação em segundo plano do Xbox Game Bar",
            () =>
            {
                RegSet("gamedvr", @"HKCU\System\GameConfigStore", "GameDVR_Enabled", 0);
                RegSet("gamedvr", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0);
            },
            () => RegRestore("gamedvr"));

        AddO(tGame, "throttling", "Desativar o Power Throttling (reduz o input lag)",
            () => RegSet("throttling", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1),
            () => RegRestore("throttling"));

        AddO(tGame, "plano", "Ativar o plano de energia de desempenho máximo",
            () =>
            {
                var atual = GuidRegex.Match(Exec("powercfg.exe", "/getactivescheme"));
                if (atual.Success) NotaSetSeAusente("plano", "original", atual.Value);

                string alvo;
                var dup = NotaGet("plano", "duplicado");
                if (dup != null) alvo = dup.Valor;
                else
                {
                    var m = GuidRegex.Match(Exec("powercfg.exe", "-duplicatescheme e9a42b02-d5df-448d-aa00-03f14749eb61"));
                    alvo = m.Success ? m.Value : "";
                    if (m.Success) NotaSet("plano", "duplicado", alvo);
                }
                if (alvo != "") Exec("powercfg.exe", "-setactive " + alvo);
            },
            () =>
            {
                var orig = NotaGet("plano", "original");
                Exec("powercfg.exe", "-setactive " + (orig?.Valor ?? "381b4222-f694-41f0-9685-ff5bb260df2e"));
                var dup = NotaGet("plano", "duplicado");
                if (dup != null) Exec("powercfg.exe", "-delete " + dup.Valor);
                NotaRemove("plano");
            });

        ConstruirExtrasAvancado(tAvc);
        ConstruirExtrasGames(tGame);

        // ------------------------------------------------------------------
        // 5. ABA TERCEIROS
        // ------------------------------------------------------------------
        Pagina tTerc = NovaPagina("Terceiros", "Controle atualizações e programas de terceiros.", IconKind.Apps);

        AddO(tTerc, "anydesk", "Impedir atualização automática do AnyDesk",
            () => SvcSet("anydesk", "anydesk", "demand", false),
            () => SvcRestore("anydesk"));

        AddO(tTerc, "java", "Desativar o serviço de atualização do Java",
            () => SvcSet("java", "JavaUpdate", "disabled", true),
            () => SvcRestore("java"));

        AddO(tTerc, "adobe", "Desativar o serviço de atualização do Adobe",
            () => SvcSet("adobe", "AdobeARMservice", "disabled", true),
            () => SvcRestore("adobe"));

        AddO(tTerc, "chrome", "Desativar o serviço de atualização do Google Chrome",
            () =>
            {
                SvcSet("chrome", "gupdate", "disabled", true);
                SvcSet("chrome", "gupdatem", "disabled", true);
            },
            () => SvcRestore("chrome"));

        AddO(tTerc, "copilot", "Remover o Copilot do Windows",
            () =>
            {
                RegSet("copilot", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
                RegSet("copilot", @"HKCU\Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);
                Ps("Get-AppxPackage *Copilot* -AllUsers | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue");
                Ps("Get-AppxProvisionedPackage -Online | Where-Object DisplayName -like '*Copilot*' | Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue");
            },
            () => RegRestore("copilot"));

        AddO(tTerc, "skype", "Remover o Skype",
            () =>
            {
                Ps("Get-AppxPackage *SkypeApp* -AllUsers | Remove-AppxPackage -AllUsers -ErrorAction SilentlyContinue");
                Ps("Get-AppxProvisionedPackage -Online | Where-Object DisplayName -like '*SkypeApp*' | Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue");
                Cmd("winget uninstall --id Microsoft.Skype -e --silent --accept-source-agreements --accept-package-agreements");
            },
            null, false,
            "Isso remove o Skype deste PC (versão da Microsoft Store e, se existir, a versão clássica instalada via winget).\n\n" +
            "• Não é revertido pelo botão DESFAZER TUDO. Para usar o Skype de novo, será preciso reinstalar pela Microsoft Store.\n\n" +
            "Deseja continuar?");

        AddO(tTerc, "onedrive", "Remover o OneDrive",
            () =>
            {
                Cmd("taskkill /f /im OneDrive.exe");
                Cmd("%SystemRoot%\\SysWOW64\\OneDriveSetup.exe /uninstall");
                Cmd("%SystemRoot%\\System32\\OneDriveSetup.exe /uninstall");
            },
            () =>
            {
                Cmd("%SystemRoot%\\SysWOW64\\OneDriveSetup.exe");
                Cmd("%SystemRoot%\\System32\\OneDriveSetup.exe");
                Msg(
                    "A reinstalação do OneDrive foi iniciada. Pode ser necessário entrar com a conta Microsoft novamente para configurar a sincronização.",
                    "OneDrive", MessageBoxButtons.OK, MessageBoxIcon.Information);
            },
            false,
            "Isso remove o cliente do OneDrive deste PC.\n\n" +
            "• Arquivos que só existiam na nuvem (não baixados no PC) deixam de ficar acessíveis pela pasta local até o OneDrive ser reinstalado.\n" +
            "• Arquivos já baixados/sincronizados no PC não são apagados, só param de sincronizar.\n" +
            "• O botão DESFAZER TUDO reinstala o OneDrive, mas a conta precisa ser configurada de novo manualmente.\n\n" +
            "Deseja continuar?",
            cor: CorAmarelo);

        AddO(tTerc, "ninite", "Atualizar programas instalados (via Ninite)",
            () =>
            {
                string nP = Path.Combine(AppContext.BaseDirectory, "ninite.exe");
                if (File.Exists(nP))
                {
                    try { Process.Start(new ProcessStartInfo { FileName = nP, UseShellExecute = true, Verb = "runas" }); } catch { }
                }
                else
                {
                    Msg("Coloque o 'ninite.exe' ao lado do programa!", "Aviso");
                }
            },
            null, false, avisoSucesso: false);

        // ------------------------------------------------------------------
        // 5b. ABA INICIALIZAÇÃO (liga/desliga individual) e 5c. PERFIS
        // ------------------------------------------------------------------
        pInit = NovaPagina("Inicialização", "Ative ou desative programas que iniciam com o Windows. Nada é apagado: dá para reativar quando quiser.", IconKind.Power);
        startupView = pInit.View;

        Pagina tPerf = NovaPagina("Perfis", "Aplique conjuntos prontos de otimizações ou exporte e importe sua configuração.", IconKind.Person);
        ConstruirPerfis(tPerf);

        // ------------------------------------------------------------------
        // 6. ABA ARRISCADOS (fora do "Aplicar tudo", confirmação individual)
        // ------------------------------------------------------------------
        Pagina tRisk = NovaPagina("Arriscados", "Cada item pede confirmação e não entra em Aplicar tudo.", IconKind.Warning, Theme.Warn);

        AddO(tRisk, "spectre", "Desativar as mitigações de Spectre e Meltdown",
            () =>
            {
                const string k = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";
                RegSet("spectre", k, "FeatureSettingsOverride", 3);
                RegSet("spectre", k, "FeatureSettingsOverrideMask", 3);
            },
            () => RegRestore("spectre"),
            false,
            "Isso desativa as mitigações de Spectre e Meltdown.\n\n" +
            "• O ganho de CPU costuma ser pequeno em processadores recentes.\n" +
            "• O PC fica mais exposto a ataques de execução especulativa.\n" +
            "• Requer reiniciar o PC.\n\n" +
            "Deseja continuar?");

        AddO(tRisk, "hvci", "Desativar o isolamento de núcleo (HVCI/VBS)",
            () =>
            {
                RegSet("hvci", @"HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled", 0);
                RegSet("hvci", @"HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard", "EnableVirtualizationBasedSecurity", 0);
                RegSet("hvci", @"HKLM\SYSTEM\CurrentControlSet\Control\Lsa", "LsaCfgFlags", 0);
            },
            () => RegRestore("hvci"),
            false,
            "Isso desativa o isolamento de núcleo (HVCI) e a segurança baseada em virtualização (VBS).\n\n" +
            "• Pode aumentar o FPS em alguns PCs.\n" +
            "• Reduz a proteção do kernel contra malware e drivers maliciosos.\n" +
            "• Requer reiniciar o PC.\n\n" +
            "Deseja continuar?");

        AddO(tRisk, "startup", "Remover todos os programas da inicialização do Windows",
            () =>
            {
                foreach (var caminho in new[]
                {
                    @"HKCU\Software\Microsoft\Windows\CurrentVersion\Run",
                    @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run"
                })
                {
                    string[] nomes;
                    using (var raiz = Hive(caminho, out var sub))
                    using (var k = raiz.OpenSubKey(sub))
                        nomes = k?.GetValueNames() ?? Array.Empty<string>();

                    foreach (var nm in nomes)
                        if (nm != "") RegDelete("startup", caminho, nm);
                }
            },
            () => RegRestore("startup"),
            false,
            "Isso remove TODAS as entradas de inicialização automática (chaves Run do usuário e do sistema).\n\n" +
            "• Antivírus, drivers e utilitários de GPU ou áudio podem parar de iniciar sozinhos.\n" +
            "• Um backup é guardado e o botão DESFAZER TUDO restaura as entradas.\n\n" +
            "Deseja continuar?");

        AddO(tRisk, "bitlocker", "Desativar a criptografia do disco (BitLocker)",
            () =>
            {
                string st = PsOut("(Get-BitLockerVolume -MountPoint 'C:').ProtectionStatus").Trim();
                if (st.Equals("On", StringComparison.OrdinalIgnoreCase) || st == "1")
                    NotaSet("bitlocker", "estava", "on");
                Ps("Disable-BitLocker -MountPoint 'C:'");
            },
            () =>
            {
                if (NotaGet("bitlocker", "estava") != null)
                    Ps("Enable-BitLocker -MountPoint 'C:' -TpmProtector -UsedSpaceOnly -SkipHardwareTest");
                NotaRemove("bitlocker");
            },
            false,
            "Isso inicia a descriptografia do disco C: e pode levar horas.\n\n" +
            "• Desfazer inicia a criptografia novamente, o que também demora.\n" +
            "• Guarde sua chave de recuperação antes de continuar.\n" +
            "• Se a descriptografia ainda estiver em andamento, o desfazer pode falhar.\n\n" +
            "Deseja continuar?");

        AddO(tRisk, "defender", "Remover o Microsoft Defender via registro",
            () =>
            {
                const string pol = @"HKLM\SOFTWARE\Policies\Microsoft\Windows Defender";
                const string polRt = pol + @"\Real-Time Protection";
                RegSet("defender", pol, "DisableAntiSpyware", 1);
                RegSet("defender", pol, "DisableAntiVirus", 1);
                RegSet("defender", polRt, "DisableRealtimeMonitoring", 1);
                RegSet("defender", polRt, "DisableBehaviorMonitoring", 1);
                RegSet("defender", polRt, "DisableOnAccessProtection", 1);
                RegSet("defender", polRt, "DisableScanOnRealtimeEnable", 1);

                SvcSet("defender", "WinDefend", "disabled", true);
                SvcSet("defender", "WdNisSvc", "disabled", true);
                SvcSet("defender", "Sense", "disabled", true);

                foreach (var tarefa in new[]
                {
                    "Windows Defender Cache Maintenance",
                    "Windows Defender Cleanup",
                    "Windows Defender Scheduled Scan",
                    "Windows Defender Verification"
                })
                    Cmd($"schtasks /Change /TN \"Microsoft\\Windows\\Windows Defender\\{tarefa}\" /Disable");
            },
            () =>
            {
                RegRestore("defender");
                SvcRestore("defender");
                foreach (var tarefa in new[]
                {
                    "Windows Defender Cache Maintenance",
                    "Windows Defender Cleanup",
                    "Windows Defender Scheduled Scan",
                    "Windows Defender Verification"
                })
                    Cmd($"schtasks /Change /TN \"Microsoft\\Windows\\Windows Defender\\{tarefa}\" /Enable");
            },
            false,
            "Isso desativa o Microsoft Defender por registro e serviço.\n\n" +
            "• Só funciona de verdade se a Proteção contra Adulteração estiver desligada manualmente antes, em Segurança do Windows. O programa não desliga essa proteção por você.\n" +
            "• Com nenhum outro antivírus instalado, o Windows tende a religar o Defender sozinho.\n" +
            "• O PC fica sem proteção em tempo real enquanto isso estiver ativo. Instale outro antivírus antes, se for usar por muito tempo.\n" +
            "• Requer reiniciar o PC.\n\n" +
            "Deseja continuar?");

        AddO(tRisk, "edge_remove", "Remover completamente o Microsoft Edge do sistema",
            () =>
            {
                Cmd("taskkill /F /IM msedge.exe");
                Cmd("taskkill /F /IM msedgewebview2.exe");

                string[] bases =
                {
                    @"C:\Program Files (x86)\Microsoft\Edge\Application",
                    @"C:\Program Files\Microsoft\Edge\Application"
                };

                foreach (var baseDir in bases)
                {
                    try
                    {
                        if (!Directory.Exists(baseDir)) continue;
                        var versoes = Directory.GetDirectories(baseDir)
                            .Where(d => VersaoPastaRegex.IsMatch(Path.GetFileName(d)))
                            .OrderByDescending(d => d)
                            .ToList();

                        foreach (var v in versoes)
                        {
                            string setup = Path.Combine(v, "Installer", "setup.exe");
                            if (File.Exists(setup))
                            {
                                try
                                {
                                    var psi = new ProcessStartInfo
                                    {
                                        FileName = setup,
                                        Arguments = "--uninstall --force-uninstall --system-level --verbose-logging",
                                        UseShellExecute = false,
                                        CreateNoWindow = true,
                                        WindowStyle = ProcessWindowStyle.Hidden
                                    };
                                    using var p = Process.Start(psi);
                                    p?.WaitForExit(90000);
                                }
                                catch { }
                                break;
                            }
                        }
                    }
                    catch { }
                }

                SvcSet("edge_remove", "edgeupdate", "disabled", true);
                SvcSet("edge_remove", "edgeupdatem", "disabled", true);
                Cmd("schtasks /Change /TN \"MicrosoftEdgeUpdateTaskMachineCore\" /Disable");
                Cmd("schtasks /Change /TN \"MicrosoftEdgeUpdateTaskMachineUA\" /Disable");
            },
            () =>
            {
                SvcRestore("edge_remove");
                Cmd("schtasks /Change /TN \"MicrosoftEdgeUpdateTaskMachineCore\" /Enable");
                Cmd("schtasks /Change /TN \"MicrosoftEdgeUpdateTaskMachineUA\" /Enable");
                Msg(
                    "Os serviços de atualização do Edge foram reativados.\n\n" +
                    "O navegador em si precisa ser reinstalado manualmente pelo site microsoft.com/edge, já que o Windows não reinstala automaticamente um programa removido dessa forma.",
                    "Reinstalação manual necessária", MessageBoxButtons.OK, MessageBoxIcon.Information);
            },
            false,
            "Isso remove o Microsoft Edge do sistema, e não apenas impede que ele abra sozinho.\n\n" +
            "• Alguns recursos do Windows que dependem do Edge ou do WebView2 podem parar de funcionar, como Widgets, Pesquisa e abertura de PDF padrão.\n" +
            "• O Windows Update pode reinstalar o Edge mais tarde, mesmo com o serviço de atualização desativado.\n" +
            "• Desfazer não reinstala o navegador automaticamente. Será preciso baixar o instalador de novo pelo site da Microsoft.\n\n" +
            "Deseja continuar?");

        // ------------------------------------------------------------------
        // 7. ABA QUALITYINFO (diagnóstico, reparo e suporte — fora do "Aplicar tudo")
        // ------------------------------------------------------------------
        Pagina tQi = NovaPagina("QualityInfo", "Diagnóstico, reparo e suporte. Nenhum item entra em Aplicar tudo.", IconKind.Pulse);

        AddO(tQi, "sfc", "Verificar e reparar arquivos do sistema (SFC /scannow)",
            () => CmdJanela("sfc /scannow"),
            null, false, avisoSucesso: false);

        AddO(tQi, "dism", "Reparar a imagem do Windows (DISM /RestoreHealth)",
            () => CmdJanela("DISM /Online /Cleanup-Image /RestoreHealth"),
            null, false, avisoSucesso: false);

        AddO(tQi, "office_x64", "Verificar chave de licença do Office instalado (64 bits)",
            () =>
            {
                string dir = @"C:\Program Files\Microsoft Office\Office16";
                if (!Directory.Exists(dir)) { Msg("Pasta do Office 64 bits não encontrada:\n" + dir, "Aviso", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                AbrirCmdOffice(dir);
            },
            null, false, avisoSucesso: false);

        AddO(tQi, "office_x86", "Verificar chave de licença do Office instalado (32 bits)",
            () =>
            {
                string dir = @"C:\Program Files (x86)\Microsoft Office\Office16";
                if (!Directory.Exists(dir)) { Msg("Pasta do Office 32 bits não encontrada:\n" + dir, "Aviso", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
                AbrirCmdOffice(dir);
            },
            null, false, avisoSucesso: false);

        AddO(tQi, "rdp_notif", "Remover notificação de conexão RDP suspeita (Central de Segurança)",
            () =>
            {
                const string baseReg = @"SOFTWARE\Microsoft\Windows Defender Security Center";
                string[] subs;
                using (var k = Registry.LocalMachine.OpenSubKey(baseReg))
                    subs = k?.GetSubKeyNames() ?? Array.Empty<string>();
                foreach (var s in subs)
                    RegSet("rdp_notif", @"HKLM\" + baseReg + "\\" + s, "DisableNotifications", 1);
            },
            () => RegRestore("rdp_notif"),
            false,
            "Isso desativa as notificações da Central de Segurança do Windows (inclui o aviso de conexão RDP suspeita, junto com outras notificações da categoria, como antivírus e firewall).\n\n" +
            "• A proteção continua ativa, só o aviso na tela é que some.\n" +
            "• Se você depende desses avisos para perceber problemas, não recomendo aplicar.\n\n" +
            "Deseja continuar?",
            cor: CorAmarelo);

        AddO(tQi, "print_sharing_all", "Ativar compartilhamento de impressoras em todas as redes",
            () =>
            {
                foreach (var perfil in new[] { "Domain", "Private", "Public" })
                {
                    string atual = PsOut($"(Get-NetFirewallRule -DisplayGroup 'File and Printer Sharing' | Where-Object {{$_.Profile -match '{perfil}'}} | Select-Object -First 1).Enabled").Trim();
                    NotaSetSeAusente("print_sharing_all", perfil, atual == "True" ? "True" : "False");
                }
                Ps("Set-NetFirewallRule -DisplayGroup 'File and Printer Sharing' -Enabled True -Profile Domain,Private,Public");
            },
            () =>
            {
                foreach (var perfil in new[] { "Domain", "Private", "Public" })
                {
                    var n = NotaGet("print_sharing_all", perfil);
                    bool val = n != null && n.Valor == "True";
                    Ps($"Set-NetFirewallRule -DisplayGroup 'File and Printer Sharing' -Enabled {(val ? "True" : "False")} -Profile {perfil}");
                }
                NotaRemove("print_sharing_all");
            },
            false,
            "Isso ativa o Compartilhamento de Arquivos e Impressoras nas redes privada, pública e em todas as redes (o mesmo que marcar essas opções em Configurações de Compartilhamento Avançadas).\n\n" +
            "• Em redes públicas, isso expõe impressoras e pastas compartilhadas a outros dispositivos da mesma rede.\n" +
            "• Use apenas se este PC realmente compartilha uma impressora.\n\n" +
            "Deseja continuar?",
            cor: CorAmarelo);

        AddO(tQi, "print_share", "Corrigir compartilhamento de impressora (erro 0x00000bcb / PrintNightmare)",
            () =>
            {
                const string rpc = @"HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Printers\RPC";
                RegSet("print_share", rpc, "RpcAuthnLevelPrivacyEnabled", 0);

                const string pp = @"HKLM\SOFTWARE\Policies\Microsoft\Windows NT\Printers\PointAndPrint";
                RegSet("print_share", pp, "RestrictDriverInstallationToAdministrators", 0);
                RegSet("print_share", pp, "NoWarningNoElevationOnInstall", 1);
                RegSet("print_share", pp, "UpdatePromptSettings", 0);

                Cmd("net stop spooler & net start spooler");
            },
            () =>
            {
                RegRestore("print_share");
                Cmd("net stop spooler & net start spooler");
            },
            false,
            "Isso reverte parte das proteções que a Microsoft aplicou contra a vulnerabilidade PrintNightmare, para corrigir erros de compartilhamento de impressora (como o 0x00000bcb).\n\n" +
            "• Use somente em redes confiáveis (doméstica ou empresa fechada); nunca em PCs expostos à internet.\n" +
            "• Reduz a segurança da instalação de drivers de impressora pela rede.\n" +
            "• O serviço de Spooler é reiniciado automaticamente.\n\n" +
            "Deseja continuar?",
            cor: CorVermelho);

        AddO(tQi, "smb_insecure", "Permitir logons SMB inseguros (compartilhamentos antigos/NAS)",
            () =>
            {
                string atualGuest = PsOut("(Get-SmbClientConfiguration).EnableInsecureGuestLogons").Trim();
                string atualSig = PsOut("(Get-SmbClientConfiguration).RequireSecuritySignature").Trim();
                NotaSetSeAusente("smb_insecure", "guest", atualGuest == "True" ? "True" : "False");
                NotaSetSeAusente("smb_insecure", "sig", atualSig == "True" ? "True" : "False");

                Ps("Set-SmbClientConfiguration -EnableInsecureGuestLogons $true -Force");
                Ps("Set-SmbClientConfiguration -RequireSecuritySignature $false -Force");
            },
            () =>
            {
                var g = NotaGet("smb_insecure", "guest");
                var s = NotaGet("smb_insecure", "sig");
                bool guestVal = g != null && g.Valor == "True";
                bool sigVal = s != null && s.Valor == "True";
                Ps($"Set-SmbClientConfiguration -EnableInsecureGuestLogons ${(guestVal ? "true" : "false")} -Force");
                Ps($"Set-SmbClientConfiguration -RequireSecuritySignature ${(sigVal ? "true" : "false")} -Force");
                NotaRemove("smb_insecure");
            },
            false,
            "Isso permite conexões SMB sem autenticação segura (logon de convidado) e desativa a exigência de assinatura de segurança SMB.\n\n" +
            "• Necessário para acessar alguns NAS antigos e compartilhamentos de rede desatualizados.\n" +
            "• Deixa o PC vulnerável a ataques man-in-the-middle e a servidores SMB falsos na rede.\n" +
            "• Use apenas se souber exatamente por que precisa, de preferência em redes confiáveis.\n\n" +
            "Deseja continuar?",
            cor: CorVermelho);

        AddO(tQi, "smb1", "Ativar o protocolo SMB 1.0 (compatibilidade com dispositivos antigos)",
            () =>
            {
                NotaSetSeAusente("smb1", "estado", "ativado");
                Ps("Enable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol -All -NoRestart");
            },
            () =>
            {
                Ps("Disable-WindowsOptionalFeature -Online -FeatureName SMB1Protocol -NoRestart");
                NotaRemove("smb1");
            },
            false,
            "Isso ativa o protocolo SMB 1.0, removido por padrão do Windows por ser considerado profundamente inseguro (foi a porta de entrada do ataque WannaCry).\n\n" +
            "• Só é necessário para acessar NAS, impressoras de rede ou servidores muito antigos que não suportam versões mais novas do SMB.\n" +
            "• Deixa o PC exposto a malwares que se espalham pela rede.\n" +
            "• Requer reiniciar o PC para concluir a ativação e a remoção.\n\n" +
            "Deseja continuar?",
            cor: CorVermelho);

        // ------------------------------------------------------------------
        // 8. ABA MONITORAMENTO (última guia: contador de FPS, hardware e uso em tempo real)
        // ------------------------------------------------------------------
        Pagina tMon = NovaPagina("Monitoramento", "", IconKind.Chart);
        ConstruirMonitoramento(tMon);

        btnM.Click += async (s, e) => { await ExecutarLote(); };
        btnR.Click += async (s, e) => { await ReverterTudo(); };

        wheelRouter = new WheelRouter(this, () => ViewAtiva());
        Application.AddMessageFilter(wheelRouter);
        FormClosed += (s, e) => { if (wheelRouter != null) Application.RemoveMessageFilter(wheelRouter); EncerrarMonitores(); };
        ClientSizeChanged += (s, e) => AjustarSidebar();
        Activated += (s, e) => { if (!ocupado) AtualizarEstados(); };

        ResumeLayout(true);
        AjustarSidebar();
        LayoutFooter();
        Selecionar(0);

        AtualizarEstados();
        AtualizarMonitor();
        InicializarTimerRAM();
        InicializarTimerMonitor();
    }

    // ======================================================================
    //  Navegação e layout responsivo
    // ======================================================================
    private void Selecionar(int i)
    {
        if (i < 0 || i >= paginas.Count || i == paginaAtual) return;
        if (paginaAtual >= 0)
        {
            paginas[paginaAtual].View.Visible = false;
            paginas[paginaAtual].Nav.Selected = false;
        }
        paginaAtual = i;
        var p = paginas[i];
        p.Nav.Selected = true;
        header.Definir(p.Nome, p.Sub);
        p.View.Visible = true;
        AoSelecionarPagina(p);
    }

    // Em janelas estreitas a barra lateral vira uma coluna só de ícones.
    private void AjustarSidebar()
    {
        bool compacta = ClientSize.Width < this.Px(940);
        int alvo = compacta ? this.Px(64) : this.Px(236);
        if (sidebar.Width != alvo) sidebar.Width = alvo;
        LayoutSidebar();
    }

    private void LayoutSidebar()
    {
        int w = sidebar.Width, H = sidebar.Height;
        bool col = w < this.Px(140);
        int n = Math.Max(1, paginas.Count);
        int padX = this.Px(10), gap = this.Px(2), topo = this.Px(72);
        int bhMax = this.Px(36), bhMin = this.Px(30);
        int alturaCompleta = this.Px(196), alturaCompacta = this.Px(122);

        // 2 = medidores completos, 1 = medidores compactos (só texto), 0 = ocultos
        int modo = 0;
        int bh;
        if (col)
        {
            bh = Math.Clamp((H - topo) / n - gap, this.Px(28), bhMax);
        }
        else if ((H - topo - alturaCompleta) / n - gap >= bhMin)
        {
            modo = 2;
            bh = Math.Min(bhMax, (H - topo - alturaCompleta) / n - gap);
        }
        else if ((H - topo - alturaCompacta) / n - gap >= bhMin)
        {
            modo = 1;
            bh = Math.Min(bhMax, (H - topo - alturaCompacta) / n - gap);
        }
        else
        {
            bh = Math.Clamp((H - topo) / n - gap, this.Px(24), bhMin);
        }

        int y = topo;
        foreach (var p in paginas)
        {
            p.Nav.Collapsed = col;
            p.Nav.SetBounds(padX, y, w - padX * 2 - 1, bh);
            tip.SetToolTip(p.Nav, col ? p.Nome : "");
            y += bh + gap;
        }

        bool mostrar = modo > 0;
        mRam.Visible = mCpu.Visible = mDisk.Visible = lblCpuInfo.Visible = lblHardware.Visible = mostrar;
        if (mostrar)
        {
            bool compacto = modo == 1;
            mRam.Compacto = mCpu.Compacto = mDisk.Compacto = compacto;
            int mh = compacto ? this.Px(18) : this.Px(36);
            int espaco = compacto ? this.Px(4) : this.Px(10);
            int x = this.Px(18);
            int mw = w - x * 2 - 1;
            int by = H - this.Px(12);
            by -= this.Px(16); lblHardware.SetBounds(x, by, mw, this.Px(16));
            by -= this.Px(16); lblCpuInfo.SetBounds(x, by, mw, this.Px(16));
            by -= this.Px(10);
            by -= mh; mDisk.SetBounds(x, by, mw, mh);
            by -= espaco; by -= mh; mCpu.SetBounds(x, by, mw, mh);
            by -= espaco; by -= mh; mRam.SetBounds(x, by, mw, mh);
        }
        sidebar.Invalidate();
    }

    private void PintarSidebar(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        bool col = sidebar.Width < this.Px(140);
        int sz = this.Px(32);
        int x = col ? (sidebar.Width - sz) / 2 : this.Px(18);
        var marca = new RectangleF(x, this.Px(20), sz, sz);
        using (var path = Theme.Round(marca, this.Px(8)))
        using (var b = new SolidBrush(Theme.AccentFill))
            g.FillPath(b, path);
        Theme.DrawText(g, "M", Theme.FTitle, Rectangle.Round(marca), Color.White,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine);

        if (!col)
        {
            int tx = x + sz + this.Px(10);
            int tw = sidebar.Width - tx - this.Px(8);
            Theme.DrawText(g, "MaisterPatch", Theme.FTitle, new Rectangle(tx, this.Px(19), tw, this.Px(18)), Theme.TextHi,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
            Theme.DrawText(g, "versão " + Application.ProductVersion.Split('+')[0], Theme.FSmall,
                new Rectangle(tx, this.Px(37), tw, this.Px(16)), Theme.TextMute,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis);
        }

        using var pen = new Pen(Theme.Stroke);
        g.DrawLine(pen, sidebar.Width - 1, 0, sidebar.Width - 1, sidebar.Height);
    }

    private void LayoutFooter()
    {
        int w = footer.Width, h = footer.Height;
        if (w <= 0) return;
        int pad = Theme.PagePad(footer, w);
        int bh = this.Px(40);
        btnM.Size = new Size(this.Px(260), bh);
        btnR.Size = new Size(this.Px(150), bh);
        int by = (h - bh) / 2;
        btnM.Location = new Point(w - pad - btnM.Width, by);
        btnR.Location = new Point(btnM.Left - this.Px(10) - btnR.Width, by);
        int lw = Math.Max(this.Px(80), btnR.Left - pad - this.Px(24));
        lbl.SetBounds(pad, h / 2 - this.Px(16), lw, this.Px(20));
        pBar.SetBounds(pad, h / 2 + this.Px(10), lw, this.Px(4));
    }

    // ======================================================================
    //  Execução de opções (toggle = aplicar/desfazer; botão = executar)
    // ======================================================================
    private void SetStatus(string texto, bool andamento)
    {
        lbl.Text = texto;
        pBar.Indeterminate = andamento;
    }

    // Pode ser chamado de qualquer thread (usado pelas ações que mostram avisos).
    private DialogResult Msg(string texto, string titulo, MessageBoxButtons botoes = MessageBoxButtons.OK, MessageBoxIcon icone = MessageBoxIcon.None, MessageBoxDefaultButton padrao = MessageBoxDefaultButton.Button1)
    {
        if (InvokeRequired)
            return (DialogResult)Invoke(new Func<DialogResult>(() => MessageBox.Show(this, texto, titulo, botoes, icone, padrao)));
        return MessageBox.Show(this, texto, titulo, botoes, icone, padrao);
    }

    private async Task AoAtivar(OptionCard card, string id, string tx, Action ac, Action? undo, string? confirm, bool avisoSucesso)
    {
        if (ocupado)
        {
            lbl.Text = "Aguarde a conclusão da operação em andamento…";
            return;
        }

        bool jaAplicado;
        lock (gate) { jaAplicado = aplicados.Contains(id); }

        // Item ativo no sistema, mas aplicado fora deste programa: não há backup do valor original
        if (undo != null && !jaAplicado && detectores.TryGetValue(id, out var det) && SafeDet(det))
        {
            lbl.Text = "Já está ativo no sistema (aplicado fora do programa). Sem backup do valor original, não dá para desfazer por aqui.";
            return;
        }

        // Alternância já ligada: desligar = desfazer
        if (undo != null && jaAplicado)
        {
            await Executar(card, "Revertendo: " + tx, undo, () => MarcarRevertido(id), "Revertido: " + tx);
            return;
        }

        if (confirm != null &&
            Msg(confirm, "Confirmação necessária", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;

        await Executar(card, "Aplicando: " + tx, ac,
            undo != null ? () => MarcarAplicado(id) : null,
            (avisoSucesso ? "Aplicado: " : "Executado: ") + tx);
    }

    private async Task Executar(OptionCard card, string status, Action trabalho, Action? depois, string final)
    {
        ocupado = true;
        card.Busy = true;
        SetStatus(status, true);
        try
        {
            await Task.Run(trabalho);
            depois?.Invoke();
            SetStatus(final, false);
        }
        catch (Exception ex)
        {
            SetStatus("Falha: " + ex.Message, false);
        }
        finally
        {
            card.Busy = false;
            ocupado = false;
            pBar.Indeterminate = false;
            AtualizarEstados();
        }
    }

    // ======================================================================
    //  Hardware
    // ======================================================================
    private void DetectarEfetivarHardware()
    {
        string curto = "GPU não identificada";
        string longo = curto;
        try
        {
            using (RegistryKey? key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000"))
            {
                if (key != null)
                {
                    string desc = key.GetValue("DriverDesc")?.ToString() ?? "";
                    if (desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                    {
                        curto = "GPU: NVIDIA GeForce";
                        longo = "Placa de vídeo detectada: NVIDIA GeForce (tweaks ativos)";
                    }
                    else if (desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                    {
                        curto = "GPU: AMD Radeon";
                        longo = "Placa de vídeo detectada: AMD Radeon (tweaks ativos)";
                    }
                    else
                    {
                        curto = $"GPU: {desc}";
                        longo = $"Hardware de vídeo: {desc}";
                    }
                }
            }
        }
        catch { }
        lblHardware.Text = curto;
        tip.SetToolTip(lblHardware, longo);
    }

    // Lê o nome do processador do registro e o encurta (remove (R)/(TM) e a frequência)
    private string ObterNomeProcessador()
    {
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0"))
            {
                string nome = k?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "";
                if (nome == "") return "";
                nome = nome.Replace("(R)", "").Replace("(TM)", "");
                nome = Regex.Replace(nome, @"\s*@\s*[\d.]+\s*GHz", "", RegexOptions.IgnoreCase);
                nome = Regex.Replace(nome, @"\bCPU\b", "", RegexOptions.IgnoreCase);
                nome = Regex.Replace(nome, @"\s+", " ").Trim();
                return nome;
            }
        }
        catch { return ""; }
    }

    // ======================================================================
    //  Monitor em tempo real (RAM, CPU, armazenamento)
    // ======================================================================
    private void InicializarTimerMonitor()
    {
        monitorTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        monitorTimer.Tick += (s, e) => { AtualizarMonitor(); AtualizarPaginaMonitor(); };
        monitorTimer.Start();
    }

    private void AtualizarMonitor()
    {
        // RAM
        try
        {
            var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                double usadoGb = (ms.ullTotalPhys - ms.ullAvailPhys) / 1024.0 / 1024 / 1024;
                double totalGb = ms.ullTotalPhys / 1024.0 / 1024 / 1024;
                int pct = (int)Math.Clamp(ms.dwMemoryLoad, 0, 100);
                mRam.Set(pct, $"{pct}% · {usadoGb:F1}/{totalGb:F1} GB");
            }
        }
        catch { }

        // CPU
        try
        {
            if (GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            {
                ulong idle = ToULong(idleFt), kernel = ToULong(kernelFt), user = ToULong(userFt);
                if (cpuInicializado)
                {
                    ulong di = idle > prevIdle ? idle - prevIdle : 0;
                    ulong dk = kernel > prevKernel ? kernel - prevKernel : 0;
                    ulong du = user > prevUser ? user - prevUser : 0;
                    ulong total = dk + du;
                    int pct = total > 0 ? (int)Math.Round((1.0 - (double)di / total) * 100.0) : 0;
                    pct = Math.Clamp(pct, 0, 100);
                    mCpu.Set(pct, $"{pct}%");
                }
                prevIdle = idle; prevKernel = kernel; prevUser = user; cpuInicializado = true;
            }
        }
        catch { }

        // Armazenamento
        try
        {
            var drive = new DriveInfo("C");
            if (drive.IsReady)
            {
                double totalGb = drive.TotalSize / 1024.0 / 1024 / 1024;
                double livreGb = drive.AvailableFreeSpace / 1024.0 / 1024 / 1024;
                double usadoGb = totalGb - livreGb;
                int pct = totalGb > 0 ? (int)Math.Round(usadoGb / totalGb * 100) : 0;
                pct = Math.Clamp(pct, 0, 100);
                mDisk.Set(pct, $"{pct}% · {livreGb:F0} GB livres");
            }
        }
        catch { }
    }

    // ======================================================================
    //  Monitor inteligente de RAM (limpeza automática acima de 70%)
    //  Roda fora da thread da interface e, no máximo, a cada 20 s.
    // ======================================================================
    private void InicializarTimerRAM()
    {
        ramTimer = new System.Windows.Forms.Timer { Interval = 5000 };
        ramTimer.Tick += async (s, e) =>
        {
            try
            {
                var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (!GlobalMemoryStatusEx(ref ms)) return;
                float usoPercent = ms.dwMemoryLoad;
                if (usoPercent > 70.0f && !ocupado && (DateTime.Now - ultimaLimpezaAuto).TotalSeconds >= 20)
                {
                    ultimaLimpezaAuto = DateTime.Now;
                    await Task.Run(LimparCacheRAM);
                    if (!ocupado)
                        lbl.Text = $"[Monitor inteligente] RAM acima de 70% ({usoPercent:F1}%). Cache limpo automaticamente!";
                }
            }
            catch { }
        };
        ramTimer.Start();
    }

    private void LimparCacheRAM()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        foreach (Process p in Process.GetProcesses())
        {
            try { EmptyWorkingSet(p.Handle); }
            catch { }
            finally { p.Dispose(); }
        }
    }

    // ======================================================================
    //  Desfazer tudo (reverte todos os itens aplicados, inclusive os arriscados)
    // ======================================================================
    private async Task ReverterTudo()
    {
        if (ocupado) return;

        List<Opcao> pendentes;
        lock (gate) { pendentes = opcoes.Where(o => o.Desfazer != null && aplicados.Contains(o.Id)).ToList(); }

        if (pendentes.Count == 0)
        {
            Msg("Não há nenhuma alteração aplicada por este programa para desfazer.", "Desfazer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (Msg(
                $"Reverter {pendentes.Count} alteração(ões) para os valores originais? Isso inclui itens da aba Arriscados.",
                "Restaurar", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        btnM.Enabled = btnR.Enabled = btnGuia.Enabled = pagesHost.Enabled = false;
        Cursor = Cursors.WaitCursor;
        ocupado = true;

        try
        {
            pBar.Indeterminate = false;
            pBar.Value = 0;

            int at = 0;
            foreach (var o in pendentes)
            {
                at++;
                lbl.Text = $"Revertendo {at}/{pendentes.Count}: {o.Texto}";
                pBar.Value = (at * 100) / pendentes.Count;
                await Task.Run(() => o.Desfazer!());
                MarcarRevertido(o.Id);
            }

            lbl.Text = "Alterações revertidas!";
        }
        finally
        {
            Cursor = Cursors.Default;
            btnM.Enabled = btnR.Enabled = btnGuia.Enabled = pagesHost.Enabled = true;
            ocupado = false;
            AtualizarEstados();
        }

        Msg("Sistema restaurado! Reinicie o PC.", "Sucesso", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }
}
