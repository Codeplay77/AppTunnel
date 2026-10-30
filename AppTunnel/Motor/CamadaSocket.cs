using System.Collections.Concurrent;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using AppTunnel.Interop;
using AppTunnel.Modelos;
using AppTunnel.Servicos;

namespace AppTunnel.Motor;

// Filtro sempre restrito por processId — sem PID no filtro, a camada SOCKET
// retém bind/connect/close de todo processo do sistema até a nossa thread
// consumir, travando a rede da máquina inteira. Flags SNIFF | RECV_ONLY:
// RECV_ONLY é obrigatória nessa camada; sem SNIFF a operação capturada fica
// retida sem forma de liberar (RECV_ONLY desativa WinDivertSend).
internal sealed class CamadaSocket
{
    private const long IntervaloHeartbeatMs = 5000;
    private const int FalhasSeguidasMaximo = 50;
    private const int ErroHandleInvalido = 6;   // ERROR_INVALID_HANDLE
    private const int ErroSemDados = 232;       // ERROR_NO_DATA: handle em shutdown e fila vazia

    private readonly ConcurrentDictionary<uint, Instancia> _instancias;
    private readonly ConcurrentDictionary<ushort, Conexao> _conexoes;
    private readonly Telemetria _telemetria;
    private readonly object _trava = new();

    private Leitor? _leitor;

    public CamadaSocket(ConcurrentDictionary<uint, Instancia> instancias, ConcurrentDictionary<ushort, Conexao> conexoes, Telemetria telemetria)
    {
        _instancias = instancias;
        _conexoes = conexoes;
        _telemetria = telemetria;
        // Sem handle aqui: sem PID alvo ainda não há o que filtrar.
    }

    public bool Ativa => _leitor is { Executando: true };

    // Reabre o handle com o filtro restrito aos PIDs atuais de _instancias.
    // Chamar depois de registrar uma nova Instancia (antes do ResumeThread)
    // e depois de remover uma em Encerrar, para não deixar uma porta
    // reciclada presa a um filtro antigo.
    //
    // O handle novo abre ANTES de o antigo fechar. Fechando primeiro, os CONNECT/CLOSE
    // das outras instâncias que caíssem no intervalo (lançar o cliente 2 enquanto o
    // cliente 1 está conectando) se perderiam e a conexão sairia sem mapeamento. Na
    // sobreposição o mesmo evento chega aos dois handles; Processar descarta o repetido.
    public void AtualizarFiltro()
    {
        lock (_trava)
        {
            var pids = _instancias.Keys.ToArray();
            Leitor? novo = null;

            if (pids.Length > 0)
            {
                var condicaoPid = string.Join(" or ", pids.Select(p => $"processId == {p}"));
                var filtro = $"({condicaoPid}) and (event == CONNECT or event == CLOSE)";

                var handle = WinDivert.WinDivertOpen(filtro, CamadaWinDivert.Socket, 0, FlagWinDivert.Sniff | FlagWinDivert.RecvOnly);
                if (handle == new IntPtr(-1))
                {
                    var erro = Marshal.GetLastWin32Error();
                    _telemetria.Registrar(NivelLog.Erro, $"CamadaSocket: WinDivertOpen falhou, Win32Error={erro}");
                    throw new Win32Exception(erro, $"WinDivertOpen (SOCKET) falhou, Win32Error={erro}: {new Win32Exception(erro).Message}");
                }
                _telemetria.Registrar(NivelLog.Info, $"CamadaSocket: filtro atualizado, {pids.Length} PID(s) alvo");

                novo = new Leitor(this, handle);
            }

            var anterior = _leitor;
            _leitor = novo;
            anterior?.Parar();
        }
    }

    // Trata um evento SOCKET. Retorna true se era de um PID alvo.
    internal bool Processar(byte[] endereco)
    {
        var pid = WinDivertAddress.ProcessId(endereco);
        if (!_instancias.TryGetValue(pid, out var instancia) || !instancia.Viva)
            return false;

        var portaLocal = WinDivertAddress.PortaLocal(endereco);
        var endpoint = WinDivertAddress.EndpointId(endereco);

        if (WinDivertAddress.Evento(endereco) == EventoWinDivert.SocketClose)
        {
            // Mapeamento não é removido aqui: FIN/RST ainda podem chegar
            // na CamadaRede para essa porta. MotorProxy.Varrer remove
            // depois de uma janela de graça. O CLOSE só vale para o socket que criou
            // a entrada — com a porta reaproveitada, o CLOSE atrasado do socket
            // antigo não pode fechar a conexão nova.
            if (_conexoes.TryGetValue(portaLocal, out var fechada) && fechada.Pid == pid && MesmoSocket(fechada, endpoint))
            {
                fechada.Estado = "fechada";
                fechada.Marca = Environment.TickCount64;
            }
            return true;
        }

        // CONNECT de TCP/IPv4. A CamadaRede preenche IpDestino/PortaDestino a partir do
        // próprio pacote SYN; o RemoteAddr do evento (IPv4-mapeado, índice 0 — ver
        // WinDivertAddress) só entra aqui para reconhecer conexão local e para o log.
        if (WinDivertAddress.Evento(endereco) == EventoWinDivert.SocketConnect &&
            WinDivertAddress.Protocolo(endereco) == 6 && !WinDivertAddress.IPv6(endereco))
        {
            // Mesmo socket de novo (dois handles durante a troca de filtro): mantém a
            // entrada, senão o IpDestino já aprendido voltaria a zero no meio da conexão.
            if (_conexoes.TryGetValue(portaLocal, out var atual) && atual.Pid == pid &&
                endpoint != 0 && atual.EndpointId == endpoint && atual.Estado != "fechada")
                return true;

            var remoto = WinDivertAddress.EnderecoRemotoV4(endereco);
            var portaRemota = WinDivertAddress.PortaRemota(endereco);

            // Só rótulo: quem decide se o pacote é redirecionado é o destino do SYN
            // (CamadaRede) — a flag Loopback não pode mandar uma conexão remota pro lado
            // "sem proxy". Conexão local (127.x, ou o próprio IP) nunca chega ao relay: o
            // filtro da CamadaRede não captura loopback.
            var local = (remoto != 0 && EnderecoIp.EhLocal(remoto)) || WinDivertAddress.Loopback(endereco);

            _conexoes[portaLocal] = new Conexao
            {
                Pid = pid,
                PortaLocal = portaLocal,
                EndpointId = endpoint,
                Estado = local ? "local" : "novo",
            };

            _telemetria.Registrar(NivelLog.Info,
                $"CamadaSocket: CONNECT PID={pid} portaLocal={portaLocal}" +
                (remoto != 0 ? $" destino={EnderecoIp.Formatar(remoto)}:{portaRemota}" : "") +
                (local ? " — conexão local do app, não passa pelo proxy" : ""));
        }

        return true;
    }

