using KoboLibrary.Services.Metadata;
using Xunit;

namespace KoboLibrary.Tests;

public class OpenLibraryProviderTests
{
    private const string FullResponse = """
        {
          "numFound": 2,
          "docs": [
            {
              "key": "/works/OL45804W",
              "title": "Dune",
              "author_name": ["Frank Herbert"],
              "first_publish_year": 1965,
              "publisher": ["Chilton Books", "ACE Books"],
              "isbn": ["0441013597", "9780441013593", "pas-un-isbn"],
              "language": ["eng"]
            },
            {
              "key": "/works/OL1W",
              "title": "Fiche minimaliste"
            }
          ]
        }
        """;

    [Fact]
    public void ParseSearchResults_Complet()
    {
        var matches = OpenLibraryProvider.ParseSearchResults(FullResponse);

        Assert.Equal(2, matches.Count);
        var match = matches[0];
        Assert.Equal("Open Library", match.Provider);
        Assert.Equal("Dune", match.Title);
        Assert.Equal(new[] { "Frank Herbert" }, match.Authors);
        Assert.Equal("Chilton Books", match.Publisher);  // premier éditeur déclaré
        Assert.Equal("1965", match.PublishedDate);       // année de première publication en texte
        Assert.Equal("eng", match.Language);
        Assert.Equal("9780441013593", match.Isbn);       // ISBN-13 valide préféré
        Assert.Null(match.Description);                  // la recherche ne renvoie pas de description
    }

    [Fact]
    public void ParseSearchResults_ChampsAbsentsRetournentNull()
    {
        var matches = OpenLibraryProvider.ParseSearchResults(FullResponse);

        var minimal = matches[1];
        Assert.Equal("Fiche minimaliste", minimal.Title);
        Assert.Empty(minimal.Authors);
        Assert.Null(minimal.Publisher);
        Assert.Null(minimal.PublishedDate);
        Assert.Null(minimal.Language);
        Assert.Null(minimal.Isbn);
    }

    [Fact]
    public void ParseSearchResults_SansDocsRetourneUneListeVide()
    {
        Assert.Empty(OpenLibraryProvider.ParseSearchResults("""{"numFound": 0}"""));
    }

    [Fact]
    public void BuildSearchUrl_RequeteIsbnUtiliseLePrefixeIsbn()
    {
        var url = OpenLibraryProvider.BuildSearchUrl("9780441013593");

        Assert.StartsWith("https://openlibrary.org/search.json?", url);
        Assert.Contains("q=isbn%3A9780441013593", url);
        Assert.Contains("limit=20", url);
        Assert.Contains("fields=", url);
    }

    [Fact]
    public void BuildSearchUrl_RequeteTexteLibreEstEchoappee()
    {
        var url = OpenLibraryProvider.BuildSearchUrl("Dune Herbert");

        Assert.Contains("q=Dune%20Herbert", url);
    }
}