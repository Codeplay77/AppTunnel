namespace AppTunnel.Modelos;

internal sealed class Conexao
{
    public required uint Pid { get; init; }
    public required ushort PortaLocal { get; init; }

    // Socket.EndpointId do evento CONNECT que criou esta entrada (0 = desconhecido).
    // A chave do mapa é só a porta local, e a porta pode voltar a ser usada por um
    // socket novo — o EndpointId é o que distingue "evento repetido do mesmo
    // socket" de "conexão nova na mesma porta", e impede que o CLOSE atrasado do
    // socket antigo feche a conexão nova.
    public ulong EndpointId { get; init; }

    // Preenchidos pela CamadaRede a partir do pacote SYN real, não pelo
    // evento CONNECT da CamadaSocket — ver CamadaRede.Reescrever.
    // Host order.
    public uint IpDestino;
    public ushort PortaDestino;

    // true quando IpDestino cai numa faixa de passthrough do perfil (ou é um
    // endereço local) — a CamadaRede para de reescrever os pacotes desta conexão.
    public bool Passthrough;

    // true depois que a CamadaRede viu (e reescreveu ou deixou passar) o SYN desta
    // conexão. Falso com pacotes já em andamento = o SYN passou antes do mapeamento.
    public volatile bool SynVisto;
    public bool AvisouSemSyn;

    public readonly long CriadaEm = Environment.TickCount64;
    public long Enviados;
    public long Recebidos;
    public long Marca = Environment.TickCount64;
    public string Estado = "novo"; // novo|local|conectando|ativa|fechada|erro
}
