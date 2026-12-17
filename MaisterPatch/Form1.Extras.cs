using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using MaisterPatch.UI;

namespace MaisterPatch;

public partial class Form1
{
    // ======================================================================
    //  Dados compartilhados pelos recursos novos
    // ======================================================================
    private sealed record CardDef(string Id, string Titulo, string? Desc, OptionKind Kind, Severity Sev, Func<OptionCard, Task> Ativar, string PaginaNome);

    private readonly List<CardDef> defs = new List<CardDef>();
    private readonly Dictionary<string, string> paginaDe = new Dictionary<string, string>();
    private readonly HashSet<string> riscoIds = new HashSet<string>();
    private readonly Dictionary<string, Func<bool>> detectores = new Dictionary<string, Func<bool>>();

    private readonly SearchBox searchBox = new SearchBox();
    private readonly FluentButton btnGuia = new FluentButton { Text = "Aplicar esta guia", Style = BtnStyle.Subtle, Visible = false };
    private readonly PageView searchView = new PageView { Dock = DockStyle.Fill, Visible = false };
    private readonly List<OptionCard> cardsBusca = new List<OptionCard>();
    private bool buscando = false;

    private PageView? startupView;
    private Pagina? pInit;
    private bool startupCarregado = false;

    // ======================================================================
    //  Estado real do sistema (detectores)
    // ======================================================================
    private static bool RegIs(string path, string name, int esperado)
    {
        try
        {
            using (var raiz = Hive(path, out var sub))
            using (var k = raiz.OpenSubKey(sub, false))
            {
                return k?.GetValue(name) is int v && v == esperado;
            }
        }
        catch { return false; }
    }

