namespace AppTunnel.Interop;

internal static class WinDivertAddress
{
    public const int Tamanho = 80;

    public static CamadaWinDivert Camada(byte[] endereco) => (CamadaWinDivert)endereco[8];
    public static EventoWinDivert Evento(byte[] endereco) => (EventoWinDivert)endereco[9];

    public static bool Outbound(byte[] endereco) => (endereco[10] & 0x02) != 0;
    public static bool Loopback(byte[] endereco) => (endereco[10] & 0x04) != 0;
    public static bool IPv6(byte[] endereco) => (endereco[10] & 0x10) != 0;

    // Socket.EndpointId: identifica o socket (o mesmo em CONNECT e CLOSE dele).
    public static ulong EndpointId(byte[] endereco) => BitConverter.ToUInt64(endereco, 16);

    public static uint ProcessId(byte[] endereco) => BitConverter.ToUInt32(endereco, 32);

    // Socket.LocalAddr/RemoteAddr são UINT32[4] com o IPv4 como ::ffff:a.b.c.d, e a
    // WinDivert guarda a palavra menos significativa primeiro: o IPv4 (host order)
    // fica no índice 0, não no 3. Conferido avaliando `remoteAddr == 127.0.0.1` em
    // WinDivertHelperEvalFilter: só casa com o IPv4 em RemoteAddr[0] (offset 52).
    public static uint EnderecoLocalV4(byte[] endereco) => BitConverter.ToUInt32(endereco, 36);
    public static uint EnderecoRemotoV4(byte[] endereco) => BitConverter.ToUInt32(endereco, 52);

    public static ushort PortaLocal(byte[] endereco) => BitConverter.ToUInt16(endereco, 68);
    public static ushort PortaRemota(byte[] endereco) => BitConverter.ToUInt16(endereco, 70);

    public static byte Protocolo(byte[] endereco) => endereco[72];
}
