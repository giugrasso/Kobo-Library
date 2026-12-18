using System.Net;
using System.Text.Json;
using KoboLibrary.Services.Metadata;
using Xunit;

namespace KoboLibrary.Tests;

public class GoogleBooksProviderTests
{
    private const string FullResponse = """
        {
          "totalItems": 2,
          "items": [
            {
              "kind": "volume",
              "volumeInfo": {
                "title": "Dune",
                "authors": ["Frank Herbert"],
                "publisher": "ACE Books",
                "publishedDate": "1990-08-01",
                "description": "Une épopée sur la planète Arrakeen.",
                "language": "en",
                "industryIdentifiers": [
                  { "type": "ISBN_10", "identifier": "0441013597" },
                  { "type": "ISBN_13", "identifier": "9780441013593" }
                ],
                "imageLinks": {
                  "thumbnail": "http://books.google.com/books/content?id=Dune&zoom=1"
                }
              }
            },
            {
              "kind": "volume",
              "volumeInfo": { "title": "Volume minimal" }
            },
            { "kind": "volume", "id": "sans-volumeInfo" }
          ]
        }
        """;

    [Fact]
    public void ParseSearchResults_Complet()
    {
        var matches = GoogleBooksProvider.ParseSearchResults(FullResponse);

        Assert.Equal(2, matches.Count); // l'item sans volumeInfo est ignoré
        var match = matches[0];
        Assert.Equal("Google Books", match.Provider);
        Assert.Equal("Dune", match.Title);
        Assert.Equal(new[] { "Frank Herbert" }, match.Authors);
        Assert.Equal("ACE Books", match.Publisher);
        Assert.Equal("1990-08-01", match.PublishedDate);
        Assert.Equal("Une épopée sur la planète Arrakeen.", match.Description);
        Assert.Equal("en", match.Language);
        Assert.Equal("9780441013593", match.Isbn); // ISBN-13 préféré à l'ISBN-10
        // Miniature Google en http remontée en https.
        Assert.Equal("https://books.google.com/books/content?id=Dune&zoom=1", match.CoverImageUrl);
    }

    [Fact]
    public void ParseSearchResults_ChampsAbsentsRetournentNull()
    {
        var matches = GoogleBooksProvider.ParseSearchResults(FullResponse);

        var minimal = matches[1];
        Assert.Equal("Volume minimal", minimal.Title);
        Assert.Empty(minimal.Authors);
        Assert.Null(minimal.Publisher);
        Assert.Null(minimal.PublishedDate);
        Assert.Null(minimal.Description);
        Assert.Null(minimal.Language);
        Assert.Null(minimal.Isbn);
        Assert.Null(minimal.CoverImageUrl); // pas de « imageLinks »
        Assert.Null(minimal.VolumeNumber);  // pas de « seriesInfo »
        Assert.Null(minimal.SeriesId);
    }

    [Fact]
    public void ParseSearchResults_PrefereLaPlusGrandeMiniatureAnnoncee()
    {
        var json = """
            { "items": [ { "volumeInfo": { "title": "Dune",
              "imageLinks": {
                "thumbnail": "http://books.google.com/t",
                "medium": "http://books.google.com/m",
                "large": "http://books.google.com/l"
              } } } ] }
            """;

        var match = Assert.Single(GoogleBooksProvider.ParseSearchResults(json));

        Assert.Equal("https://books.google.com/l", match.CoverImageUrl);
    }

    [Fact]
    public void ParseSearchResults_SerieAnnoncee()
    {
        var json = """
            { "items": [ { "volumeInfo": { "title": "Le Messie de Dune",
              "seriesInfo": {
                "bookDisplayNumber": "3",
                "volumeSeries": [ { "orderNumber": 3, "seriesId": "SER123", "seriesBookType": "ROAD" } ]
              } } } ] }
            """;

        var match = Assert.Single(GoogleBooksProvider.ParseSearchResults(json));

        Assert.Equal("3", match.VolumeNumber); // « bookDisplayNumber » (affichage)
        Assert.Equal("SER123", match.SeriesId);
    }

    [Fact]
    public void ParseSearchResults_SerieSansNumeroDAffichageUtiliseLOrdre()
    {
        var json = """
            { "items": [ { "volumeInfo": { "title": "Fondation",
              "seriesInfo": { "volumeSeries": [ { "orderNumber": 2, "seriesId": "SER456" } ] } } } ] }
            """;

        var match = Assert.Single(GoogleBooksProvider.ParseSearchResults(json));

        Assert.Equal("2", match.VolumeNumber); // repli sur « orderNumber »
        Assert.Equal("SER456", match.SeriesId);
    }

