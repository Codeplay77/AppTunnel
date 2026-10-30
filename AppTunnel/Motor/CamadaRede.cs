using System.Collections.Concurrent;
using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AppTunnel.Interop;
using AppTunnel.Modelos;
using AppTunnel.Servicos;

namespace AppTunnel.Motor;

// Reescreve endereço/porta direto nos bytes crus do header IP/TCP — nunca
// via WINDIVERT_ADDRESS, que só carrega IfIdx/SubIfIdx nesta camada.
// Redireciona pro IP real de saída da máquina, não pra 127.0.0.1: o strong
// host model do Windows rejeita pacote outbound reescrito pra loopback e
// reinjetado via WinDivertSend (ver PROJETO.md §9). RelaySocks5 escuta em
// IPAddress.Any por causa disso.
//
// Nesta camada não dá para filtrar por PID, então o handle casa o TCP de saída
// da máquina inteira, e todo pacote capturado fica retido até o laço devolvê-lo
// com WinDivertSend. Se o laço parar, a rede inteira para. Por isso:
//  - o handle só existe enquanto há instância alvo (MotorProxy.SincronizarCamadaRede);
//  - a thread de leitura começa a ler antes de qualquer outra coisa, e nada no laço
//    espera disco, lock ou rede (Telemetria é assíncrona);
//  - tráfego loopback fica fora do filtro: ele nunca pode ir a um proxy remoto, e a
//    própria documentação da WinDivert manda ignorá-lo (um depurador, ou qualquer
//    app falando com outro por localhost, travava junto com o laço).
internal sealed class CamadaRede
{
    // WINDIVERT_MTU_MAX = 40 + 0xFFFF, não 0xFFFF: com LSO/TSO ligado
    // (padrão na maioria das placas), pacotes de saída chegam na WinDivert
    // maiores que o MTU físico. Buffer pequeno demais trunca e descarta o
    // pacote sem reenviar — e o filtro casa TCP outbound de qualquer
    // processo da máquina, não só o nosso.
    private const int TamanhoMaximoPacote = 40 + 0xFFFF;
    private const long IntervaloHeartbeatMs = 5000;
    private const long IntervaloHeartbeatOciosoMs = 30000;
    private const long LimiteTravamentoMs = 3000;
    private const int FalhasSeguidasMaximo = 50;
    private const int ErroHandleInvalido = 6;   // ERROR_INVALID_HANDLE
    private const int ErroSemDados = 232;       // ERROR_NO_DATA: handle em shutdown e fila vazia

    private static readonly IntPtr HandleInvalido = new(-1);

    // Tudo que pertence a uma abertura do handle. Se uma thread antiga demorar a
    // sair, ela só enxerga a sessão dela — nunca o handle de uma abertura nova.
    private sealed class Sessao
    {
        public required IntPtr Handle { get; init; }
        public volatile bool Ativa = true;
        public Thread? Laco;
        public Thread? Vigia;

        // O valor do HANDLE pode ser reaproveitado por outro Open depois do Close — por isso
        // todo Shutdown/Close passa por aqui e nenhum acontece com o handle já fechado.
        private readonly object _travaHandle = new();
        private bool _handleAberto = true;

        public void DesligarRecv()
        {
            lock (_travaHandle)
            {
                if (_handleAberto) WinDivert.WinDivertShutdown(Handle, ComoWinDivertShutdown.Recv);
            }
        }

        public void FecharHandle()
        {
            lock (_travaHandle)
            {
                if (!_handleAberto) return;
                _handleAberto = false;
                WinDivert.WinDivertClose(Handle);
            }
        }
    }

    private readonly ConcurrentDictionary<uint, Instancia> _instancias;
    private readonly ConcurrentDictionary<ushort, Conexao> _conexoes;
    private readonly Telemetria _telemetria;
    private readonly ushort _portaRelay;
    private readonly object _trava = new();

    private byte[] _enderecoLocal = new byte[4]; // IPv4 desta máquina, 4 bytes, ordem de rede
    private Sessao? _sessao;