    // true = desativado, false = ativo, null = serviço inexistente neste Windows
    private static bool? SvcDesativado(string svc)
    {
        try
        {
            using (var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + svc))
            {
                if (k == null) return null;
                return k.GetValue("Start") is int s && s == 4;
            }
        }
        catch { return null; }
    }

    private static bool TodosDesativados(string[] svcs)
    {
        var st = svcs.Select(SvcDesativado).Where(x => x.HasValue).ToList();
        return st.Count > 0 && st.All(x => x == true);
    }

    private static bool SafeDet(Func<bool> f)
    {
        try { return f(); } catch { return false; }
    }

    private void InicializarDetectores()
    {
        var d = detectores;
        d["visual"] = () => RegIs(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 2);
        d["delivery"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0);
        d["edge"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\MicrosoftEdge\Main", "AllowPrelaunch", 0);
        d["wsearch"] = () => SvcDesativado("WSearch") == true;
        d["gamedvr"] = () => RegIs(@"HKCU\System\GameConfigStore", "GameDVR_Enabled", 0)
                          && RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\GameDVR", "AllowGameDVR", 0);
        d["throttling"] = () => RegIs(@"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerThrottling", "PowerThrottlingOff", 1);
        d["java"] = () => SvcDesativado("JavaUpdate") == true;
        d["adobe"] = () => SvcDesativado("AdobeARMservice") == true;
        d["chrome"] = () => TodosDesativados(new[] { "gupdate", "gupdatem" });
        d["copilot"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1)
                          && RegIs(@"HKCU\Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1);

        // Privacidade
        d["ads"] = () => RegIs(CdmPath, CdmNomes[0], 0) && RegIs(CdmPath, "SystemPaneSuggestionsEnabled", 0);
        d["advid"] = () => RegIs(@"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0);
        d["consumer"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1);
        d["tailored"] = () => RegIs(@"HKCU\Software\Policies\Microsoft\Windows\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1);
        d["bingsearch"] = () => RegIs(@"HKCU\Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1);
        d["feedback"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1);
        d["telem_min"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0);
        d["activity"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0)
                           && RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0);
        d["widgets"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0)
                          && RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Feeds", "EnableFeeds", 0);
        d["recall"] = () => RegIs(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);

        // Avançado / Games
        d["faststart"] = () => RegIs(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0);
        d["gamemode"] = () => RegIs(@"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled", 1)
                           && RegIs(@"HKCU\Software\Microsoft\GameBar", "AllowAutoGameMode", 1);
        d["hags"] = () => RegIs(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2);
        d["mmcss"] = () => RegIs(MmcssPath, "NetworkThrottlingIndex", -1) && RegIs(MmcssPath + @"\Tasks\Games", "GPU Priority", 8);
        d["timer"] = () => RegIs(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 1);
        d["msi"] = () =>
        {
            var caminhos = CaminhosMsiGpu();
            return caminhos.Count > 0 && caminhos.All(p => RegIs(p, "MSISupported", 1));
        };
    }

    private void InicializarDescricoesExtras()
    {
        var d = descricoes;
        // Privacidade
        d["tarefas_telem"] = "Desativa as tarefas agendadas de coleta (Compatibility Appraiser, CEIP, diagnóstico de disco). Só reativa as que estavam ativas.";
        d["ads"] = "Remove sugestões, dicas e anúncios do Menu Iniciar, tela de bloqueio e Explorador de Arquivos.";
        d["advid"] = "Impede que apps usem seu ID de publicidade para anúncios personalizados.";
        d["consumer"] = "Bloqueia a instalação automática de apps sugeridos (Candy Crush, TikTok e similares).";
        d["tailored"] = "Impede a Microsoft de usar seus dados de diagnóstico para personalizar dicas e anúncios.";
        d["bingsearch"] = "A pesquisa do Menu Iniciar passa a buscar só no PC, sem enviar o que você digita ao Bing.";
        d["feedback"] = "Para de pedir avaliações e feedback ao Windows.";
        d["telem_min"] = "Reduz o envio de dados de diagnóstico ao mínimo permitido pela sua edição do Windows.";
        d["activity"] = "Desativa o Histórico de Atividades e a sincronização da linha do tempo.";
        d["widgets"] = "Remove o painel de Widgets e Notícias da barra de tarefas e o processo em segundo plano.";
        d["recall"] = "Bloqueia o Recall e a análise de dados por IA (capturas de tela periódicas) por política.";
        // Limpeza
        d["lixeira"] = "Apaga definitivamente tudo que está na Lixeira, em todas as unidades.";
        d["winupd_cache"] = "Apaga os arquivos já baixados pelo Windows Update. Podem ser baixados de novo se necessário.";
        d["cleanmgr"] = "Roda a Limpeza de Disco com as categorias seguras. Preserva Downloads, Lixeira e instalações anteriores.";
        d["dism_clean"] = "Limpa componentes antigos da pasta WinSxS (sem remover a possibilidade de desinstalar atualizações). Pode demorar.";
        d["dns_flush"] = "Limpa o cache DNS. Útil quando um site não abre ou aponta para o endereço antigo.";
        d["reserved"] = "Libera cerca de 7 GB reservados para atualizações. Requer nenhuma atualização pendente.";
        d["winold"] = "Apaga a pasta Windows.old (instalação anterior). Depois disso não é possível voltar à versão antiga.";
        // Avançado / Games
        d["faststart"] = "Faz o desligamento ser completo. Resolve travamentos pós-boot e problemas com dual boot, mas pode ligar mais devagar em HDD.";
        d["gamemode"] = "Ativa o Modo de Jogo do Windows, que prioriza o jogo em primeiro plano.";
        d["hags"] = "Agendamento de GPU acelerado por hardware. Pode reduzir a latência. Requer GPU/driver compatível e reiniciar.";
        d["mmcss"] = "Remove o limite de rede para multimídia e eleva a prioridade de CPU/GPU para jogos.";
        d["tcp"] = "Autotuning normal, RSS ativo e ECN desativado. Ajuste conservador de TCP para jogos e streaming.";
        d["timer"] = "Desativa o tick dinâmico e pede resolução de timer global. O efeito varia por PC; teste e compare. Requer reiniciar.";
        d["msi"] = "Ativa interrupções MSI na placa de vídeo, o que pode reduzir latência e travadas. Requer reiniciar.";
    }

    // ======================================================================
    //  Estados dos cartões (aplicado pelo programa x estado real do sistema)
    // ======================================================================
    private void AtualizarEstados()
    {
        foreach (var c in cards)
        {
            if (c.Kind != OptionKind.Toggle) continue;
            bool ap;
            lock (gate) { ap = aplicados.Contains(c.OptionId); }
            c.Checked = ap;

            bool? real = null;
            if (detectores.TryGetValue(c.OptionId, out var det)) real = SafeDet(det);

            if (real == true && !ap) c.DefinirEstado("JÁ ATIVO", Theme.Ok);
            else if (real == false && ap) c.DefinirEstado("DIVERGENTE", Theme.Warn);
            else c.DefinirEstado(null, Theme.Accent);
        }
        foreach (var pg in paginas) pg.View.Relayout();
        searchView.Relayout();
    }

    // ======================================================================
    //  Cabeçalho: busca global + "Aplicar esta guia"
    // ======================================================================
    private void ConfigurarCabecalho()
    {
        header.Controls.Add(searchBox);
        header.Controls.Add(btnGuia);
        header.Controls.Add(btnFpsToggle);
        header.Controls.Add(btnFpsHotkey);
        pagesHost.Controls.Add(searchView);
        header.Resize += (s, e) => LayoutHeader();
        searchBox.QueryChanged += (s, e) => AplicarBusca(searchBox.Query);
        btnGuia.Click += async (s, e) => await AplicarGuia();
        btnFpsToggle.Click += (s, e) => AlternarFps();
        btnFpsHotkey.Click += (s, e) => AlterarHotkey();
    }

    private void LayoutHeader()
    {
        int w = header.Width;
        if (w <= 0) return;
        int pad = Theme.PagePad(header, w);
        int h = this.Px(36);
        int y = this.Px(22);
        bool naMon = btnFpsToggle.Visible;

        int sw = naMon
            ? Math.Clamp((int)(w * 0.18), this.Px(150), this.Px(240))
            : Math.Clamp((int)(w * 0.26), this.Px(180), this.Px(320));
        searchBox.SetBounds(w - pad - sw, y, sw, h);
        int esq = searchBox.Left;

        if (naMon)
        {
            int bwHot = this.Px(220);
            btnFpsHotkey.SetBounds(esq - this.Px(10) - bwHot, y, bwHot, h);
            int bwTog = this.Px(130);
            btnFpsToggle.SetBounds(btnFpsHotkey.Left - this.Px(10) - bwTog, y, bwTog, h);
            esq = btnFpsToggle.Left;
        }
        else if (btnGuia.Visible)
        {
            int bw = this.Px(190);
            btnGuia.SetBounds(esq - this.Px(10) - bw, y, bw, h);
            esq = btnGuia.Left;
        }
        header.ReservaDireita = w - esq;
        header.Invalidate();
    }

    private PageView? ViewAtiva()
        => buscando ? searchView : (paginaAtual >= 0 ? paginas[paginaAtual].View : null);

    private void LimparBuscaSeAtiva()
    {
        if (buscando || searchBox.Query.Length > 0) searchBox.Clear();
    }

    private void AoSelecionarPagina(Pagina p)
    {
        int n = opcoes.Count(o => o.Lote && paginaDe.TryGetValue(o.Id, out var pn) && pn == p.Nome);
        btnGuia.Visible = n > 0 && !buscando && p != pMon;
        btnGuia.Text = $"Aplicar esta guia ({n})";
        btnFpsToggle.Visible = btnFpsHotkey.Visible = (p == pMon) && !buscando;
        LayoutHeader();
        if (p == pInit && !startupCarregado) ReconstruirStartup();
        if (p == pMon) PrepararMonitor();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.F))
        {
            searchBox.FocusBox();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ======================================================================
    //  Busca global (clona os cartões que combinam com o texto)
    // ======================================================================
    private static string Normalizar(string s)
    {
        var sb = new StringBuilder();
        foreach (char ch in s.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }

    private void AplicarBusca(string q)
    {
        q = q.Trim();

        foreach (var c in cardsBusca) cards.Remove(c);
        cardsBusca.Clear();

        if (q.Length == 0)
        {
            if (!buscando) return;
            buscando = false;
            searchView.Clear();
            searchView.Visible = false;
            if (paginaAtual >= 0)
            {
                var p = paginas[paginaAtual];
                header.Definir(p.Nome, p.Sub);
                p.View.Visible = true;
                AoSelecionarPagina(p);
            }
            return;
        }

        var tokens = Normalizar(q).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var achados = defs
            .Where(d =>
            {
                string alvo = Normalizar(d.Titulo + " " + d.Desc + " " + d.PaginaNome);
                return tokens.All(t => alvo.Contains(t));
            })
            .OrderBy(d => paginas.FindIndex(p => p.Nome == d.PaginaNome))
            .ToList();

        searchView.Clear();
        string? ultima = null;
        foreach (var d in achados)
        {
            if (d.PaginaNome != ultima)
            {
                searchView.AddItem(new SectionHeader(d.PaginaNome));
                ultima = d.PaginaNome;
            }
            var card = new OptionCard(d.Id, d.Titulo, d.Desc, d.Kind, d.Sev);
            card.Click += async (s, e) => await d.Ativar(card);
            searchView.AddItem(card);
            cards.Add(card);
            cardsBusca.Add(card);
        }
        if (achados.Count == 0) searchView.AddItem(new SectionHeader("Nenhum resultado. Tente outra palavra."));

        if (!buscando)
        {
            buscando = true;
            if (paginaAtual >= 0) paginas[paginaAtual].View.Visible = false;
            searchView.Visible = true;
        }
        header.Definir("Resultados da busca", $"{achados.Count} resultado(s) para “{q}”");
        btnGuia.Visible = false;
        btnFpsToggle.Visible = btnFpsHotkey.Visible = false;
        LayoutHeader();
        AtualizarEstados();
    }

    // ======================================================================
    //  Aplicar por guia / conjunto de itens (também usado por perfis e importação)
    // ======================================================================
    private async Task AplicarGuia()
    {
        if (paginaAtual < 0 || ocupado) return;
        var pg = paginas[paginaAtual];
        var itens = opcoes.Where(o => o.Lote && paginaDe.TryGetValue(o.Id, out var pn) && pn == pg.Nome).ToList();
        await ExecutarConjunto($"Aplicar os itens seguros da guia {pg.Nome}", itens, true,
            $"{itens.Count} otimização(ões) desta guia serão aplicadas.\n\nSerá criado um Ponto de Restauração antes.");
    }

    private async Task ExecutarLote()
    {
        var itens = opcoes.Where(o => o.Lote).ToList();
        await ExecutarConjunto("Aplicar as otimizações seguras", itens, true,
            "Somente os itens seguros são aplicados. Itens opcionais, arriscados e as ferramentas de suporte ficam de fora e podem ser aplicados um a um.\n\nSerá criado um Ponto de Restauração antes.");
    }

    private async Task ExecutarConjunto(string titulo, List<Opcao> itens, bool pedirConfirmacao, string aviso)
    {
        if (ocupado) return;

        // Itens que já estão ativos no sistema (aplicados fora do programa) não precisam ser reaplicados
        int jaAtivos = 0;
        var fila = new List<Opcao>();
        foreach (var o in itens)
        {
            bool ap;
            lock (gate) { ap = aplicados.Contains(o.Id); }
            if (o.Desfazer != null && !ap && detectores.TryGetValue(o.Id, out var det) && SafeDet(det)) { jaAtivos++; continue; }
            fila.Add(o);
        }

        if (fila.Count == 0)
        {
            Msg(jaAtivos > 0 ? "Todos os itens já estão ativos no sistema." : "Nenhum item para aplicar.", titulo, MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        if (pedirConfirmacao &&
            Msg(titulo + "\n\n" + aviso + (jaAtivos > 0 ? $"\n\n({jaAtivos} item(ns) já ativo(s) no sistema serão ignorados.)" : "") + "\n\nDeseja continuar?",
                "Segurança", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        btnM.Enabled = btnR.Enabled = btnGuia.Enabled = pagesHost.Enabled = false;
        Cursor = Cursors.WaitCursor;
        ocupado = true;

        try
        {
            int tot = fila.Count + 1, at = 0;
            pBar.Indeterminate = false;
            pBar.Value = 0;

            at++;
            lbl.Text = $"Etapa {at}/{tot}: Habilitando restauração e criando ponto...";
            pBar.Value = (at * 100) / tot;

            await Task.Run(() =>
            {
                Ps("Enable-ComputerRestore -Drive 'C:\\'");
                Cmd("vssadmin resize shadowstorage /on=C: /for=C: /maxsize=5%");
                Ps("Checkpoint-Computer -Description 'Antes do MaisterPatch' -RestorePointType MODIFY_SETTINGS");
            });

            foreach (var o in fila)
            {
                at++;
                lbl.Text = $"Etapa {at}/{tot}: {o.Texto}";
                pBar.Value = (at * 100) / tot;
                await Task.Run(() => o.Aplicar());
                if (o.Desfazer != null) MarcarAplicado(o.Id);
            }

            lbl.Text = "Concluído!";
        }
        finally
        {
            Cursor = Cursors.Default;
            btnM.Enabled = btnR.Enabled = btnGuia.Enabled = pagesHost.Enabled = true;
            ocupado = false;
            AtualizarEstados();
        }

        if (Msg("Concluído! Deseja reiniciar agora?", "Reiniciar", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes)
            Cmd("shutdown /r /t 5");
    }

    // ======================================================================
    //  Gerenciador de inicialização (liga/desliga individual, sem apagar nada)
    //  Usa a mesma chave StartupApproved do Gerenciador de Tarefas do Windows.
    // ======================================================================
    private const string AprovadoBase = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    private sealed record StartupEntry(string Nome, string Comando, string Grupo, RegistryHive Hive, string Aprovado, bool Habilitado);

    private static bool LerHabilitado(RegistryHive hive, string aprovado, string nome)
    {
        try
        {
            using (var raiz = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
            using (var k = raiz.OpenSubKey(aprovado))
            {
                var v = k?.GetValue(nome) as byte[];
                if (v == null || v.Length == 0) return true;
                return (v[0] & 1) == 0;
            }
        }
        catch { return true; }
    }

    private static bool EscreverHabilitado(StartupEntry e, bool habilitar)
    {
        try
        {
            using (var raiz = RegistryKey.OpenBaseKey(e.Hive, RegistryView.Registry64))
            using (var k = raiz.CreateSubKey(e.Aprovado, true))
            {
                var dados = new byte[12];
                if (habilitar) dados[0] = 2;
                else
                {
                    dados[0] = 3;
                    BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(dados, 4);
                }
                k.SetValue(e.Nome, dados, RegistryValueKind.Binary);
            }
            return true;
        }
        catch { return false; }
    }

    private static List<StartupEntry> LerStartup()
    {
        var lista = new List<StartupEntry>();

        void Run(RegistryHive hive, string runPath, string aprovado, string grupo)
        {
            try
            {
                using (var raiz = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64))
                using (var k = raiz.OpenSubKey(runPath))
                {
                    if (k == null) return;
                    foreach (var nome in k.GetValueNames())
                    {
                        if (string.IsNullOrEmpty(nome)) continue;
                        string cmd = k.GetValue(nome)?.ToString() ?? "";
                        lista.Add(new StartupEntry(nome, cmd, grupo, hive, aprovado, LerHabilitado(hive, aprovado, nome)));
                    }
                }
            }
            catch { }
        }

        void Pasta(string dir, RegistryHive hive, string grupo)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir))
                {
                    string n = Path.GetFileName(f);
                    if (n.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                    lista.Add(new StartupEntry(n, f, grupo, hive, AprovadoBase + "StartupFolder", LerHabilitado(hive, AprovadoBase + "StartupFolder", n)));
                }
            }
            catch { }
        }

        Run(RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Run", AprovadoBase + "Run", "Programas do usuário atual");
        Run(RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", AprovadoBase + "Run", "Programas de todos os usuários");
        Run(RegistryHive.LocalMachine, @"SOFTWARE\Wow6432Node\Microsoft\Windows\CurrentVersion\Run", AprovadoBase + "Run32", "Programas de todos os usuários (32 bits)");
        Pasta(Environment.GetFolderPath(Environment.SpecialFolder.Startup), RegistryHive.CurrentUser, "Pasta Inicializar do usuário");
        Pasta(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), RegistryHive.LocalMachine, "Pasta Inicializar de todos os usuários");
        return lista;
    }

    private void ReconstruirStartup()
    {
        if (startupView == null) return;
        startupCarregado = true;
        startupView.Clear();

        var atualizar = new OptionCard("startup_refresh", "Atualizar lista", "Recarrega os programas que iniciam junto com o Windows.", OptionKind.Action, Severity.Normal);
        atualizar.Click += (s, e) => BeginInvoke(new Action(ReconstruirStartup));
        startupView.AddItem(atualizar);

        var lista = LerStartup();
        if (lista.Count == 0)
        {
            startupView.AddItem(new SectionHeader("Nenhum programa de inicialização encontrado."));
            return;
        }

        foreach (var grupo in lista.GroupBy(x => x.Grupo))
        {
            startupView.AddItem(new SectionHeader(grupo.Key));
            foreach (var en in grupo.OrderBy(x => x.Nome, StringComparer.OrdinalIgnoreCase))
            {
                string cmd = en.Comando.Length > 150 ? en.Comando.Substring(0, 150) + "…" : en.Comando;
                bool sensivel = System.Text.RegularExpressions.Regex.IsMatch(en.Nome + " " + en.Comando,
                    "security|defender|antivir|avast|kaspersky|norton|mcafee|bitdefender|eset", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                var card = new OptionCard("startup:" + en.Nome, en.Nome, cmd, OptionKind.Toggle, sensivel ? Severity.Attention : Severity.Normal);
                card.Checked = en.Habilitado;
                card.Click += (s, e) =>
                {
                    bool novo = !card.Checked;
                    if (EscreverHabilitado(en, novo))
                    {
                        card.Checked = novo;
                        lbl.Text = (novo ? "Ativado na inicialização: " : "Desativado na inicialização: ") + en.Nome;
                    }
                    else lbl.Text = "Não foi possível alterar: " + en.Nome;
                };
                startupView.AddItem(card);
            }
        }
    }

    // ======================================================================
    //  Perfis e configuração (exportar / importar)
    // ======================================================================
    private static readonly string[] PerfilMinimo =
    {
        "temp", "fax", "wallet", "retaildemo", "maps", "diag", "delivery",
        "ads", "advid", "consumer", "tailored", "feedback", "tarefas_telem"
    };

    private static readonly string[] PerfilEscritorio = PerfilMinimo.Concat(new[]
    {
        "legados", "telemetria", "telem_min", "activity", "bingsearch", "widgets", "recall", "copilot"
    }).ToArray();

    private static readonly string[] PerfilGamer = PerfilMinimo.Concat(new[]
    {
        "legados", "telemetria", "gamedvr", "throttling", "plano", "nagle", "lso", "dns",
        "gamemode", "mmcss", "tcp", "green", "visual", "ram"
    }).ToArray();

    private void AddAcao(Pagina pg, string titulo, string desc, Func<Task> acao)
    {
        var card = new OptionCard("acao:" + titulo, titulo, desc, OptionKind.Action, Severity.Normal);
        card.Click += async (s, e) =>
        {
            if (ocupado) { lbl.Text = "Aguarde a conclusão da operação em andamento…"; return; }
            try { await acao(); }
            catch (Exception ex) { SetStatus("Falha: " + ex.Message, false); }
        };
        pg.View.AddItem(card);
    }

    private void ConstruirPerfis(Pagina pg)
    {
        Secao(pg, "Perfis prontos");
        AddAcao(pg, "Perfil Mínimo", "Temporários, serviços sem uso, telemetria básica, anúncios e sugestões. Seguro para qualquer PC.",
            () => AplicarPerfil("Perfil Mínimo", PerfilMinimo));
        AddAcao(pg, "Perfil Escritório", "Mínimo + privacidade completa, serviços legados, Widgets, Recall e Copilot desativados.",
            () => AplicarPerfil("Perfil Escritório", PerfilEscritorio));
        AddAcao(pg, "Perfil Gamer", "Mínimo + Game Mode, plano Desempenho Máximo, rede e prioridade para jogos, efeitos visuais reduzidos.",
            () => AplicarPerfil("Perfil Gamer", PerfilGamer));

        Secao(pg, "Sua configuração");
        AddAcao(pg, "Exportar configuração atual…", "Salva em um arquivo .json a lista de otimizações aplicadas por este programa.", ExportarConfig);
        AddAcao(pg, "Importar configuração…", "Aplica neste PC as otimizações listadas em um arquivo exportado antes. Ótimo para padronizar vários computadores.", ImportarConfig);
    }

    private Task AplicarPerfil(string nome, string[] ids)
    {
        var set = new HashSet<string>(ids);
        var itens = opcoes.Where(o => set.Contains(o.Id)).ToList();
        return ExecutarConjunto("Aplicar o " + nome, itens, true,
            $"{itens.Count} otimizações serão consideradas. O que já estiver ativo é ignorado.\n\nSerá criado um Ponto de Restauração antes.");
    }

    private Task ExportarConfig()
    {
        List<string> ids;
        lock (gate) { ids = aplicados.Where(id => opcoes.Any(o => o.Id == id)).OrderBy(x => x).ToList(); }

        using (var dlg = new SaveFileDialog { Filter = "Configuração MaisterPatch (*.json)|*.json", FileName = "MaisterPatch-config.json", Title = "Exportar configuração" })
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return Task.CompletedTask;
            var obj = new
            {
                programa = "MaisterPatch",
                versao = Application.ProductVersion.Split('+')[0],
                data = DateTime.Now.ToString("s"),
                aplicados = ids
            };
            File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            lbl.Text = $"Configuração exportada ({ids.Count} itens): {dlg.FileName}";
        }
        return Task.CompletedTask;
    }

    private async Task ImportarConfig()
    {
        List<string> ids;
        using (var dlg = new OpenFileDialog { Filter = "Configuração MaisterPatch (*.json)|*.json", Title = "Importar configuração" })
        {
            if (dlg.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                using (var doc = JsonDocument.Parse(File.ReadAllText(dlg.FileName)))
                {
                    ids = doc.RootElement.GetProperty("aplicados").EnumerateArray()
                        .Select(x => x.GetString() ?? "").Where(x => x != "").ToList();
                }
            }
            catch
            {
                Msg("O arquivo selecionado não é uma configuração válida do MaisterPatch.", "Importar", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
        }

        var itens = opcoes.Where(o => ids.Contains(o.Id)).ToList();
        int risco = itens.Count(o => riscoIds.Contains(o.Id));
        string aviso = $"{itens.Count} otimização(ões) do arquivo serão aplicadas." +
                       (risco > 0 ? $"\n\nATENÇÃO: {risco} delas são itens de risco ou opcionais e NÃO pedirão confirmação individual." : "") +
                       "\n\nSerá criado um Ponto de Restauração antes.";
        await ExecutarConjunto("Importar configuração", itens, true, aviso);
    }

    // ======================================================================
    //  NOVA GUIA: PRIVACIDADE
    // ======================================================================
    private const string CdmPath = @"HKCU\Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";

    private static readonly string[] CdmNomes =
    {
        "SubscribedContent-338388Enabled", "SubscribedContent-338389Enabled", "SubscribedContent-338387Enabled",
        "SubscribedContent-338393Enabled", "SubscribedContent-353694Enabled", "SubscribedContent-353696Enabled",
        "SubscribedContent-310093Enabled", "SystemPaneSuggestionsEnabled", "SoftLandingEnabled",
        "RotatingLockScreenEnabled", "RotatingLockScreenOverlayEnabled", "ContentDeliveryAllowed",
        "OemPreInstalledAppsEnabled", "PreInstalledAppsEnabled", "SilentInstalledAppsEnabled"
    };

    private static readonly string[] TarefasTelemetria =
    {
        @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
        @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
        @"\Microsoft\Windows\Application Experience\StartupAppTask",
        @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
        @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
        @"\Microsoft\Windows\Autochk\Proxy",
        @"\Microsoft\Windows\DiskDiagnostic\Microsoft-Windows-DiskDiagnosticDataCollector"
    };

    private void TarefasDesativar(string id)
    {
        foreach (var t in TarefasTelemetria)
        {
            string saida = Exec("schtasks.exe", $"/Query /TN \"{t}\" /FO CSV /NH");
            if (string.IsNullOrWhiteSpace(saida)) continue;                    // tarefa não existe nesta versão do Windows
            if (saida.Contains("Disabled", StringComparison.OrdinalIgnoreCase) ||
                saida.Contains("Desabilitado", StringComparison.OrdinalIgnoreCase) ||
                saida.Contains("Desativado", StringComparison.OrdinalIgnoreCase)) continue;   // já estava desativada
            NotaSetSeAusente(id, t, "1");                                      // guarda para reativar depois
            Cmd($"schtasks /Change /TN \"{t}\" /Disable");
        }
    }

    private void TarefasReativar(string id)
    {
        List<BackupItem> itens;
        lock (gate) { itens = backups.Where(x => x.Id == id && x.Tipo == "nota").ToList(); }
        foreach (var it in itens) Cmd($"schtasks /Change /TN \"{it.Nome}\" /Enable");
        NotaRemove(id);
    }

    private void ConstruirPrivacidade(Pagina pg)
    {
        Secao(pg, "Anúncios e sugestões");

        AddO(pg, "ads", "Desativar sugestões e anúncios do Windows",
            () =>
            {
                foreach (var n in CdmNomes) RegSet("ads", CdmPath, n, 0);
                RegSet("ads", @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "ShowSyncProviderNotifications", 0);
            },
            () => RegRestore("ads"));

        AddO(pg, "advid", "Desativar o ID de publicidade",
            () => RegSet("advid", @"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0),
            () => RegRestore("advid"));

        AddO(pg, "consumer", "Impedir a instalação automática de apps sugeridos",
            () => RegSet("consumer", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
            () => RegRestore("consumer"));

        AddO(pg, "tailored", "Desativar experiências personalizadas com dados de diagnóstico",
            () => RegSet("tailored", @"HKCU\Software\Policies\Microsoft\Windows\CloudContent", "DisableTailoredExperiencesWithDiagnosticData", 1),
            () => RegRestore("tailored"));

        AddO(pg, "bingsearch", "Desativar a pesquisa na web (Bing) no Menu Iniciar",
            () => RegSet("bingsearch", @"HKCU\Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1),
            () => RegRestore("bingsearch"));

        AddO(pg, "feedback", "Desativar notificações de feedback do Windows",
            () => RegSet("feedback", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1),
            () => RegRestore("feedback"));

        Secao(pg, "Telemetria e coleta de dados");

        AddO(pg, "tarefas_telem", "Desativar tarefas agendadas de telemetria",
            () => TarefasDesativar("tarefas_telem"),
            () => TarefasReativar("tarefas_telem"));

        AddO(pg, "telem_min", "Reduzir a telemetria ao nível mínimo",
            () => RegSet("telem_min", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
            () => RegRestore("telem_min"));

        AddO(pg, "activity", "Desativar o histórico de atividades",
            () =>
            {
                RegSet("activity", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "EnableActivityFeed", 0);
                RegSet("activity", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0);
                RegSet("activity", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0);
            },
            () => RegRestore("activity"));

        Secao(pg, "Widgets e inteligência artificial");

        AddO(pg, "widgets", "Desativar Widgets e Notícias da barra de tarefas",
            () =>
            {
                RegSet("widgets", @"HKLM\SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", 0);
                RegSet("widgets", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Feeds", "EnableFeeds", 0);
            },
            () => RegRestore("widgets"));

        AddO(pg, "recall", "Desativar o Recall e a análise de dados por IA",
            () =>
            {
                RegSet("recall", @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
                RegSet("recall", @"HKCU\Software\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1);
            },
            () => RegRestore("recall"));
    }

    // ======================================================================
    //  NOVA GUIA: LIMPEZA
    // ======================================================================
    private void ConstruirLimpeza(Pagina pg)
    {
        Secao(pg, "Limpeza rápida");

        AddO(pg, "dns_flush", "Limpar o cache DNS",
            () => Cmd("ipconfig /flushdns"));

        AddO(pg, "winupd_cache", "Limpar o cache de download do Windows Update",
            () =>
            {
                Cmd("net stop wuauserv");
                Cmd("net stop bits");
                Ps(@"Remove-Item 'C:\Windows\SoftwareDistribution\Download\*' -Recurse -Force -ErrorAction SilentlyContinue");
                Cmd("net start bits");
                Cmd("net start wuauserv");
            });

        AddO(pg, "lixeira", "Esvaziar a Lixeira de todas as unidades",
            () => Ps("Clear-RecycleBin -Force -ErrorAction SilentlyContinue"),
            null, false, "Isso apaga definitivamente tudo que está na Lixeira.\n\nDeseja continuar?");

        Secao(pg, "Limpeza profunda (pode demorar)");

        AddO(pg, "cleanmgr", "Executar a Limpeza de Disco com categorias seguras",
            () =>
            {
                try
                {
                    using (var vc = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\VolumeCaches", true))
                    {
                        if (vc != null)
                        {
                            foreach (var nome in vc.GetSubKeyNames())
                            {
                                // Preserva Downloads, Lixeira, instalações anteriores e arquivos de redefinição
                                if (nome.Contains("Download", StringComparison.OrdinalIgnoreCase) ||
                                    nome.Contains("Previous", StringComparison.OrdinalIgnoreCase) ||
                                    nome.Contains("ESD", StringComparison.OrdinalIgnoreCase) ||
                                    nome.Contains("Recycle", StringComparison.OrdinalIgnoreCase)) continue;
                                try
                                {
                                    using (var k = vc.OpenSubKey(nome, true)) { k?.SetValue("StateFlags0099", 2, RegistryValueKind.DWord); }
                                }
                                catch { }
                            }
                        }
                    }
                }
                catch { }
                Cmd("cleanmgr /sagerun:99");
            },
            null, false);

        AddO(pg, "dism_clean", "Limpar componentes antigos do Windows (WinSxS)",
            () => Cmd("dism /online /Cleanup-Image /StartComponentCleanup"),
            null, false);

        AddO(pg, "reserved", "Desativar o Armazenamento Reservado",
            () => Cmd("dism /Online /Set-ReservedStorageState /State:Disabled"),
            () => Cmd("dism /Online /Set-ReservedStorageState /State:Enabled"),
            false);

        AddO(pg, "winold", "Remover a pasta Windows.old",
            () =>
            {
                if (!Directory.Exists(@"C:\Windows.old"))
                {
                    Msg("A pasta Windows.old não foi encontrada neste PC.", "Windows.old", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                string resp = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pt" ? "S" : "Y";
                Cmd($"takeown /F C:\\Windows.old /R /A /D {resp} >nul 2>&1");
                Cmd("icacls C:\\Windows.old /grant *S-1-5-32-544:F /T /C /Q >nul 2>&1");
                Cmd("rd /s /q C:\\Windows.old");
            },
            null, false,
            "Isso apaga a pasta Windows.old (instalação anterior do Windows).\n\n" +
            "• Depois disso NÃO é possível voltar à versão anterior do Windows.\n" +
            "• Pode liberar de 10 a 30 GB.\n\nDeseja continuar?",
            CorAmarelo);
    }

    // ======================================================================
    //  EXTRAS NAS GUIAS AVANÇADO E GAMES
    // ======================================================================
    private const string MmcssPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";

    private static List<string> CaminhosMsiGpu()
    {
        var r = new List<string>();
        try
        {
            using (var pci = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Enum\PCI"))
            {
                if (pci == null) return r;
                foreach (var dev in pci.GetSubKeyNames())
                {
                    using (var kd = pci.OpenSubKey(dev))
                    {
                        if (kd == null) continue;
                        foreach (var inst in kd.GetSubKeyNames())
                        {
                            using (var ki = kd.OpenSubKey(inst))
                            {
                                if (ki == null) continue;
                                string cls = ki.GetValue("Class")?.ToString() ?? "";
                                if (!cls.Equals("Display", StringComparison.OrdinalIgnoreCase)) continue;
                                r.Add(@"HKLM\SYSTEM\CurrentControlSet\Enum\PCI\" + dev + "\\" + inst +
                                      @"\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties");
                            }
                        }
                    }
                }
            }
        }
        catch { }
        return r;
    }

    private void ConstruirExtrasAvancado(Pagina pg)
    {
        AddO(pg, "faststart", "Desativar o Início Rápido do Windows",
            () => RegSet("faststart", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Power", "HiberbootEnabled", 0),
            () => RegRestore("faststart"),
            false);
    }

    private void ConstruirExtrasGames(Pagina pg)
    {
        AddO(pg, "gamemode", "Ativar o Modo de Jogo do Windows",
            () =>
            {
                RegSet("gamemode", @"HKCU\Software\Microsoft\GameBar", "AllowAutoGameMode", 1);
                RegSet("gamemode", @"HKCU\Software\Microsoft\GameBar", "AutoGameModeEnabled", 1);
            },
            () => RegRestore("gamemode"));

        AddO(pg, "mmcss", "Priorizar rede e multimídia para jogos",
            () =>
            {
                RegSet("mmcss", MmcssPath, "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF));
                RegSet("mmcss", MmcssPath, "SystemResponsiveness", 10);
                RegSet("mmcss", MmcssPath + @"\Tasks\Games", "GPU Priority", 8);
                RegSet("mmcss", MmcssPath + @"\Tasks\Games", "Priority", 6);
            },
            () => RegRestore("mmcss"));

        AddO(pg, "tcp", "Ajustar parâmetros TCP (autotuning, RSS e ECN)",
            () =>
            {
                Cmd("netsh int tcp set global autotuninglevel=normal");
                Cmd("netsh int tcp set global rss=enabled");
                Cmd("netsh int tcp set global ecncapability=disabled");
            },
            () => Cmd("netsh int tcp set global ecncapability=default"),
            false);

        AddO(pg, "hags", "Ativar o agendamento de GPU acelerado por hardware (HAGS)",
            () => RegSet("hags", @"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2),
            () => RegRestore("hags"),
            false,
            "O HAGS exige uma GPU e um driver compatíveis (Nvidia GTX 1000 ou mais nova, AMD RX 5000 ou mais nova) e reiniciar o PC.\n\n" +
            "Em alguns drivers pode causar instabilidade. Dá para desfazer depois.\n\nDeseja continuar?");

        AddO(pg, "timer", "Ajustar o temporizador do sistema (tick dinâmico)",
            () =>
            {
                Cmd("bcdedit /set disabledynamictick yes");
                Cmd("bcdedit /deletevalue useplatformclock");
                RegSet("timer", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "GlobalTimerResolutionRequests", 1);
            },
            () =>
            {
                Cmd("bcdedit /deletevalue disabledynamictick");
                RegRestore("timer");
            },
            false,
            "Este ajuste altera a configuração de inicialização (BCD) e o temporizador do sistema.\n\n" +
            "• O efeito varia de PC para PC; em alguns aumenta o consumo de energia.\n• Requer reiniciar.\n• Dá para desfazer pelo próprio programa.\n\nDeseja continuar?");

        AddO(pg, "msi", "Ativar interrupções MSI na placa de vídeo",
            () =>
            {
                foreach (var caminho in CaminhosMsiGpu()) RegSet("msi", caminho, "MSISupported", 1);
            },
            () => RegRestore("msi"),
            false,
            "Isso ativa o modo MSI nas placas de vídeo detectadas. Em drivers que não suportam, pode causar tela preta ou travamentos.\n\n" +
            "• Requer reiniciar.\n• Se algo der errado, use Desfazer ou o Modo Seguro.\n\nDeseja continuar?");
    }
}
