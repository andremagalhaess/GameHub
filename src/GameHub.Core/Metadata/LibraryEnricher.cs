using GameHub.Core.Data;
using GameHub.Core.Images;
using GameHub.Core.Models;
using GameHub.Core.Text;

namespace GameHub.Core.Metadata;

public sealed class EnrichReport
{
    public int Completed { get; set; }
    public int NotFound { get; set; }
    public int Failed { get; set; }
    public List<string> NotFoundTitles { get; } = new();
    public List<string> Problems { get; } = new();
}

/// <summary>
/// Completa capa, fundo, logo e informações dos jogos que ainda não têm (ex.: importados das lojas).
/// Jogos da Steam usam o ID exato; os demais só aceitam um resultado cujo nome bate com o do jogo,
/// para não colocar a capa errada. Não muda o nome, a nota, as horas nem nada pessoal.
/// Só roda quando o usuário pede (ou logo depois de "Atualizar biblioteca").
/// </summary>
public sealed class LibraryEnricher
{
    private readonly GameRepository _games;
    private readonly GameSourceRepository _sources;
    private readonly MetadataService _metadata;
    private readonly ImageCache _images;
    public TimeSpan DelayBetweenGames { get; init; } = TimeSpan.FromMilliseconds(350);

    public LibraryEnricher(GameRepository games, GameSourceRepository sources, MetadataService metadata, ImageCache images)
    {
        _games = games; _sources = sources; _metadata = metadata; _images = images;
    }

    public static bool NeedsEnrichment(Game g) => g.CoverPath is null || g.MetadataProvider is null;

    public List<Game> Pending() => _games.All().Where(NeedsEnrichment).ToList();

    public async Task<EnrichReport> EnrichAsync(IReadOnlyList<Game> games, IProgress<(int Done, int Total, string Title)>? progress = null, CancellationToken ct = default)
    {
        var report = new EnrichReport();
        var consecutiveFailures = 0;
        for (var i = 0; i < games.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var g = _games.Get(games[i].Id);
            if (g is null || !NeedsEnrichment(g)) continue;
            progress?.Report((i, games.Count, g.Title));
            try
            {
                var md = await FindAsync(g, ct);
                if (md is null)
                {
                    report.NotFound++;
                    report.NotFoundTitles.Add(g.Title);
                }
                else
                {
                    await ApplyAsync(g, md, ct);
                    report.Completed++;
                }
                consecutiveFailures = 0;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                report.Failed++;
                report.Problems.Add($"{g.Title}: {ex.Message}");
                // Sem internet: para logo em vez de falhar jogo por jogo.
                if (++consecutiveFailures >= 3) { report.Problems.Add("Parei depois de 3 falhas seguidas. Verifique a conexão e tente de novo."); break; }
            }
            if (i < games.Count - 1 && DelayBetweenGames > TimeSpan.Zero) await Task.Delay(DelayBetweenGames, ct);
        }
        progress?.Report((games.Count, games.Count, ""));
        return report;
    }

    private async Task<GameMetadata?> FindAsync(Game g, CancellationToken ct)
    {
        var steamId = g.Source == GameSources.Steam && IsAppId(g.SourceId) ? g.SourceId
            : _sources.ForGame(g.Id).FirstOrDefault(l => l.Source == GameSources.Steam && IsAppId(l.SourceId))?.SourceId;
        if (steamId is not null)
        {
            var md = await _metadata.GetDetailsAsync(SteamStoreProvider.ProviderName, steamId, ct);
            if (md is not null) return md;
        }

        var resp = await _metadata.SearchAsync(g.Title, ct);
        if (resp.Results.Count == 0 && resp.Errors.Count > 0 && resp.Errors.Count == _metadata.ConfiguredProviders.Count())
            throw new HttpRequestException(resp.Errors[0].Message);
        var best = resp.Results.FirstOrDefault(r => SameGame(g.Title, r.Name));
        return best is null ? null : await _metadata.GetDetailsAsync(best, ct);
    }

    /// <summary>Mesmo jogo se o nome é quase igual ou se todas as palavras do nome mais curto estão no outro.</summary>
    public static bool SameGame(string a, string b)
    {
        var wa = TitleNormalizer.Normalize(a).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var wb = TitleNormalizer.Normalize(b).Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        if (wa.Count == 0 || wb.Count == 0) return false;
        var (shortW, longW) = wa.Count <= wb.Count ? (wa, wb) : (wb, wa);
        // Números (ano, sequência) precisam bater: "FC 26" não é "FC 25".
        var numsA = wa.Where(w => w.All(char.IsDigit)).ToHashSet();
        var numsB = wb.Where(w => w.All(char.IsDigit)).ToHashSet();
        if (!numsA.SetEquals(numsB)) return false;
        if (TitleNormalizer.Similarity(a, b) >= 0.85) return true;
        return shortW.Count >= 2 && shortW.All(longW.Contains);
    }

    private static bool IsAppId(string? id) => id is { Length: > 0 } && id.All(char.IsDigit);

    private async Task ApplyAsync(Game g, GameMetadata md, CancellationToken ct)
    {
        var title = g.Title;
        var genres = g.Genres; var platforms = g.Platforms;
        MetadataService.ApplyTo(md, g);
        g.Title = title; // o nome continua o da loja (ou o que você deu)
        if (genres.Count > 0) g.Genres = genres;
        if (platforms.Count > 0 && !(platforms.Count == 1 && platforms[0] == "PC (Windows)")) g.Platforms = platforms;

        g.CoverPath ??= await FirstAsync(md, ImageKind.Cover, ct);
        g.BackgroundPath ??= await FirstAsync(md, ImageKind.Background, ct);
        g.LogoPath ??= await FirstAsync(md, ImageKind.Logo, ct);
        _games.Update(g);
    }

    /// <summary>Baixa a primeira imagem que existir (algumas artes da Steam não existem para jogos antigos).</summary>
    private async Task<string?> FirstAsync(GameMetadata md, ImageKind kind, CancellationToken ct)
    {
        // Capa 600x900 antes da 2x: mesma qualidade na tela, metade do tamanho.
        var candidates = md.ImagesOf(kind).OrderBy(c => c.Url.Contains("_2x", StringComparison.Ordinal) ? 1 : 0).Take(4);
        foreach (var c in candidates)
        {
            try { return await _images.DownloadAsync(c.Url, kind, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { /* tenta a próxima */ }
        }
        return null;
    }
}
