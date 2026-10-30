namespace AppTunnel.Motor;

internal static class EnderecoIp
{
    // Destinos que não existem fora desta máquina. Um proxy SOCKS5 remoto não os
    // alcança — pedir CONNECT 127.0.0.1:porta ao proxy abre o localhost *dele*,
    // não o da máquina — então uma conexão assim nunca pode ser redirecionada ao
    // relay: o app alvo fica esperando um connect() que não completa (era o caso
    // de um app conectando em si mesmo via loopback). IP em host order, como
    // Conexao.IpDestino.
    public static bool EhLocal(uint ip)
    {
        var primeiroOcteto = ip >> 24;
        return primeiroOcteto == 127        // loopback 127.0.0.0/8
            || primeiroOcteto == 0          // 0.0.0.0/8
            || (ip >> 16) == 0xA9FE         // link-local 169.254.0.0/16
            || primeiroOcteto >= 224;       // multicast 224.0.0.0/4 e reservado/broadcast 240.0.0.0/4
    }

    public static string Formatar(uint ip) => $"{(byte)(ip >> 24)}.{(byte)(ip >> 16)}.{(byte)(ip >> 8)}.{(byte)ip}";
}
