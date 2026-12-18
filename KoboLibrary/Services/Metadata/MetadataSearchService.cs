using KoboLibrary.Models;

namespace KoboLibrary.Services.Metadata;

/// <summary>Résultat d'une recherche chez tous les fournisseurs : résultats fusionnés + erreurs par fournisseur.</summary>
public sealed record MetadataSearchResult(IReadOnlyList<MetadataMatch> Matches, IReadOnlyList<string> Errors);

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
            return new MetadataSearchResult([], []);

        var tasks = _providers
            .Select(provider => SearchProviderAsync(provider, query, cancellationToken))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        return new MetadataSearchResult(
            results.SelectMany(result => result.Matches).ToList(),
            results.SelectMany(result => result.Errors).ToList());
    }

    private static async Task<(IReadOnlyList<MetadataMatch> Matches, IReadOnlyList<string> Errors)>
        SearchProviderAsync(IMetadataProvider provider, string query, CancellationToken cancellationToken)
    {
        try
        {
            var matches = await provider.SearchAsync(query, cancellationToken);
            return (matches, []);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Délai HTTP dépassé (et non annulation de l'utilisateur).
            return ([], [$"{provider.Name} : délai de requête dépassé."]);
        }
        catch (Exception ex)
        {
            return ([], [$"{provider.Name} : {ex.Message}"]);
        }
    }
}