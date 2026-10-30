using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Timer = System.Threading.Timer;
using AppTunnel.Interop;
using AppTunnel.Modelos;
using AppTunnel.Servicos;

namespace AppTunnel.Motor;

internal sealed class MotorProxy : IDisposable
{
    // FIN/RST de uma conexão fechada ainda podem estar em trânsito quando o
    // evento CLOSE chega; a varredura só remove o mapeamento depois dessa
    // janela, para a CamadaRede continuar NATeando esses pacotes finais.
    private const long GracaFechamentoMs = 3000;

    // Depois que o último alvo sai a CamadaRede continua aberta por este tempo: o SO
    // fecha os sockets do processo morto e os FIN/RST finais ainda precisam do NAT.
    private const long GracaCamadaRedeMs = 5000;
    private const long EsperaReaberturaMs = 5000;

    private readonly ConcurrentDictionary<uint, Instancia> _instancias = new();
    private readonly ConcurrentDictionary<ushort, Conexao> _conexoes = new();

    private readonly RelaySocks5 _relay;
    private readonly CamadaSocket _camadaSocket;
    private readonly CamadaRede _camadaRede;
    private readonly Telemetria _telemetria;
    private readonly Timer _varredura;
    private readonly object _travaVarredura = new();

    private int _lancamentosEmCurso;
    private long _semAlvoDesde;
    private long _proximaTentativa;

    public MotorProxy(Telemetria telemetria)
    {
        _telemetria = telemetria;

        _relay = new RelaySocks5(_instancias, _conexoes, _telemetria);
        _relay.Iniciar();

        // Nenhum handle WinDivert abre aqui. O da CamadaSocket só abre quando houver PID
        // alvo — ver AtualizarFiltro em Lancar/Encerrar — e o da CamadaRede, que retém o
        // TCP de saída da máquina inteira, só enquanto há alvo (SincronizarCamadas).
        _camadaSocket = new CamadaSocket(_instancias, _conexoes, _telemetria);
        _camadaRede = new CamadaRede(_instancias, _conexoes, _telemetria, _relay.Porta);

        _varredura = new Timer(_ => Varrer(), null, 1000, 1000);
    }

    public IEnumerable<Instancia> Instancias => _instancias.Values;
    public IEnumerable<Conexao> Conexoes => _conexoes.Values;

    // CREATE_SUSPENDED -> registra vínculo -> ResumeThread. Nenhum pacote do
    // processo pode preceder o registro em _instancias (invariante 1).
    public Instancia Lancar(string caminhoExe, string argumentos, string diretorio, string nome, IReadOnlyList<ProxyCfg> proxies, int proxyInicial = 0, IReadOnlyList<FaixaIp>? faixasPassthrough = null)
    {
        if (proxies.Count == 0)
            throw new ArgumentException("Instância sem proxy configurado", nameof(proxies));

        // Enquanto este lançamento não termina, a varredura não pode achar que não há
        // alvo e fechar a CamadaRede que acabou de abrir.
        Interlocked.Increment(ref _lancamentosEmCurso);
        try
        {
            return LancarProcesso(caminhoExe, argumentos, diretorio, nome, proxies, proxyInicial, faixasPassthrough);
        }
        catch (Exception ex)
        {
            _telemetria.Registrar(NivelLog.Erro, $"Falha ao lançar '{nome}': {ex.Message}");
            throw;
        }
        finally
        {
            Interlocked.Decrement(ref _lancamentosEmCurso);
        }
    }

    private Instancia LancarProcesso(string caminhoExe, string argumentos, string diretorio, string nome, IReadOnlyList<ProxyCfg> proxies, int proxyInicial, IReadOnlyList<FaixaIp>? faixasPassthrough)
    {
        // Abre antes de o processo nascer, para o primeiro SYN já encontrar o NAT pronto.
        // Se não abrir, o alvo não é lançado: sem NAT ele sairia direto, sem proxy.
        _camadaRede.Iniciar();

        var startupInfo = new StartupInfo { cb = Marshal.SizeOf<StartupInfo>() };
        var linhaComando = string.IsNullOrEmpty(argumentos)
            ? $"\"{caminhoExe}\""
            : $"\"{caminhoExe}\" {argumentos}";

        if (!Kernel32.CreateProcess(null, linhaComando, IntPtr.Zero, IntPtr.Zero, false,
                Kernel32.CREATE_SUSPENDED, IntPtr.Zero, diretorio, ref startupInfo, out var pi))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcess falhou");
        }

        var instancia = new Instancia
        {
            Pid = (uint)pi.dwProcessId,
            Nome = nome,
            HandleProcesso = pi.hProcess,
            Proxies = proxies,
            Indice = proxyInicial,
            FaixasPassthrough = faixasPassthrough ?? Array.Empty<FaixaIp>(),
        };

