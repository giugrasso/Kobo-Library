using KoboLibrary.Models;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Valide la partie pure de <see cref="MetadataResultRow"/> (filtre des
/// schémas d'URL d'aperçu et non-chargement en l'absence d'URL). Le
/// téléchargement asynchrone lui-même (HttpClient + décodage WPF) est non
/// testable hors interface.
/// </summary>
public class MetadataResultRowTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("pas une url")]
    [InlineData("ftp://covers.openlibrary.org/b/id/42-M.jpg")]
    [InlineData("file:///C:/temp/cover.jpg")]
    public void IsPreviewableCoverUrl_RejecteVideOuHorsHttp(string? url) =>
        Assert.False(MetadataResultRow.IsPreviewableCoverUrl(url));

    [Theory]
    [InlineData("http://books.google.com/books/content?id=X&img=1")]
    [InlineData("https://covers.openlibrary.org/b/id/14124148-M.jpg")]
    public void IsPreviewableCoverUrl_AccepteHttpEtHttps(string url) =>
        Assert.True(MetadataResultRow.IsPreviewableCoverUrl(url));

    [Fact]
    public void Constructeur_SansUrlAnnoncee_NeChargeAucuneCouverture()
    {
        var row = new MetadataResultRow(new MetadataMatch { Provider = "Test" });

        Assert.Null(row.Cover);
        Assert.Equal("Test", row.Match.Provider);
    }

    [Fact]
    public void Constructeur_UrlHorsHttp_NeChargeAucuneCouverture()
    {
        // file:// est rejeté avant toute requête : Cover reste null.
        var row = new MetadataResultRow(
            new MetadataMatch { Provider = "Test", CoverImageUrl = "file:///C:/temp/cover.jpg" });

        Assert.Null(row.Cover);
    }
}