    // Lidos pelo vigia. _inicioProcessamento é o TickCount64 em que o laço saiu do
    // WinDivertRecv com um pacote na mão; 0 enquanto ele está bloqueado esperando.
    private long _inicioProcessamento;
    private long _recebidos, _reescritos, _semSyn, _falhasRecv, _falhasSend;

    public CamadaRede(ConcurrentDictionary<uint, Instancia> instancias, ConcurrentDictionary<ushort, Conexao> conexoes, Telemetria telemetria, ushort portaRelay)
    {
        _instancias = instancias;
        _conexoes = conexoes;
        _telemetria = telemetria;
        _portaRelay = portaRelay;
        // Sem handle aqui: só abre quando houver alvo — ver Iniciar.
    }

    public bool Ativa => _sessao is { Ativa: true };

    // Abre o handle e começa a ler. Idempotente. Lança se não conseguir — quem
    // chama não deve lançar o alvo: sem NAT ele sairia direto, sem proxy.
    public void Iniciar()
    {
        string enderecoTexto;

        lock (_trava)
        {
            if (_sessao is { Ativa: true }) return;

            if (_sessao is { } morta)
            {
                _sessao = null;
                Encerrar(morta);
            }

            try
            {
                _enderecoLocal = DescobrirEnderecoLocal();
            }
            catch (SocketException ex)
            {
                _telemetria.Registrar(NivelLog.Erro, $"CamadaRede: sem rota IPv4 para descobrir o IP local ({ex.SocketErrorCode}) — a máquina está sem rede?");
                throw;
            }
            enderecoTexto = string.Join('.', _enderecoLocal);

            // Cliente -> destino remoto (não loopback) e resposta do relay -> cliente.
            // A resposta do relay sai de IP-local:porta-do-relay para o próprio IP local, o
            // que o Windows também chama de loopback — por isso a segunda cláusula não
            // leva "not loopback".
            var filtro =
                "ip and tcp and outbound and " +
                $"((not loopback and ip.DstAddr != {enderecoTexto}) or (ip.SrcAddr == {enderecoTexto} and tcp.SrcPort == {_portaRelay}))";

            var handle = WinDivert.WinDivertOpen(filtro, CamadaWinDivert.Rede, 0, 0);
            if (handle == HandleInvalido)
            {
                var erro = Marshal.GetLastWin32Error();
                _telemetria.Registrar(NivelLog.Erro, $"CamadaRede: WinDivertOpen falhou, Win32Error={erro}");
                throw new Win32Exception(erro, $"WinDivertOpen (NETWORK) falhou, Win32Error={erro}: {new Win32Exception(erro).Message}");
            }

            // Daqui até a thread estar lendo, o tráfego TCP da máquina está retido:
            // nada de log, I/O ou alocação grande entre o Open e o Start.
            var sessao = new Sessao { Handle = handle };
            try
            {
                sessao.Laco = new Thread(() => Loop(sessao)) { IsBackground = true, Name = "CamadaRede", Priority = ThreadPriority.Highest };
                sessao.Vigia = new Thread(() => Vigiar(sessao)) { IsBackground = true, Name = "CamadaRedeVigia" };
                sessao.Laco.Start();
                sessao.Vigia.Start();
            }
            catch
            {
                // Handle aberto e ninguém lendo = TCP da máquina parado. Não deixa assim.
                sessao.Ativa = false;
                sessao.FecharHandle();
                throw;
            }
            _sessao = sessao;
        }

        _telemetria.Registrar(NivelLog.Info, $"CamadaRede aberta (buffer={TamanhoMaximoPacote} bytes, IP local={enderecoTexto}, relay={_portaRelay})");
    }

    // Devolve o tráfego da máquina: fecha o handle. Idempotente.
    public void Parar()
    {
        lock (_trava)
        {
            var sessao = _sessao;
            _sessao = null;
            if (sessao == null) return;

            Encerrar(sessao);
        }
        _telemetria.Registrar(NivelLog.Info, "CamadaRede fechada");
    }

