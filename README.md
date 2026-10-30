# AppTunnel

Proxy SOCKS5 por PID no Windows. Todo o tráfego TCP de um processo escolhido sai
por um proxy SOCKS5 específico, sem alterar o processo alvo: sem injeção de DLL,
sem hook de API, sem editar arquivo de configuração dele, sem parse do protocolo
da aplicação.

Várias instâncias podem rodar ao mesmo tempo, cada uma amarrada a um proxy
diferente — e portanto a um IP de saída diferente.

O vínculo é feito pelo **PID**, não por nome de executável nem por endereço de
destino. Isso é o que faz a ferramenta funcionar com aplicações que descobrem o
endereço do próximo servidor em runtime (dentro do payload do servidor anterior):
qualquer regra ancorada em `IP:porta` quebraria na conexão seguinte, enquanto o
vínculo por processo sobrevive porque cada `connect()` novo é observado no socket
layer, para qualquer destino.

## Como funciona

```
processo alvo (PID N)
      │  connect()
      ▼
 CamadaSocket  (WinDivert, camada SOCKET, filtro por processId)
      │  registra porta local → PID
      ▼
 CamadaRede    (WinDivert, camada NETWORK)
      │  reescreve destino do SYN → IP local da máquina:34567
      ▼
 RelaySocks5   (TcpListener)
      │  handshake SOCKS5 (RFC 1928/1929) com o proxy da instância
      ▼
 proxy SOCKS5 ──> destino real
```

| Componente | Papel |
|---|---|
| `Motor/CamadaSocket.cs` | Observa CONNECT/CLOSE apenas dos PIDs alvo e mapeia porta local → instância |
| `Motor/CamadaRede.cs` | NAT de saída: reescreve endereços entre o processo e o relay; pacote sem mapeamento e tráfego loopback passam intocados |
| `Motor/RelaySocks5.cs` | Aceita a conexão redirecionada e a repassa ao proxy |
| `Motor/ClienteSocks5.cs` | Handshake SOCKS5 com autenticação usuário/senha |
| `Motor/MotorProxy.cs` | Ciclo de vida: lançar processo suspenso, registrar vínculo, retomar, encerrar |

A chave de correlação entre as três partes é a **porta local TCP** — único
identificador comum às duas camadas do WinDivert e ao relay.

O processo alvo é lançado com `CREATE_SUSPENDED`, o vínculo PID→instância é
registrado, e só então a thread principal é retomada. Nenhum pacote pode
preceder o mapeamento.

Tudo que sai da máquina vai pelo proxy; o que não sai, não. Conexões do alvo
para `127.0.0.0/8` (e para o próprio IP da máquina, link-local e multicast)
ficam intactas: um proxy remoto não alcança o seu `localhost` — o SOCKS5 abriria
o `localhost` *dele* —, e redirecioná-las prendia o app que conversa consigo
mesmo por loopback (o `connect()` nunca completava e ele ficava reconectando).
Na aba **Conexões** elas aparecem como `local` ou `direta`.

## Requisitos

- Windows x64
- .NET 8 SDK (`net8.0-windows`, WPF)
- Privilégio de administrador — o primeiro `WinDivertOpen` instala o driver
- Build **x64 obrigatório**: `WinDivert64.sys` não carrega em processo x86
- Proxies SOCKS5 **estáticos**, não rotativos

## Build

```
dotnet build AppTunnel.sln -c Release
```

`WinDivert.dll` e `WinDivert64.sys` (em `nativo/`) são copiados para a pasta de
saída automaticamente. O `app.manifest` já pede elevação, então o executável
sobe com prompt de UAC.

## Configuração

O app lê e grava em uma pasta `config/` ao lado do próprio executável (não no
diretório de trabalho — assim o comportamento não muda entre lançar pela IDE,
por atalho ou por clique duplo). Ela é criada automaticamente no primeiro
arranque.

"Ao lado do executável" é a pasta do `.exe` que você abriu, inclusive no build
single-file (`build-onefile.bat`): ele roda de uma pasta temporária de extração
(`%TEMP%\.net\AppTunnel\<hash>`, que muda a cada build), então o app não usa
`AppContext.BaseDirectory` para isso. Se a `config/` nova ainda não tem
`proxies.txt` nem `perfis.json`, os que a versão anterior salvou na pasta
temporária são copiados para ela no primeiro arranque (só cópia: a pasta antiga
não é alterada).

### `config/proxies.txt`

Uma linha por proxy, formato Webshare:

```
host:porta:usuario:senha
198.51.100.10:6118:meuusuario:minhasenha
198.51.100.11:6425:meuusuario:minhasenha
```

O split é feito em no máximo 4 partes, então a senha pode conter `:`. Proxies
sem autenticação podem ser informados como `host:porta`.

