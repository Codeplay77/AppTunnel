using System.IO;

namespace AppTunnel.Servicos;

// Onde o app guarda o que é do usuário: config/ (perfis, proxies e log).
//
// Não pode ser AppContext.BaseDirectory. Num publish single-file com
// IncludeAllContentForSelfExtract (build-onefile.bat) o .NET extrai o app para
// %TEMP%\.net\<app>\<hash> e roda de lá: BaseDirectory aponta para essa pasta
// temporária, e o hash muda a cada build. Perfis e proxies salvos ali ficavam
// para trás na pasta do build anterior. O que vale é a pasta do .exe que o
// usuário executou. Recursos que acompanham o app (WinDivert.dll/.sys,
// favicon.ico) continuam sendo lidos de BaseDirectory — é onde o .NET os põe.
internal static class PastaApp
{
    private static readonly string[] ArquivosConfig = { "proxies.txt", "perfis.json" };

    public static string Executavel { get; } = DescobrirExecutavel();
    public static string Config { get; } = Path.Combine(Executavel, "config");

    private static string DescobrirExecutavel()
    {
        var caminho = Environment.ProcessPath;

        // Rodando por `dotnet AppTunnel.dll` o ProcessPath é o dotnet.exe, não o app.
        if (!string.IsNullOrEmpty(caminho) &&
            !Path.GetFileNameWithoutExtension(caminho).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return Path.GetDirectoryName(caminho)!;

        return AppContext.BaseDirectory;
    }

    // Primeira execução com a pasta certa: traz proxies.txt e perfis.json de onde a versão
    // anterior os salvava, para o app não parecer ter perdido a configuração. Só copia — a
    // pasta antiga não é alterada e nada é sobrescrito — e só quando a pasta nova ainda não
    // tem nenhum dos dois: um proxies.txt de um lugar com um perfis.json de outro
    // desalinharia os índices que os perfis guardam. Retorna a pasta de origem, ou null
    // se não migrou nada.
    public static string? MigrarConfigAntiga() =>
        MigrarConfigAntiga(Config, AppContext.BaseDirectory, Path.GetTempPath());

    internal static string? MigrarConfigAntiga(string configNovo, string baseDirAtual, string pastaTemp)
    {
        if (ArquivosConfig.Any(nome => File.Exists(Path.Combine(configNovo, nome))))
            return null;

        // A candidata com a gravação mais recente (de qualquer um dos dois arquivos) é a
        // última em que o usuário salvou alguma coisa.
        string? melhor = null;
        var melhorData = DateTime.MinValue;
        foreach (var candidata in ConfigsAntigas(configNovo, baseDirAtual, pastaTemp))
        {
            var data = ArquivosConfig
                .Select(nome => Path.Combine(candidata, nome))
                .Where(File.Exists)
                .Select(File.GetLastWriteTimeUtc)
                .DefaultIfEmpty(DateTime.MinValue)
                .Max();

            if (data > melhorData)
            {
                melhor = candidata;
                melhorData = data;
            }
        }
        if (melhor == null) return null;

        Directory.CreateDirectory(configNovo);
        foreach (var nome in ArquivosConfig)
        {
            var origem = Path.Combine(melhor, nome);
            if (File.Exists(origem))
                File.Copy(origem, Path.Combine(configNovo, nome));
        }
        return melhor;
    }

    private static IEnumerable<string> ConfigsAntigas(string configNovo, string baseDirAtual, string pastaTemp)
    {
        var novo = Path.GetFullPath(configNovo);

        // Onde a versão anterior gravava: BaseDirectory\config.
        var atual = Path.GetFullPath(Path.Combine(baseDirAtual, "config"));
        if (!atual.Equals(novo, StringComparison.OrdinalIgnoreCase))
            yield return atual;

        // No single-file BaseDirectory é %TEMP%\.net\<app>\<hash> e cada build extrai para um
        // hash novo: o que as builds anteriores salvaram está nas pastas irmãs. Só olha ali
        // quando BaseDirectory está mesmo na pasta temporária.
        var baseCompleta = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDirAtual));
        if (!baseCompleta.StartsWith(Path.GetFullPath(pastaTemp), StringComparison.OrdinalIgnoreCase))
            yield break;

        var pai = Path.GetDirectoryName(baseCompleta);
        if (pai == null || !Directory.Exists(pai))
            yield break;

        foreach (var irma in Directory.EnumerateDirectories(pai))
        {
            var config = Path.GetFullPath(Path.Combine(irma, "config"));
            if (!config.Equals(atual, StringComparison.OrdinalIgnoreCase) && !config.Equals(novo, StringComparison.OrdinalIgnoreCase))
                yield return config;
        }
    }
}
