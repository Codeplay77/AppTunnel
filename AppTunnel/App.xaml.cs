using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using WinForms = System.Windows.Forms;
using AppTunnel.Motor;
using AppTunnel.Modelos;
using AppTunnel.Servicos;
using AppTunnel.ViewModels;

namespace AppTunnel;

public partial class App : System.Windows.Application
{
    private MotorProxy? _motor;
    private Telemetria? _telemetria;
    private NotifyIcon? _notificacaoSilenciosa;
    private MainWindow? _janela;
    private bool _encerraSemInstancias;
    public static bool ModoSilencioso { get; private set; }
    public static int? PerfilSolicitadoId { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        ParseArgumentos(e.Args);

        // Só a primeira instância do AppTunnel.exe na sessão vira "hub" e abre
        // o MotorProxy (WinDivert só entrega cada pacote a um handle por
        // prioridade quando os filtros se sobrepõem — ver HubComunicacao). A
        // decisão em si (Mutex) é instantânea; só o repasse pelo pipe espera
        // o hub terminar de inicializar.
        if (!HubComunicacao.TornarSeHub())
        {
            HubComunicacao.TentarDelegar(PerfilSolicitadoId, mostrarJanela: !ModoSilencioso);
            Shutdown();
            return;
        }

        _encerraSemInstancias = ModoSilencioso;

        var telemetria = _telemetria = new Telemetria();
        RegistrarDiagnosticoInicial(telemetria);

        // Ancorado na pasta do próprio .exe (PastaApp), não no diretório de trabalho
        // do processo — esse muda dependendo de como o app é lançado (debugger da
        // IDE, atalho, clique duplo), e um caminho relativo faz o app ler/gravar
        // config em pastas diferentes conforme o lançamento, parecendo perder
        // perfis/proxies salvos. Também não é AppContext.BaseDirectory: no build
        // single-file ele é a pasta temporária de extração (ver PastaApp).
        var pastaConfig = PastaApp.Config;
        var caminhoProxies = Path.Combine(pastaConfig, "proxies.txt");
        var caminhoPerfis = Path.Combine(pastaConfig, "perfis.json");

        try
        {
            var origem = PastaApp.MigrarConfigAntiga();
            if (origem != null)
                telemetria.Registrar(NivelLog.Info,
                    $"Configuração trazida de '{origem}' para '{pastaConfig}' (cópia: a pasta antiga não foi alterada)");
        }
        catch (Exception ex)
        {
            telemetria.Registrar(NivelLog.Aviso, $"Não consegui trazer a configuração da pasta antiga: {ex.Message}");
        }

        Directory.CreateDirectory(pastaConfig);

        // proxies é uma List<ProxyCfg> única, compartilhada por referência entre
        // GerenciadorInstancias e ProxiesViewModel: quando a UI salva a lista
        // editada, muta essa mesma instância (Clear+AddRange) em vez de trocar
        // a referência — assim quem já a segurava (perfis apontam pra ela por
        // índice) enxerga a atualização sem precisar de evento nenhum.
        var proxies = RepositorioProxies.Carregar(caminhoProxies);
        var perfis = Perfis.Carregar(caminhoPerfis);

        try
        {
            _motor = new MotorProxy(telemetria);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(ex.Message, "AppTunnel não conseguiu iniciar", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        var gerenciador = new GerenciadorInstancias(_motor, proxies, telemetria);

        var vm = new MainViewModel(
            new InstanciasViewModel(_motor, gerenciador, perfis, proxies, caminhoPerfis),
            new ConexoesViewModel(_motor),
            new ProxiesViewModel(_motor, proxies, caminhoProxies, telemetria),
            new LogViewModel(telemetria));

        _janela = new MainWindow { DataContext = vm };

        HubComunicacao.IniciarServidor(
            aoLancar: id => Dispatcher.Invoke(() =>
            {
                if (!LancarPerfilPorId(id, perfis, gerenciador))
                    EncerrarSeOcioso();
            }),
            aoMostrar: () => Dispatcher.Invoke(MostrarJanela));

        if (PerfilSolicitadoId != null && !LancarPerfilPorId(PerfilSolicitadoId.Value, perfis, gerenciador) && EncerrarSeOcioso())
            return;

        if (!ModoSilencioso)
        {
            MostrarJanela();
            return;
        }

        _janela.ShowInTaskbar = false;
        _janela.WindowStartupLocation = WindowStartupLocation.Manual;
        _janela.Left = -32000;
        _janela.Top = -32000;
        _janela.Show();
        _janela.Hide();
        ExibirNotificacaoSilenciosa();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _motor?.Dispose();
        _notificacaoSilenciosa?.Dispose();
        _telemetria?.Dispose(); // por último: grava o que o Dispose do motor registrou
        base.OnExit(e);
    }

    // Primeiras linhas do log: com elas, quem lê sabe como o app foi lançado e em que rede.
    // Também liga o registro de exceção não tratada — sem isso um crash na partida some sem
    // deixar rastro, e com a CamadaRede aberta é justamente o que deixa a rede parada.
    private void RegistrarDiagnosticoInicial(Telemetria telemetria)
    {
        telemetria.Registrar(NivelLog.Info,
            $"AppTunnel iniciado: PID={Environment.ProcessId}, SO={Environment.OSVersion.Version}, " +
            $"silencioso={ModoSilencioso}, perfil={PerfilSolicitadoId?.ToString() ?? "-"}, log={telemetria.CaminhoArquivo}");

        if (Debugger.IsAttached)
            telemetria.Registrar(NivelLog.Aviso,
                "Depurador anexado: pausar o AppTunnel (breakpoint, Break All, exceção não tratada) com um alvo rodando " +
                "retém o TCP de saída da máquina inteira até a execução continuar.");

        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => $"{n.Name}={a.Address}"));
            telemetria.Registrar(NivelLog.Info, $"Interfaces IPv4 ativas: {string.Join(", ", interfaces)}");
        }
        catch (Exception ex)
        {
            telemetria.Registrar(NivelLog.Aviso, $"Não consegui listar as interfaces de rede: {ex.Message}");
        }

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            telemetria.Registrar(NivelLog.Erro, $"Exceção não tratada (encerrando={args.IsTerminating}): {args.ExceptionObject}");
            telemetria.Dispose(); // grava antes de o processo morrer
        };
        DispatcherUnhandledException += (_, args) =>
            telemetria.Registrar(NivelLog.Erro, $"Exceção não tratada na interface: {args.Exception}");
    }

    private static void ParseArgumentos(string[] args)
    {
        if (args.Any(a => a.Equals("-silent", StringComparison.OrdinalIgnoreCase) || a.Equals("/silent", StringComparison.OrdinalIgnoreCase)))
            ModoSilencioso = true;

        foreach (var arg in args)
        {
            if (arg.StartsWith("-profile=", StringComparison.OrdinalIgnoreCase) || arg.StartsWith("/profile=", StringComparison.OrdinalIgnoreCase))
            {
                var valor = arg[(arg.IndexOf('=') + 1)..].Trim();
                if (int.TryParse(valor, out var perfilId))
                    PerfilSolicitadoId = perfilId;
            }
        }
    }

    private void ExibirNotificacaoSilenciosa()
    {
        _notificacaoSilenciosa = new WinForms.NotifyIcon
        {
            Visible = true,
            Icon = ObterIconeFavicon(),
            Text = "AppTunnel"
        };

        _notificacaoSilenciosa.ShowBalloonTip(5000, "AppTunnel", "Execução silenciosa ativada.", WinForms.ToolTipIcon.Info);
        _notificacaoSilenciosa.Visible = false;
    }

    // false só quando o lançamento falhou (perfil inexistente não conta: não há o que lançar).
    private bool LancarPerfilPorId(int perfilId, IReadOnlyList<Perfil> perfis, GerenciadorInstancias gerenciador)
    {
        var perfil = perfis.FirstOrDefault(p => p.Id == perfilId);
        if (perfil == null) return true;

        try
        {
            var instancia = gerenciador.Lancar(perfil);
            MonitorarSaidaInstancia(instancia.Pid);
            return true;
        }
        catch (Exception ex)
        {
            // O detalhe já está na Telemetria. Os handles da WinDivert só abrem no lançamento,
            // então é aqui que aparece um driver bloqueado ou a máquina sem rede — e no modo
            // silencioso não há janela para mostrar isso de outro jeito.
            System.Windows.MessageBox.Show(
                $"Não consegui lançar '{perfil.Nome}':\n{ex.Message}",
                "AppTunnel", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            return false;
        }
    }

    // Modo silencioso, sem janela e sem nenhuma instância rodando: nada mantém o hub útil.
    private bool EncerrarSeOcioso()
    {
        if (!_encerraSemInstancias || _motor?.Instancias.Any() == true) return false;

        Shutdown(1);
        return true;
    }

    private void MonitorarSaidaInstancia(uint pid)
    {
        try
        {
            var processo = System.Diagnostics.Process.GetProcessById((int)pid);
            processo.EnableRaisingEvents = true;
            processo.Exited += (_, _) => Dispatcher.Invoke(() =>
            {
                _motor?.Encerrar(pid);
                if (_encerraSemInstancias && _motor?.Instancias.Any() != true)
                    Shutdown();
            });
        }
        catch
        {
            // processo pode já ter encerrado antes de conseguirmos monitorá-lo
        }
    }

    private void MostrarJanela()
    {
        if (_janela == null) return;

        _encerraSemInstancias = false;
        if (_janela.Left <= -10000)
        {
            var area = SystemParameters.WorkArea;
            _janela.WindowStartupLocation = WindowStartupLocation.Manual;
            _janela.Left = area.Left + (area.Width - _janela.Width) / 2;
            _janela.Top = area.Top + (area.Height - _janela.Height) / 2;
        }

        _janela.ShowInTaskbar = true;
        _janela.Show();
        if (_janela.WindowState == WindowState.Minimized)
            _janela.WindowState = WindowState.Normal;
        _janela.Activate();
    }

    internal static Icon ObterIconeFavicon()
    {
        try
        {
            var caminhoIcone = Path.Combine(AppContext.BaseDirectory, "favicon.ico");
            if (File.Exists(caminhoIcone))
                return new Icon(caminhoIcone);
        }
        catch { }

        return SystemIcons.Application;
    }
}