    private void Encerrar(Sessao sessao)
    {
        sessao.Ativa = false;
        sessao.DesligarRecv();
        if (sessao.Laco is { } laco && !laco.Join(3000))
            _telemetria.Registrar(NivelLog.Aviso, "CamadaRede: o laço de pacotes não terminou em 3s; fechando o handle mesmo assim");
        sessao.FecharHandle();
        sessao.Vigia?.Join(1000);
    }

    // Connect() num socket UDP não transmite nada — só pede pro SO resolver
    // a rota/IP de origem pra esse destino.
    private static byte[] DescobrirEnderecoLocal()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect("8.8.8.8", 65530);
        return ((IPEndPoint)socket.LocalEndPoint!).Address.GetAddressBytes();
    }

    private void Loop(Sessao sessao)
    {
        var handle = sessao.Handle;
        var pacote = new byte[TamanhoMaximoPacote];
        var endereco = new byte[WinDivertAddress.Tamanho];

        var falhasSeguidas = 0;
        var ultimoErroRecvLogado = 0;
        var ultimoErroSendLogado = 0;

        while (sessao.Ativa)
        {
            Volatile.Write(ref _inicioProcessamento, 0);

            if (!WinDivert.WinDivertRecv(handle, pacote, (uint)pacote.Length, out var tamanho, endereco))
            {
                if (!sessao.Ativa) break;

                Interlocked.Increment(ref _falhasRecv);
                var erro = Marshal.GetLastWin32Error();

                // Handle morto (driver descarregado, shutdown): tentar de novo só giraria a
                // CPU sem devolver pacote algum. Desiste e FECHA o handle agora — aberto e sem
                // leitor ele reteria o TCP da máquina até alguém notar. MotorProxy reabre
                // se ainda houver alvo.
                if (erro == ErroHandleInvalido || erro == ErroSemDados || ++falhasSeguidas >= FalhasSeguidasMaximo)
                {
                    sessao.Ativa = false;
                    sessao.FecharHandle();
                    _telemetria.Registrar(NivelLog.Erro, $"CamadaRede: WinDivertRecv falhou sem recuperação, Win32Error={erro} — camada desativada");
                    break;
                }

                if (erro != ultimoErroRecvLogado)
                {
                    _telemetria.Registrar(NivelLog.Aviso, $"CamadaRede: WinDivertRecv falhou, Win32Error={erro}");
                    ultimoErroRecvLogado = erro;
                }
                Thread.Sleep(10);
                continue;
            }
            falhasSeguidas = 0;
            ultimoErroRecvLogado = 0;
            Volatile.Write(ref _inicioProcessamento, Environment.TickCount64);
            Interlocked.Increment(ref _recebidos);

            try
            {
                if (Reescrever(pacote, tamanho))
                {
                    Interlocked.Increment(ref _reescritos);
                    WinDivert.WinDivertHelperCalcChecksums(pacote, tamanho, endereco, 0);
                }
            }
            catch (Exception ex)
            {
                // Nunca deixar a exceção pular o WinDivertSend abaixo: o filtro
                // casa tráfego de qualquer processo da máquina, não só o nosso.
                _telemetria.Registrar(NivelLog.Erro, $"CamadaRede: exceção reescrevendo pacote ({tamanho} bytes): {ex.Message}");
            }

            if (!WinDivert.WinDivertSend(handle, pacote, tamanho, out _, endereco))
            {
                Interlocked.Increment(ref _falhasSend);
                var erro = Marshal.GetLastWin32Error();
                if (erro != ultimoErroSendLogado)
                {
                    _telemetria.Registrar(NivelLog.Erro, $"CamadaRede: WinDivertSend falhou, Win32Error={erro}, tamanho={tamanho}");
                    ultimoErroSendLogado = erro;
                }
            }
            else
            {
                ultimoErroSendLogado = 0;
            }
        }

        Volatile.Write(ref _inicioProcessamento, 0);
    }

    // Roda numa thread própria (não no pool) e fora do laço de pacotes: continua
    // registrando mesmo quando o laço está parado ou não chega pacote nenhum — que
    // é exatamente quando o log precisa dizer o que está acontecendo.
    private void Vigiar(Sessao sessao)
    {
        var ultimoHeartbeat = Environment.TickCount64;
        var ultimoAvisoTravamento = 0L;

        while (sessao.Ativa)
        {
            Thread.Sleep(500);
            if (!sessao.Ativa) break;

            var agora = Environment.TickCount64;

            var inicio = Volatile.Read(ref _inicioProcessamento);
            if (inicio != 0 && agora - inicio > LimiteTravamentoMs && agora - ultimoAvisoTravamento > IntervaloHeartbeatMs)
            {
                _telemetria.Registrar(NivelLog.Erro,
                    $"CamadaRede: o laço está há {agora - inicio} ms no mesmo pacote — o TCP de saída da máquina fica retido enquanto isso");
                ultimoAvisoTravamento = agora;
            }

            var decorrido = agora - ultimoHeartbeat;
            if (decorrido < IntervaloHeartbeatMs) continue;

            var recebidos = Interlocked.Read(ref _recebidos);
            if (recebidos == 0 && decorrido < IntervaloHeartbeatOciosoMs) continue; // ocioso: só a cada 30s

            _telemetria.Registrar(NivelLog.Info,
                $"CamadaRede: {recebidos} recebidos, {Interlocked.Exchange(ref _reescritos, 0)} reescritos, {Interlocked.Exchange(ref _semSyn, 0)} sem SYN, " +
                $"{Interlocked.Exchange(ref _falhasRecv, 0)} falhas recv, {Interlocked.Exchange(ref _falhasSend, 0)} falhas send (últimos {decorrido / 1000}s)");
            Interlocked.Exchange(ref _recebidos, 0);
            ultimoHeartbeat = agora;
        }
    }

    // Fail-closed só vale pra portas com conexão rastreada; tráfego alheio
    // casa o filtro mas não tem entrada em _conexoes e passa intocado.
    internal bool Reescrever(byte[] pacote, uint tamanho)
    {
        var ihl = (pacote[0] & 0x0F) * 4;
        if (tamanho < ihl + 20) return false; // menor que IP+TCP mínimo

        var offsetTcp = ihl;
        var enderecoLocal = _enderecoLocal;
        var dstEhLocal = pacote[16] == enderecoLocal[0] && pacote[17] == enderecoLocal[1] &&
                          pacote[18] == enderecoLocal[2] && pacote[19] == enderecoLocal[3];

        if (!dstEhLocal)
        {
            // Perna cliente -> destino real. Chave: TCP SrcPort = porta local do cliente.
            var portaLocal = (ushort)((pacote[offsetTcp] << 8) | pacote[offsetTcp + 1]);
            if (!_conexoes.TryGetValue(portaLocal, out var conexao)) return false;

            // Fonte confiável do destino real: o próprio pacote — o cliente endereça
            // todo pacote ao destino real, o NAT é invisível pra ele.
            var ipDestino = (uint)((pacote[16] << 24) | (pacote[17] << 16) | (pacote[18] << 8) | pacote[19]);
            var portaDestino = (ushort)((pacote[offsetTcp + 2] << 8) | pacote[offsetTcp + 3]);
            var ehSyn = (pacote[offsetTcp + 13] & 0x12) == 0x02; // SYN sem ACK

            if (ehSyn)
            {
                // O SYN abre a conexão e carrega o destino real, então sempre reaprende. Se
                // gravasse só na primeira vez, uma porta reaproveitada por uma conexão nova
                // (app reconectando em outro IP) herdaria o destino da anterior e o relay
                // levaria a conexão nova pro servidor errado.
                if (conexao.IpDestino != 0 && (conexao.IpDestino != ipDestino || conexao.PortaDestino != portaDestino))
                    _telemetria.Registrar(NivelLog.Aviso,
                        $"CamadaRede: porta {portaLocal} PID={conexao.Pid} reaproveitada — destino mudou de {EnderecoIp.Formatar(conexao.IpDestino)}:{conexao.PortaDestino} para {EnderecoIp.Formatar(ipDestino)}:{portaDestino}");

                AprenderDestino(conexao, ipDestino, portaDestino);

                if (!conexao.SynVisto)
                {
                    conexao.SynVisto = true;
                    _telemetria.Registrar(NivelLog.Info,
                        $"CamadaRede: SYN porta={portaLocal} PID={conexao.Pid} destino={EnderecoIp.Formatar(ipDestino)}:{portaDestino} -> " +
                        (conexao.Passthrough ? "direto (sem proxy)" : "relay"));
                }
            }
            else
            {
                if (conexao.IpDestino == 0)
                    AprenderDestino(conexao, ipDestino, portaDestino);

                if (!conexao.SynVisto)
                {
                    // O SYN desta porta passou antes de a CamadaSocket registrar o CONNECT. Daqui
                    // pra frente o pacote ainda é reescrito: o relay não conhece a conexão, responde
                    // RST, e o app reconecta já com o NAT pronto — em vez de seguir direto, sem proxy.
                    Interlocked.Increment(ref _semSyn);
                    if (!conexao.AvisouSemSyn)
                    {
                        conexao.AvisouSemSyn = true;
                        _telemetria.Registrar(NivelLog.Aviso,
                            $"CamadaRede: porta={portaLocal} PID={conexao.Pid} destino={EnderecoIp.Formatar(ipDestino)}:{portaDestino} — pacote sem SYN visto (o SYN passou antes do mapeamento)");
                    }
                }
            }

            // Destino local ou numa faixa de passthrough do perfil: deixa o pacote
            // seguir intocado, sem redirecionar pro RelaySocks5.
            if (conexao.Passthrough) return false;

            pacote[16] = enderecoLocal[0]; pacote[17] = enderecoLocal[1];
            pacote[18] = enderecoLocal[2]; pacote[19] = enderecoLocal[3];
            pacote[offsetTcp + 2] = (byte)(_portaRelay >> 8);
            pacote[offsetTcp + 3] = unchecked((byte)_portaRelay);
            return true;
        }
        else
        {
            // Perna RelaySocks5 -> cliente (só chega aqui com SrcPort==_portaRelay,
            // garantido pelo filtro). Chave: TCP DstPort = porta local do cliente.
            var portaLocal = (ushort)((pacote[offsetTcp + 2] << 8) | pacote[offsetTcp + 3]);
            if (!_conexoes.TryGetValue(portaLocal, out var conexao) || conexao.IpDestino == 0) return false;

            pacote[12] = (byte)(conexao.IpDestino >> 24);
            pacote[13] = (byte)(conexao.IpDestino >> 16);
            pacote[14] = (byte)(conexao.IpDestino >> 8);
            pacote[15] = (byte)conexao.IpDestino;
            pacote[offsetTcp] = (byte)(conexao.PortaDestino >> 8);
            pacote[offsetTcp + 1] = (byte)conexao.PortaDestino;
            return true;
        }
    }

    private void AprenderDestino(Conexao conexao, uint ipDestino, ushort portaDestino)
    {
        conexao.IpDestino = ipDestino;
        conexao.PortaDestino = portaDestino;
        conexao.Passthrough = EnderecoIp.EhLocal(ipDestino) || EhPassthrough(conexao.Pid, ipDestino, portaDestino);

        if (conexao.Passthrough && conexao.Estado is ("novo" or "local"))
            conexao.Estado = "direta";
    }

    private bool EhPassthrough(uint pid, uint ipDestino, ushort portaDestino)
    {
        if (!_instancias.TryGetValue(pid, out var instancia)) return false;

        var faixas = instancia.FaixasPassthrough;
        for (var i = 0; i < faixas.Count; i++)
            if (faixas[i].Contem(ipDestino, portaDestino)) return true;
        return false;
    }
}
