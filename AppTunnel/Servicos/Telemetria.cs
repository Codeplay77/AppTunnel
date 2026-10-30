using System.Collections.Concurrent;
using System.IO;
using System.Text;

namespace AppTunnel.Servicos;

internal enum NivelLog { Info, Aviso, Erro }

// Id é monotônico e sobrevive ao descarte de entradas antigas — é o que a
// LogView usa para saber o que já mostrou (índice de lista não serve: desloca
// quando a fila estoura a capacidade e descarta pela frente).
internal sealed record EntradaLog(long Id, DateTime Quando, NivelLog Nivel, string Mensagem);

// Log em memória para a LogView (polling) + arquivo em disco. O arquivo
// existe porque, se a rede da máquina cair por causa do motor, o processo
// pode precisar ser morto pelo Gerenciador de Tarefas antes de dar tempo de
// abrir a LogView — sem ele o diagnóstico se perde.
//
// Registrar() nunca espera disco. A CamadaRede e a CamadaSocket chamam isso de
// dentro do laço de pacotes, e enquanto o handle da CamadaRede está aberto cada
// milissegundo que essa thread passa presa numa escrita (antivírus, disco
// ocupado, pasta em rede) é tráfego TCP da máquina inteira parado na fila da
// WinDivert. A gravação fica numa thread própria.
//
// O arquivo fica em config/ ao lado do executável (PastaApp) — não relativo ao
// diretório de trabalho, que muda conforme o jeito de lançar (IDE, atalho, tarefa
// agendada), nem em AppContext.BaseDirectory, que no build single-file é a pasta
// temporária de extração.
internal sealed class Telemetria : IDisposable
{
    private const int Capacidade = 2000;
    // Teto da fila para o disco: se a escrita travar (disco cheio, arquivo
    // bloqueado) descarta em vez de crescer sem limite.
    private const int MaximoPendentes = 50_000;
    private const long TamanhoMaximoArquivo = 5L * 1024 * 1024;

    private readonly ConcurrentQueue<EntradaLog> _entradas = new();
    private readonly ConcurrentQueue<string> _pendentes = new();
    private readonly AutoResetEvent _sinal = new(false);
    private readonly Thread _escritor;
    private readonly long _tamanhoMaximo;
    private long _proximoId;
    private int _quantidadePendentes;
    private int _descartadas;
    private volatile bool _encerrando;

    public string CaminhoArquivo { get; }

    public Telemetria(string? arquivoLog = null, long tamanhoMaximo = TamanhoMaximoArquivo)
    {
        CaminhoArquivo = arquivoLog ?? Path.Combine(PastaApp.Config, "roproxy.log");
        _tamanhoMaximo = tamanhoMaximo;

        _escritor = new Thread(LoopEscritor) { IsBackground = true, Name = "Telemetria", Priority = ThreadPriority.BelowNormal };
        _escritor.Start();
    }

    public void Registrar(NivelLog nivel, string mensagem)
    {
        var entrada = new EntradaLog(Interlocked.Increment(ref _proximoId), DateTime.Now, nivel, mensagem);
        _entradas.Enqueue(entrada);
        while (_entradas.Count > Capacidade && _entradas.TryDequeue(out _)) { }

        if (Interlocked.Increment(ref _quantidadePendentes) > MaximoPendentes)
        {
            Interlocked.Decrement(ref _quantidadePendentes);
            Interlocked.Increment(ref _descartadas);
            return;
        }

        _pendentes.Enqueue($"{entrada.Quando:yyyy-MM-dd HH:mm:ss.fff} [{entrada.Nivel}] {entrada.Mensagem}");
        _sinal.Set();
    }

    public IEnumerable<EntradaLog> Entradas => _entradas;

    // Espera o escritor esvaziar a fila. Chamar ao encerrar e antes de o processo
    // morrer por exceção, senão as últimas linhas — as que explicam a queda — se perdem.
    public void Dispose()
    {
        if (_encerrando) return;
        _encerrando = true;
        _sinal.Set();
        _escritor.Join(3000);
    }

    private void LoopEscritor()
    {
        StreamWriter? escritor = null;
        long escrito = 0;

        try
        {
            while (true)
            {
                _sinal.WaitOne(1000);
                // Lido antes de drenar: tudo que foi enfileirado até aqui é gravado
                // antes de sair.
                var encerrar = _encerrando;

                if (!_pendentes.IsEmpty)
                {
                    try
                    {
                        escritor ??= Abrir(out escrito);

                        var descartadas = Interlocked.Exchange(ref _descartadas, 0);
                        if (descartadas > 0)
                            escritor.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [Aviso] {descartadas} linha(s) de log descartada(s): gravação em disco atrasada");

                        while (_pendentes.TryDequeue(out var linha))
                        {
                            Interlocked.Decrement(ref _quantidadePendentes);
                            escritor.WriteLine(linha);
                            escrito += linha.Length + 2;

                            if (escrito >= _tamanhoMaximo)
                            {
                                escritor.Dispose();
                                escritor = null;
                                Rotacionar();
                                escritor = Abrir(out escrito);
                            }
                        }
                        escritor.Flush();
                    }
                    catch
                    {
                        // Log em arquivo é best-effort — nunca pode virar exceção nas
                        // threads do motor. Reabre na próxima rodada.
                        escritor?.Dispose();
                        escritor = null;
                        Thread.Sleep(1000);
                    }
                }

                if (encerrar && _pendentes.IsEmpty) break;
            }
        }
        finally
        {
            escritor?.Dispose();
        }
    }

    private StreamWriter Abrir(out long tamanhoAtual)
    {
        var pasta = Path.GetDirectoryName(CaminhoArquivo);
        if (!string.IsNullOrEmpty(pasta)) Directory.CreateDirectory(pasta);

        // FileShare.ReadWrite|Delete: dá para abrir o log num editor, ou apagar, com o app rodando.
        var fluxo = new FileStream(CaminhoArquivo, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        tamanhoAtual = fluxo.Length;
        return new StreamWriter(fluxo, new UTF8Encoding(false));
    }

    private void Rotacionar()
    {
        try
        {
            File.Move(CaminhoArquivo, Path.ChangeExtension(CaminhoArquivo, ".1.log"), overwrite: true);
        }
        catch
        {
            // Arquivo preso por outro processo: segue acrescentando no mesmo.
        }
    }
}