    private static bool MesmoSocket(Conexao conexao, ulong endpoint) =>
        conexao.EndpointId == 0 || endpoint == 0 || conexao.EndpointId == endpoint;

    public void Parar()
    {
        lock (_trava)
        {
            var leitor = _leitor;
            _leitor = null;
            leitor?.Parar();
        }
    }

    // Um handle + a thread que o lê. Cada abertura tem a sua flag de parada: durante a
    // troca de filtro há dois leitores vivos ao mesmo tempo.
    private sealed class Leitor
    {
        private readonly CamadaSocket _dono;
        private readonly IntPtr _handle;
        private readonly Thread _thread;
        private volatile bool _executando = true;

        public Leitor(CamadaSocket dono, IntPtr handle)
        {
            _dono = dono;
            _handle = handle;
            // Acima do normal: o mapeamento precisa estar no dicionário antes de o SYN
            // da conexão ser processado pela CamadaRede.
            _thread = new Thread(Loop) { IsBackground = true, Name = "CamadaSocket", Priority = ThreadPriority.AboveNormal };
            _thread.Start();
        }

        public bool Executando => _executando;

        public void Parar()
        {
            _executando = false;
            WinDivert.WinDivertShutdown(_handle, ComoWinDivertShutdown.Recv);
            if (!_thread.Join(3000))
                _dono._telemetria.Registrar(NivelLog.Aviso, "CamadaSocket: o laço de eventos não terminou em 3s; fechando o handle mesmo assim");
            WinDivert.WinDivertClose(_handle);
        }

        private void Loop()
        {
            var endereco = new byte[WinDivertAddress.Tamanho];

            long eventos = 0, doAlvo = 0, falhasRecv = 0;
            var ultimoHeartbeat = Environment.TickCount64;
            var ultimoErroLogado = 0;
            var falhasSeguidas = 0;

            while (_executando)
            {
                // Camada SOCKET não carrega pacote/dado.
                if (!WinDivert.WinDivertRecv(_handle, null, 0, out _, endereco))
                {
                    if (!_executando) break;

                    falhasRecv++;
                    var erro = Marshal.GetLastWin32Error();

                    // Handle morto: tentar de novo só giraria a CPU. Para de ler; o MotorProxy
                    // reabre o filtro se ainda houver alvo.
                    if (erro == ErroHandleInvalido || erro == ErroSemDados || ++falhasSeguidas >= FalhasSeguidasMaximo)
                    {
                        _dono._telemetria.Registrar(NivelLog.Erro, $"CamadaSocket: WinDivertRecv falhou sem recuperação, Win32Error={erro} — leitor desativado");
                        _executando = false;
                        break;
                    }

                    if (erro != ultimoErroLogado)
                    {
                        _dono._telemetria.Registrar(NivelLog.Aviso, $"CamadaSocket: WinDivertRecv falhou, Win32Error={erro}");
                        ultimoErroLogado = erro;
                    }
                    Thread.Sleep(10);
                    continue;
                }
                falhasSeguidas = 0;
                ultimoErroLogado = 0;
                eventos++;

                try
                {
                    if (_dono.Processar(endereco)) doAlvo++;
                }
                catch (Exception ex)
                {
                    _dono._telemetria.Registrar(NivelLog.Erro, $"CamadaSocket: exceção processando evento: {ex.Message}");
                }

                var agora = Environment.TickCount64;
                if (agora - ultimoHeartbeat > IntervaloHeartbeatMs)
                {
                    _dono._telemetria.Registrar(NivelLog.Info,
                        $"CamadaSocket: {eventos} eventos, {doAlvo} de PID alvo, {falhasRecv} falhas recv (últimos {IntervaloHeartbeatMs / 1000}s)");
                    eventos = doAlvo = falhasRecv = 0;
                    ultimoHeartbeat = agora;
                }
            }
        }
    }
}