        _instancias[instancia.Pid] = instancia;
        try
        {
            _camadaSocket.AtualizarFiltro(); // inclui o novo PID antes do processo poder rodar
        }
        catch
        {
            // Sem a CamadaSocket o processo rodaria sem mapeamento: não o deixa
            // suspenso para sempre nem o solta sem proxy.
            _instancias.TryRemove(instancia.Pid, out _);
            Kernel32.TerminateProcess(pi.hProcess, 0);
            Kernel32.CloseHandle(pi.hProcess);
            Kernel32.CloseHandle(pi.hThread);
            throw;
        }

        Kernel32.ResumeThread(pi.hThread);
        Kernel32.CloseHandle(pi.hThread);

        return instancia;
    }

    public void Encerrar(uint pid)
    {
        if (_instancias.TryRemove(pid, out var instancia))
        {
            instancia.Viva = false;
            Kernel32.TerminateProcess(instancia.HandleProcesso, 0);
            Kernel32.CloseHandle(instancia.HandleProcesso);

            // As conexões do processo morto entram na janela de graça normal: o SO manda
            // FIN/RST ao fechar os sockets e isso ainda precisa do NAT; depois a varredura
            // as remove (o filtro novo da CamadaSocket já não traz o CLOSE delas).
            var agora = Environment.TickCount64;
            foreach (var conexao in _conexoes.Values)
            {
                if (conexao.Pid != pid || conexao.Estado == "fechada") continue;
                conexao.Estado = "fechada";
                conexao.Marca = agora;
            }

            try
            {
                _camadaSocket.AtualizarFiltro(); // tira o PID do filtro — evita pegar reuso de PID por outro processo
            }
            catch
            {
                // falha já registrada na Telemetria; o filtro antigo segue valendo, só com um PID a mais
            }
            _telemetria.Registrar(NivelLog.Info, $"Instância '{instancia.Nome}' (PID={pid}) encerrada");
        }
    }

    private void Varrer()
    {
        // O Timer pode disparar de novo antes de esta rodada acabar (Parar espera threads).
        if (!Monitor.TryEnter(_travaVarredura)) return;
        try
        {
            var agora = Environment.TickCount64;
            foreach (var (porta, conexao) in _conexoes)
            {
                if (conexao.Estado == "fechada" && agora - conexao.Marca > GracaFechamentoMs)
                    _conexoes.TryRemove(porta, out _);
            }

            // Invariante 4: só avança o proxy quando a instância não tem conexão
            // ativa — nunca troca de IP no meio de uma sessão (char/map server).
            foreach (var instancia in _instancias.Values)
            {
                if (instancia.PendenteFailover && instancia.ConexoesAtivas == 0)
                {
                    instancia.Indice = (instancia.Indice + 1) % instancia.Proxies.Count;
                    instancia.PendenteFailover = false;
                    _telemetria.Registrar(NivelLog.Aviso,
                        $"Instância '{instancia.Nome}' (PID={instancia.Pid}) trocou de proxy: {instancia.ProxyAtual.Host}:{instancia.ProxyAtual.Porta}");
                }
            }

            SincronizarCamadas(agora);
        }
        catch (Exception ex)
        {
            // Exceção solta num callback de Timer derruba o processo inteiro.
            _telemetria.Registrar(NivelLog.Erro, $"Varredura do motor falhou: {ex.Message}");
        }
        finally
        {
            Monitor.Exit(_travaVarredura);
        }
    }

    // A CamadaRede retém o TCP de saída da máquina inteira (ver o cabeçalho dela), então só
    // fica aberta enquanto há alvo: com o AppTunnel aberto e ocioso a rede nem é tocada.
    // Lancar abre; aqui ela fecha depois da graça sem alvos, e reabre se uma das camadas se
    // desativou sozinha (driver, erro de leitura) com alvo ainda vivo.
    private void SincronizarCamadas(long agora)
    {
        var emUso = !_instancias.IsEmpty || Volatile.Read(ref _lancamentosEmCurso) > 0;

        if (!emUso)
        {
            if (_semAlvoDesde == 0)
                _semAlvoDesde = agora;
            else if (agora - _semAlvoDesde > GracaCamadaRedeMs)
                _camadaRede.Parar();
            return;
        }

        _semAlvoDesde = 0;
        if (agora < _proximaTentativa) return;

        try
        {
            if (!_camadaRede.Ativa)
                _camadaRede.Iniciar();
            if (!_instancias.IsEmpty && !_camadaSocket.Ativa)
                _camadaSocket.AtualizarFiltro();
        }
        catch (Exception ex)
        {
            _proximaTentativa = agora + EsperaReaberturaMs;
            _telemetria.Registrar(NivelLog.Erro, $"Não consegui reabrir as camadas do motor (nova tentativa em {EsperaReaberturaMs / 1000}s): {ex.Message}");
        }
    }

    public void Dispose()
    {
        _varredura.Dispose();
        _camadaRede.Parar(); // primeiro: devolve o TCP da máquina antes de qualquer outra coisa poder demorar
        _relay.Parar();
        _camadaSocket.Parar();

        foreach (var instancia in _instancias.Values)
        {
            Kernel32.TerminateProcess(instancia.HandleProcesso, 0);
            Kernel32.CloseHandle(instancia.HandleProcesso);
        }
    }
}
