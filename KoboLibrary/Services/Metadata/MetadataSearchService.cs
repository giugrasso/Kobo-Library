using KoboLibrary.Models;

namespace KoboLibrary.Services.Metadata;

/// <summary>
/// Bilan d'une recherche pour un fournisseur donné : nombre de résultats et,
/// le cas échéant, erreur brute (sans le nom du fournisseur). Affiché ligne
/// par ligne dans l'interface pour qu'il soit visible ce que chaque
/// fournisseur a réellement renvoyé.
/// </summary>
public sealed record ProviderSearchStatus(string ProviderName, int MatchCount, string? Error);

/// <summary>
/// Résultat d'une recherche chez tous les fournisseurs : résultats fusionnés,
/// erreurs (avec le nom du fournisseur) et bilan par fournisseur.
/// </summary>
public sealed record MetadataSearchResult(
    IReadOnlyList<MetadataMatch> Matches,
    IReadOnlyList<string> Errors,
    IReadOnlyList<ProviderSearchStatus> PerProvider);

/// <summary>
/// Lance la recherche chez tous les fournisseurs en parallèle. Un fournisseur
/// en panne (réseau, quota, délai dépassé) ne fait pas échouer la recherche
/// entière : son erreur est signalée à côté des résultats des autres.
/// </summary>
public sealed class MetadataSearchService
{
    private readonly IReadOnlyList<IMetadataProvider> _providers;

    public MetadataSearchService(IEnumerable<IMetadataProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _providers = providers.ToList();
    }

    public async Task<MetadataSearchResult> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
            return new MetadataSearchResult([], [], []);

        var tasks = _providers
            .Select(provider => SearchProviderAsync(provider, query, cancellationToken))
            .ToArray();
        var outcomes = await Task.WhenAll(tasks);

        return new MetadataSearchResult(
            outcomes.SelectMany(outcome => outcome.Matches).ToList(),
            outcomes
                .Where(outcome => outcome.Error is not null)
                .Select(outcome => $"{outcome.ProviderName} : {outcome.Error}")
                .ToList(),
            outcomes
                .Select(outcome => new ProviderSearchStatus(outcome.ProviderName, outcome.Matches.Count, outcome.Error))
                .ToList());
    }

    private static async Task<ProviderOutcome> SearchProviderAsync(
        IMetadataProvider provider, string query, CancellationToken cancellationToken)
    {
        try
        {
            var matches = await provider.SearchAsync(query, cancellationToken);
            return new ProviderOutcome(provider.Name, matches, null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Délai HTTP dépassé (et non annulation de l'utilisateur).
            return new ProviderOutcome(provider.Name, [], "délai de requête dépassé.");
        }
        catch (Exception ex)
        {
            return new ProviderOutcome(provider.Name, [], ex.Message);
        }
    }

    private sealed record ProviderOutcome(string ProviderName, IReadOnlyList<MetadataMatch> Matches, string? Error);
}