### `config/perfis.json`

Escrito pela própria UI; os índices apontam para linhas de `proxies.txt`.

```json
{
  "perfis": [
    {
      "nome": "instancia1",
      "exe": "C:\Caminho\App\app.exe",
      "args": "",
      "dir": "C:\Caminho\App",
      "proxyPrincipal": 0,
      "reservas": [5]
    }
  ]
}
```

`config/` está no `.gitignore` — credenciais reais nunca vão para o repositório.

## Execução em linha de comando

O app pode ser lançado em modo silencioso (sem janela visível) e com um perfil específico:

```powershell
AppTunnel.exe -silent -profile=1
```

Ou com a variante alternativa:

```powershell
AppTunnel.exe /silent /profile=1
```

- `-silent` (ou `/silent`): inicia sem exibir a janela principal; o app roda em segundo plano e exibe uma notificação do Windows.
- `-profile=ID` (ou `/profile=ID`): lança automaticamente o perfil com o ID especificado (número inteiro).
- Ambas as opções podem ser usadas juntas ou separadamente.

No modo silencioso, se o processo lançado pelo perfil encerrar, o AppTunnel também fecha automaticamente (nenhuma interface visível para fechar manualmente).

Lançar `-silent -profile=N` várias vezes (ex.: múltiplos clientes do jogo em paralelo) não abre um `AppTunnel.exe` por vez: a primeira execução vira a instância "hub" (única dona do WinDivert/relay); as seguintes apenas repassam o perfil pedido pra ela via named pipe e encerram na hora. O hub só fecha sozinho quando a última instância tunelada por ele também encerrar — desde que nenhuma janela tenha sido aberta nesse meio tempo.

## Sistema de bandeja

Quando a janela está visível e você clica no botão **Fechar** (X no canto superior direito), a aplicação é minimizada para a bandeja do sistema em vez de encerrar. Um clique duplo no ícone da bandeja restaura a janela.

Para sair de verdade, use o item **Sair** no menu de contexto da bandeja (clique direito no ícone).

## Perfis e IDs

Cada perfil possui um **ID único** que pode ser:

- Gerado automaticamente (próximo número inteiro disponível).
- Definido manualmente no diálogo "Novo perfil".

O ID permite lançar um perfil específico via CLI (`-profile=ID`). Ao editar um perfil existente, o ID não pode ser alterado para um valor que já existe em outro perfil.

## Execução em linha de comando

O app pode ser lançado em modo silencioso (sem janela visível) e com um perfil específico:

```powershell
AppTunnel.exe -silent -profile=1
```

Ou com a variante alternativa:

```powershell
AppTunnel.exe /silent /profile=1
```

- `-silent` (ou `/silent`): inicia sem exibir a janela principal; o app roda em segundo plano e exibe uma notificação do Windows.
- `-profile=ID` (ou `/profile=ID`): lança automaticamente o perfil com o ID especificado (número inteiro).
- Ambas as opções podem ser usadas juntas ou separadamente.

No modo silencioso, se o processo lançado pelo perfil encerrar, o AppTunnel também fecha automaticamente (nenhuma interface visível para fechar manualmente).

Lançar `-silent -profile=N` várias vezes (ex.: múltiplos clientes do jogo em paralelo) não abre um `AppTunnel.exe` por vez: a primeira execução vira a instância "hub" (única dona do WinDivert/relay); as seguintes apenas repassam o perfil pedido pra ela via named pipe e encerram na hora. O hub só fecha sozinho quando a última instância tunelada por ele também encerrar — desde que nenhuma janela tenha sido aberta nesse meio tempo.

## Sistema de bandeja

Quando a janela está visível e você clica no botão **Fechar** (X no canto superior direito), a aplicação é minimizada para a bandeja do sistema em vez de encerrar. Um clique duplo no ícone da bandeja restaura a janela.

Para sair de verdade, use o item **Sair** no menu de contexto da bandeja (clique direito no ícone).

## Perfis e IDs

Cada perfil possui um **ID único** que pode ser:

- Gerado automaticamente (próximo número inteiro disponível).
- Definido manualmente no diálogo "Novo perfil".

O ID permite lançar um perfil específico via CLI (`-profile=ID`). Ao editar um perfil existente, o ID não pode ser alterado para um valor que já existe em outro perfil.

## Regra de firewall (obrigatória)

Crie uma regra de **saída** no Firewall do Windows bloqueando o executável alvo
na interface real. Sem ela:

- UDP e IPv6 do processo saem direto, fora do proxy;
- existe uma janela curta entre o `connect()` ser observado e o SYN chegar na
  camada de rede em que um pacote pode escapar.

