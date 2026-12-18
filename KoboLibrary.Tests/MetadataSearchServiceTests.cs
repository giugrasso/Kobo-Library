using KoboLibrary.Models;
using KoboLibrary.Services.Metadata;
using Xunit;

namespace KoboLibrary.Tests;

public class MetadataSearchServiceTests
{
    private static MetadataMatch Match(string provider, string title) => new()
    {
        Provider = provider,
        Title = title
    };

    private sealed class FakeProvider(string name, Func<string, Task<IReadOnlyList<MetadataMatch>>> search)
        : IMetadataProvider
    {
        public string Name { get; } = name;
        public string? ReceivedQuery { get; private set; }

        public Task<IReadOnlyList<MetadataMatch>> SearchAsync(string query, CancellationToken cancellationToken = default)
        {
            ReceivedQuery = query;
            return search(query);
        }
    }

    [Fact]
    public async Task SearchAsync_FusionneLesResultatsDeTousLesFournisseurs()
    {
        var service = new MetadataSearchService(
        [
            new FakeProvider("Fournisseur A", _ => Task.FromResult<IReadOnlyList<MetadataMatch>>([Match("Fournisseur A", "Livre A")])),
            new FakeProvider("Fournisseur B", _ => Task.FromResult<IReadOnlyList<MetadataMatch>>([Match("Fournisseur B", "Livre B")]))
        ]);

        var result = await service.SearchAsync("dune");

        Assert.Equal(2, result.Matches.Count);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task SearchAsync_TransmetLaRequeteAuxFournisseurs()
    {
        var fournisseur = new FakeProvider("A", _ => Task.FromResult<IReadOnlyList<MetadataMatch>>([]));
        var service = new MetadataSearchService([fournisseur]);

        await service.SearchAsync("dune Herbert");

        Assert.Equal("dune Herbert", fournisseur.ReceivedQuery);
    }

    [Fact]
    public async Task SearchAsync_RequeteVideNAppelleAucunFournisseur()
    {
        var appelle = false;
        var service = new MetadataSearchService(
            [new FakeProvider("A", _ => { appelle = true; return Task.FromResult<IReadOnlyList<MetadataMatch>>([]); })]);

        var result = await service.SearchAsync("   ");

        Assert.False(appelle);
        Assert.Empty(result.Matches);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task SearchAsync_FournisseurEnPanneNeBloquePasLesAutres()
    {
        var service = new MetadataSearchService(
        [
            new FakeProvider("Bon fournisseur", _ => Task.FromResult<IReadOnlyList<MetadataMatch>>([Match("Bon fournisseur", "Livre")])),
            new FakeProvider("Mauvais fournisseur", _ => throw new HttpRequestException("erreur réseau"))
        ]);

        var result = await service.SearchAsync("dune");

        Assert.Single(result.Matches);
        var erreur = Assert.Single(result.Errors);
        Assert.Contains("Mauvais fournisseur", erreur);
        Assert.Contains("erreur réseau", erreur);
    }

    [Fact]
    public async Task SearchAsync_DelaiDepasseEstSignaleCommeTel()
    {
        var service = new MetadataSearchService(
            [new FakeProvider("Lent", _ => throw new OperationCanceledException())]);

        var result = await service.SearchAsync("dune");

        Assert.Empty(result.Matches);
        var erreur = Assert.Single(result.Errors);
        Assert.Contains("délai", erreur, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SearchAsync_BilanParFournisseurAvecComptesEtErreurs()
    {
        var service = new MetadataSearchService(
        [
            new FakeProvider("Bon fournisseur", _ => Task.FromResult<IReadOnlyList<MetadataMatch>>(
                [Match("Bon fournisseur", "Livre A"), Match("Bon fournisseur", "Livre B")])),
            new FakeProvider("Mauvais fournisseur", _ => throw new HttpRequestException("erreur réseau"))
        ]);

        var result = await service.SearchAsync("dune");

        Assert.Equal(2, result.PerProvider.Count);

        var bon = result.PerProvider.Single(status => status.ProviderName == "Bon fournisseur");
        Assert.Equal(2, bon.MatchCount);
        Assert.Null(bon.Error);

        var mauvais = result.PerProvider.Single(status => status.ProviderName == "Mauvais fournisseur");
        Assert.Equal(0, mauvais.MatchCount);
        Assert.Equal("erreur réseau", mauvais.Error);
    }

    [Fact]
    public async Task SearchAsync_FournisseurSansResultatEstCompteAZero()
    {
        var service = new MetadataSearchService(
            [new FakeProvider("Fourmi", _ => Task.FromResult<IReadOnlyList<MetadataMatch>>([]))]);

        var result = await service.SearchAsync("titre inexistant");

        var statut = Assert.Single(result.PerProvider);
        Assert.Equal(0, statut.MatchCount);
        Assert.Null(statut.Error);
        Assert.Empty(result.Errors);
    }
}