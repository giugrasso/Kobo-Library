using System.IO;
using System.IO.Compression;
using System.Text;
using KoboLibrary.Models;
using KoboLibrary.Services.Epub;
using Xunit;

namespace KoboLibrary.Tests;

public class EpubMetadataWriterTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-epub-writer-" + Guid.NewGuid().ToString("N"));

    public EpubMetadataWriterTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    // PNG 1×1 valide (utilisable aussi pour les tests de rendu de couverture).
    public static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl2nS8AAAAASUVORK5CYII=");

    public static readonly byte[] OldJpegCover = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01];

    private string WriteFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static byte[] BuildEpubWithCover(Action<ZipArchive>? extra = null, string? opf = null) =>
        EpubBuilder.Build(opfContent: opf, extraEntries: zip =>
        {
            EpubBuilder.AddBinaryEntry(zip, "OEBPS/cover.jpg", OldJpegCover);
            EpubBuilder.AddEntry(zip, "OEBPS/chapter.xhtml",
                "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body>Chapitre conservé</body></html>");
            extra?.Invoke(zip);
        });

    [Fact]
    public void ReecritMetadonneesEtCouvertureDansUneNouvelleArchive()
    {
        var source = WriteFile("source.epub", BuildEpubWithCover());
        var destination = Path.Combine(_root, "destination.epub");
        var book = new Book
        {
            Title = "Titre corrigé",
            Author = "Auteur A, Auteur B",
            Series = "Saga",
            VolumeNumber = "2",
            Isbn = "9782290353431",
            Language = "fr",
            Publisher = "Éditeur Local",
            PublishedDate = "2024",
            Description = "Description locale",
        };

        new EpubMetadataWriter().Rewrite(source, destination, book, TinyPng);

        var meta = new EpubService().ReadMetadata(destination);
        Assert.Equal("Titre corrigé", meta.Title);
        Assert.Equal(new[] { "Auteur A", "Auteur B" }, meta.Authors);
        Assert.Equal("Saga", meta.Series);
        Assert.Equal("2", meta.VolumeNumber);
        Assert.Equal("9782290353431", meta.Isbn);
        Assert.Equal("fr", meta.Language);
        Assert.Equal("Éditeur Local", meta.Publisher);
        Assert.Equal("2024", meta.PublishedDate);
        Assert.Equal("Description locale", meta.Description);
        Assert.Equal(TinyPng, meta.CoverImage);

        // Source intacte.
        var sourceMeta = new EpubService().ReadMetadata(source);
        Assert.Equal("Titre de test", sourceMeta.Title);
        Assert.Equal(OldJpegCover, sourceMeta.CoverImage);

        // Archive conforme : mimetype en premier, non compressé, ressource
        // supplémentaire conservée.
        using var zip = ZipFile.OpenRead(destination);
        Assert.Equal("mimetype", zip.Entries[0].FullName);
        Assert.Equal(0, zip.Entries[0].Length > 0 ? zip.Entries[0].CompressedLength - zip.Entries[0].Length : 0);
        Assert.Contains(zip.Entries, e => e.FullName == "OEBPS/chapter.xhtml");
        using var reader = new StreamReader(zip.GetEntry("mimetype")!.Open(), Encoding.ASCII);
        Assert.Equal("application/epub+zip", reader.ReadToEnd());
        // OPF standard : pas de préfixe opf: sur les éléments (<metadata>, <meta>…).
        var opfEntry = zip.Entries.First(e => e.FullName.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
        using var opfReader = new StreamReader(opfEntry.Open(), Encoding.UTF8);
        var opfText = opfReader.ReadToEnd();
        Assert.DoesNotContain("<opf:", opfText);
        Assert.Contains("<metadata", opfText);
    }

    [Fact]
    public void SansCouvertureFournieConserveLaCouvertureExistante()
    {
        var source = WriteFile("source.epub", BuildEpubWithCover());
        var destination = Path.Combine(_root, "destination.epub");
        var book = new Book { Title = "Nouveau titre", Author = "Auteur Un", Language = "fr" };

        new EpubMetadataWriter().Rewrite(source, destination, book, coverData: null);

        var meta = new EpubService().ReadMetadata(destination);
        Assert.Equal("Nouveau titre", meta.Title);
        Assert.Equal(OldJpegCover, meta.CoverImage);
    }

    [Fact]
    public void AjouteUneCouvertureAbsenteDuManifeste()
    {
        var opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">urn:uuid:sans-couverture</dc:identifier>
                <dc:title>Ancien titre</dc:title>
                <dc:creator>Auteur</dc:creator>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var source = WriteFile("sans-cover.epub", EpubBuilder.Build(opfContent: opf));
        var destination = Path.Combine(_root, "avec-cover.epub");
        var book = new Book { Title = "Avec couverture", Author = "Auteur" };

        new EpubMetadataWriter().Rewrite(source, destination, book, TinyPng);

        var meta = new EpubService().ReadMetadata(destination);
        Assert.Equal("Avec couverture", meta.Title);
        Assert.Equal(TinyPng, meta.CoverImage);
        Assert.Equal("image/png", meta.CoverMimeType);
    }

    [Fact]
    public void SourceSansContainerLeveEpubFormatException()
    {
        var source = WriteFile("invalide.epub",
            EpubBuilder.Build(includeContainer: false));
        var destination = Path.Combine(_root, "dest.epub");

        Assert.Throws<EpubFormatException>(() =>
            new EpubMetadataWriter().Rewrite(source, destination, new Book(), null));
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void ValeurVideOuPlaceholderNEffacePasLeChampExistant()
    {
        var source = WriteFile("source.epub", BuildEpubWithCover());
        var destination = Path.Combine(_root, "destination.epub");
        var book = new Book
        {
            Title = "Titre valide",
            Author = Book.PlaceholderAuthor,
            Series = "",
            Language = "",
        };

        new EpubMetadataWriter().Rewrite(source, destination, book, coverData: null);

        var meta = new EpubService().ReadMetadata(destination);
        Assert.Equal("Titre valide", meta.Title);
        Assert.Equal(new[] { "Auteur Un" }, meta.Authors); // placeholder ignoré
    }
}