A camada SOCKET do WinDivert abre com `SNIFF | RECV_ONLY` — ela **observa**, não
retém nem bloqueia nada. Quem fecha essas lacunas na prática é a regra de
firewall. Tráfego local não é afetado por ela, então o caminho proxiado continua
funcionando normalmente.

## Diagnóstico

Tudo que o motor faz vai para `config/roproxy.log` (ao lado do executável, não
no diretório de trabalho; gira para `roproxy.1.log` aos 5 MB) e para a aba
**Log**. A gravação é assíncrona: nenhuma thread de pacotes espera disco. As
primeiras linhas trazem como o app foi lançado, as interfaces IPv4 ativas e se há
depurador anexado.

Linhas úteis para entender uma queda:

| Linha | O que diz |
|---|---|
| `CamadaRede aberta … IP local=…` / `CamadaRede fechada` | o intervalo em que o handle que retém o TCP da máquina existiu |
| `CamadaRede: N recebidos, M reescritos, K sem SYN …` | batimento a cada 5 s (30 s se ocioso). Com a rede parada, `0 recebidos` = o laço não recebe nada; `sem SYN` alto = o `CONNECT` chega depois do SYN |
| `o laço está há X ms no mesmo pacote` | o laço travou — é isso que segura o TCP de saída da máquina |
| `CamadaSocket: CONNECT PID=… destino=…` | conexão do alvo observada; `conexão local do app` = loopback, não vai ao proxy |
| `CamadaRede: SYN porta=… destino=… -> relay` (ou `-> direto`) | para onde a conexão foi |
| `porta N reaproveitada — destino mudou de A para B` | reconexão na mesma porta local; vale o destino novo |
| `pacote sem SYN visto` | o SYN escapou antes do mapeamento (é por isso que a regra de firewall é obrigatória) |

## Interface

Quatro abas WPF com design moderno (Material Design inspired), atualizadas por polling (500 ms) sobre coleções concorrentes do motor — as threads do WinDivert nunca são bloqueadas para notificar a UI.

### Abas

- **Instâncias** — nome, PID, proxy ativo, conexões ativas, bytes ↑↓, estado.
  Lançar, encerrar e trocar de proxy (permitido só com zero conexões ativas, para
  não trocar o IP de saída no meio de uma sessão).
- **Conexões** — PID, destino, porta local, estado (`novo`, `local`, `direta`,
  `conectando`, `ativa`, `fechada`, `erro`), bytes, duração, proxy usado.
- **Proxies** — lista carregada do arquivo, latência do último teste, uso atual,
  teste em lote.
- **Log** — eventos do motor.

## Limitações conhecidas

- **A camada de rede só existe enquanto há instância ativa.** Nessa camada não
  dá para filtrar por PID: o handle captura o TCP de saída da máquina inteira e
  retém cada pacote até o laço devolvê-lo. Por isso ele abre no primeiro
  lançamento e fecha ~5 s depois de a última instância sair — com o AppTunnel
  aberto e ocioso a rede nem é tocada. Pausar o processo (breakpoint, *Break
  All*, janela de exceção do depurador) com um alvo rodando para o TCP de toda a
  máquina até a execução continuar.
- **Só TCP e só IPv4.** UDP e IPv6 não são roteados por proxy; são bloqueados
  pela regra de firewall.
- **DNS vaza por design.** A resolução de nomes sai pelo resolver local da
  máquina, não pelo proxy. As conexões TCP em si saem pelo proxy.
- **O relay escuta em `IPAddress.Any:34567`** (ou na próxima porta livre, até
  34666 — cada instância do AppTunnel.exe abre a sua própria, permitindo rodar
  várias em paralelo no modo silencioso). Redirecionar para `127.0.0.1` não
  funciona no Windows (o *strong host model* descarta o pacote reinjetado — ver
  WinDivert [#82](https://github.com/basil00/WinDivert/issues/82) e
  [#218](https://github.com/basil00/WinDivert/issues/218)), então a camada de
  rede usa o IP real de saída da máquina. Consequência: a porta do relay fica
  alcançável pela LAN se não houver regra de entrada bloqueando.
- **Failover não troca IP durante a sessão.** O índice do proxy só avança quando
  a instância está com zero conexões ativas.
- Software de anti-cheat ou de proteção que detecte o WinDivert pode impedir o
  funcionamento. Nenhuma escolha de arquitetura aqui contorna isso.

## Licença

MIT — ver [LICENSE](LICENSE).

Os binários em `nativo/` são da [WinDivert](https://reqrypt.org/windivert.html),
redistribuídos sem modificação sob LGPL v3 / GPL v2 (dual). Detalhes em
[NOTICE.md](NOTICE.md).

Ferramenta de uso próprio. Use apenas em processos e redes que você tem
autorização para operar.
