MaisterPatch

Otimizador para Windows 10 e 11 reúne ajustes de desempenho, privacidade, limpeza e otimização para jogos em um só lugar, e todo ajuste aplicado pode ser desfeito.

Aviso: o programa altera configurações do sistema (registro, serviços e tarefas agendadas). Use por sua conta e risco. Teste primeiro em uma máquina virtual e mantenha um ponto de restauração.

Recursos
Ligar e desligar cada otimização, com backup do valor original para desfazer.
Estado real do sistema: mostra os selos JÁ ATIVO e DIVERGENTE quando algo foi alterado fora do programa.
Busca global (Ctrl+F) em todas as guias.
Perfis prontos (Mínimo, Escritório e Gamer), com exportação e importação da configuração em .json.
Aplicar esta guia: aplica só os itens seguros da guia atual.
Ponto de Restauração criado automaticamente antes de aplicar em lote.
Layout responsivo: a janela pode ser redimensionada e maximizada, e o conteúdo se reorganiza em colunas.
Guias
Guia	O que faz
Básico	Ajustes rápidos e seguros (energia, efeitos visuais, temporários)
Serviços	Desativa serviços desnecessários (telemetria, Fax, Xbox, Spooler etc.)
Privacidade	Anúncios, telemetria, histórico de atividades, Widgets e Recall
Limpeza	Windows Update, Windows.old, WinSxS, Lixeira e Limpeza de Disco
Avançado	Ajustes que pedem mais atenção
Games	Rede, latência, Modo de Jogo, HAGS e prioridade para jogos
Terceiros	Atualizadores e programas de terceiros
Inicialização	Liga e desliga programas que iniciam com o Windows
Perfis	Conjuntos prontos e exportar/importar configuração
Arriscados	Itens que pedem confirmação e ficam fora do "Aplicar tudo"
QualityInfo	Ferramentas de diagnóstico e reparo
Monitoramento	Hardware em tempo real e contador de FPS
Monitoramento e contador de FPS
Mostra processador, memória RAM, vídeo (GPU), rede e uso de disco.
Identifica se cada disco é HDD, SSD ou NVMe.
Contador de FPS sobre o jogo, com FPS, 1% low e tempo de quadro.
Liga e desliga pelo botão na guia ou por um atalho global configurável (padrão: Ctrl + Alt + F).

Limitações do FPS: detecta jogos em DirectX 9, 11 e 12. Jogos em Vulkan ou OpenGL não são detectados. Em tela cheia exclusiva o overlay pode não aparecer.

Requisitos
Windows 10 ou 11 (64 bits).
Execução como administrador (o programa já solicita).
Para compilar: Visual Studio 2026 com a carga de trabalho de desktop .NET e o .NET 10 SDK.
Como compilar
Clone o repositório.
Abra MaisterPatch.slnx no Visual Studio.
Restaure os pacotes NuGet (automático ao compilar).
Compile em Release e execute MaisterPatch.exe.

O único pacote externo é o Microsoft.Diagnostics.Tracing.TraceEvent, usado apenas pelo contador de FPS.

Estrutura
MaisterPatch/
├── Form1.cs            # lógica principal e definição dos tweaks
├── Form1.Extras.cs     # busca, perfis, inicialização, privacidade e limpeza
├── Form1.Monitor.cs    # guia Monitoramento, FPS e atalho
├── UI/
│   ├── Theme.cs        # cores, fontes e ícones
│   ├── Controls.cs     # controles visuais próprios
│   ├── SysMonitor.cs   # leitura de CPU, RAM, GPU, rede e discos
│   ├── Fps.cs          # captura de FPS e overlay
│   └── HotkeyDialog.cs # janela para definir o atalho
├── app.manifest        # exige administrador
└── MaisterPatch.csproj
Como funciona o "desfazer"

Antes de alterar um valor, o programa guarda o original. Ao desligar a chave, o valor volta ao que era. Os dados ficam na pasta de dados do programa, junto com as configurações (atalho e posição do overlay).

Licença

Até o presente momento, o software segue sendo freeware.

Autor

Eduardo Maister