    [Theory]
    [InlineData("""{"title": "Dune"}""", "Dune")]                       // titre à la racine
    [InlineData("""{"series": [{"title": "Fondation"}]}""", "Fondation")] // repli tableau « series »
    [InlineData("""{"kind": "books#series"}""", null)]                   // pas de titre
    [InlineData("""{"title": "   "}""", null)]                           // titre vide → null
    public void ParseSeriesTitle_ExtraitLeTitreOuNull(string json, string? expected)
    {
        Assert.Equal(expected, GoogleBooksProvider.ParseSeriesTitle(json));
    }

    [Fact]
    public void ParseSearchResults_SansItemsRetourneUneListeVide()
    {
        Assert.Empty(GoogleBooksProvider.ParseSearchResults("""{"totalItems": 0}"""));
    }

    [Fact]
    public void ParseSearchResults_JsonInvalideLeveUneException()
    {
        // JsonDocument.Parse lève JsonReaderException (sous-classe de JsonException).
        Assert.ThrowsAny<JsonException>(() => GoogleBooksProvider.ParseSearchResults("pas du json"));
    }

    [Fact]
    public void BuildSearchUrl_RequeteIsbnUtiliseLePrefixeIsbn()
    {
        var url = GoogleBooksProvider.BuildSearchUrl("978-0-441-01359-3");

        Assert.StartsWith("https://www.googleapis.com/books/v1/volumes?", url);
        Assert.Contains("q=isbn%3A9780441013593", url);
        Assert.Contains("maxResults=20", url);
    }

    [Fact]
    public void BuildSearchUrl_RequeteTexteLibreEstEchoappee()
    {
        var url = GoogleBooksProvider.BuildSearchUrl("Dune Herbert");

        Assert.Contains("q=Dune%20Herbert", url);
    }

    [Fact]
    public void BuildSearchUrl_AvecCleApiAjouteLeParametreKey()
    {
        var url = GoogleBooksProvider.BuildSearchUrl("Dune", "AIzaSyTest123");

        Assert.Contains("&key=AIzaSyTest123", url);
    }

    [Fact]
    public void BuildSearchUrl_SansCleApiNeContientPasKey()
    {
        var url = GoogleBooksProvider.BuildSearchUrl("Dune");

        Assert.DoesNotContain("key=", url);
    }

    // ---- Messages d'erreur HTTP (quota anonyme de Google Books = 429) ----

    [Fact]
    public void DescribeHttpError_429MentionneLeQuotaEtLeDelai()
    {
        var message = GoogleBooksProvider.DescribeHttpError((HttpStatusCode)429, retryAfterSeconds: 90);

        Assert.Contains("429", message);
        Assert.Contains("quota", message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("90", message);
        Assert.Contains("clé API", message);
        Assert.Contains("Paramètres", message);
    }

    [Fact]
    public void DescribeHttpError_429SansDelaiResteExplicite()
    {
        var message = GoogleBooksProvider.DescribeHttpError((HttpStatusCode)429);

        Assert.Contains("429", message);
        Assert.Contains("clé API", message);
        Assert.DoesNotContain("seconde", message);
    }

    // ---- Résolution de la clé (base SQLite puis variable d'environnement) ----

    [Fact]
    public void ResolveApiKey_CleEnBasePrimeSurEnvironnement()
    {
        Assert.Equal("cle-base", GoogleBooksProvider.ResolveApiKey("cle-base", "cle-env"));
    }

    [Fact]
    public void ResolveApiKey_CleEnBaseVideRetombeSurEnvironnement()
    {
        Assert.Equal("cle-env", GoogleBooksProvider.ResolveApiKey("   ", "cle-env"));
    }

    [Fact]
    public void ResolveApiKey_EstEchoappeeEtTrimmee()
    {
        Assert.Equal("cle-base", GoogleBooksProvider.ResolveApiKey("  cle-base  ", null));
    }

    [Fact]
    public void ResolveApiKey_AucuneSourceRetourneNull()
    {
        Assert.Null(GoogleBooksProvider.ResolveApiKey(null, " "));
    }

    [Fact]
    public void DescribeHttpError_403MentionneLaCleApi()
    {
        var message = GoogleBooksProvider.DescribeHttpError(HttpStatusCode.Forbidden);

        Assert.Contains("403", message);
        Assert.Contains("clé API", message);
    }

    [Fact]
    public void DescribeHttpError_AutreCodeMentionneLeCode()
    {
        var message = GoogleBooksProvider.DescribeHttpError(HttpStatusCode.ServiceUnavailable);

        Assert.Contains("503", message);
    }
}