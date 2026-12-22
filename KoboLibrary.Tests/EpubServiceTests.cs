using KoboLibrary.Services.Epub;
using KoboLibrary.Tests;
using Xunit;

namespace KoboLibrary.Tests;

public class EpubServiceTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "kobolibrary-tests-" + Guid.NewGuid().ToString("N"));

    private readonly EpubService _service = new();

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private string WriteEpub(byte[] content, string fileName = "livre.epub")
    {
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void ReadMetadata_Opf3LitTitresAuteursLangueIdentifiantEtCouverture()
    {
        var coverBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0x01 };
        var path = WriteEpub(EpubBuilder.Build(
            extraEntries: a => EpubBuilder.AddBinaryEntry(a, "OEBPS/cover.jpg", coverBytes)));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal("Titre de test", metadata.Title);
        Assert.Equal(["Auteur Un"], metadata.Authors);
        Assert.Equal("fr", metadata.Language);
        Assert.Equal("urn:uuid:11111111-2222-3333-4444-555555555555", metadata.Identifier);
        Assert.Equal(coverBytes, metadata.CoverImage);
        Assert.Equal("image/jpeg", metadata.CoverMimeType);
    }

    [Fact]
    public void ReadMetadata_AuteursMultiplesTousRetournes()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Livre multi-auteurs</dc:title>
                <dc:creator>Premier Auteur</dc:creator>
                <dc:creator>Deuxième Auteur</dc:creator>
                <dc:creator>Troisième Auteur</dc:creator>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal(
            ["Premier Auteur", "Deuxième Auteur", "Troisième Auteur"],
            metadata.Authors);
    }

    [Fact]
    public void ReadMetadata_AuteurDupliqueDansLOpfDeduplique()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Livre à auteurs en double</dc:title>
                <dc:creator>Lisa Jewell</dc:creator>
                <dc:creator>Lisa Jewell</dc:creator>
                <dc:creator>Autre Auteur</dc:creator>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal(["Lisa Jewell", "Autre Auteur"], metadata.Authors);
    }

    [Fact]
    public void ReadMetadata_SerieEpub3AvecPositionDuTome()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Tome deux</dc:title>
                <meta property="belongs-to-collection" id="serie1">Fondation</meta>
                <meta refines="#serie1" property="collection-type">series</meta>
                <meta refines="#serie1" property="group-position">2</meta>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal("Fondation", metadata.Series);
        Assert.Equal("2", metadata.VolumeNumber);
    }

    [Fact]
    public void ReadMetadata_SerieCalibreEnCasDeRepli()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="2.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Ancien livre</dc:title>
                <meta name="calibre:series">Série Calibre</meta>
                <meta name="calibre:series_index">3.5</meta>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal("Série Calibre", metadata.Series);
        Assert.Equal("3.5", metadata.VolumeNumber);
    }

    [Fact]
    public void ReadMetadata_SerieCalibreViaAttributContent()
    {
        // Forme réellement produite par Calibre : attribut content.
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="2.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Livre Calibre</dc:title>
                <meta name="calibre:series" content="Série Contenu"/>
                <meta name="calibre:series_index" content="2"/>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal("Série Contenu", metadata.Series);
        Assert.Equal("2", metadata.VolumeNumber);
    }

    [Fact]
    public void ReadMetadata_CouvertureEpub2ViaMetaNameCover()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="2.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Livre EPUB 2</dc:title>
                <meta name="cover" content="couverture"/>
              </metadata>
              <manifest>
                <item id="couverture" href="images/couverture.png" media-type="image/png"/>
              </manifest>
              <spine/>
            </package>
            """;
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var path = WriteEpub(EpubBuilder.Build(
            opfContent: opf,
            extraEntries: a => EpubBuilder.AddBinaryEntry(a, "OEBPS/images/couverture.png", png)));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal(png, metadata.CoverImage);
        Assert.Equal("image/png", metadata.CoverMimeType);
    }

    [Fact]
    public void ReadMetadata_CouvertureEpub2ViaIdCover()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="2.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Livre avec id cover</dc:title>
              </metadata>
              <manifest>
                <item id="cover" href="cover.jpeg" media-type="image/jpeg"/>
              </manifest>
              <spine/>
            </package>
            """;
        var jpg = new byte[] { 0xFF, 0xD8 };
        var path = WriteEpub(EpubBuilder.Build(
            opfContent: opf,
            extraEntries: a => EpubBuilder.AddBinaryEntry(a, "OEBPS/cover.jpeg", jpg)));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal(jpg, metadata.CoverImage);
    }

    [Fact]
    public void ReadMetadata_HrefEncodeEtCasseDifferenteResolus()
    {
        // Le href déclare "Cover%20Image.JPG" alors que l'entrée réelle est
        // "oebps/cover image.jpg" : décodage URL et insensibilité à la casse requis.
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title>Chemin exotique</dc:title>
              </metadata>
              <manifest>
                <item id="coverimage" href="Cover%20Image.JPG" media-type="image/jpeg" properties="cover-image"/>
              </manifest>
              <spine/>
            </package>
            """;
        var bytes = new byte[] { 0x01, 0x02, 0x03 };
        var path = WriteEpub(EpubBuilder.Build(
            opfPath: "oebps/content.opf",
            opfContent: opf,
            extraEntries: a => EpubBuilder.AddBinaryEntry(a, "oebps/cover image.jpg", bytes)));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal(bytes, metadata.CoverImage);
    }

    [Fact]
    public void ReadMetadata_MetadonneesAbsentesRetourneDesNulls()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/"/>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Null(metadata.Title);
        Assert.Empty(metadata.Authors);
        Assert.Null(metadata.Series);
        Assert.Null(metadata.VolumeNumber);
        Assert.Null(metadata.CoverImage);
        Assert.Null(metadata.CoverMimeType);
    }

    [Fact]
    public void ReadMetadata_UniqueIdentifierPrioritaireSurLesAutres()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="isbn">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uuid">urn:uuid:aaaa</dc:identifier>
                <dc:identifier id="isbn">9782075123456</dc:identifier>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal("9782075123456", metadata.Identifier);
    }

    [Fact]
    public void ReadMetadata_IsbnExtraitDesIdentificatorsAvecScheme()
    {
        const string opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uuid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uuid">urn:uuid:bbbb</dc:identifier>
                <dc:identifier id="isbn1" scheme="ISBN">9782075123456</dc:identifier>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var path = WriteEpub(EpubBuilder.Build(opfContent: opf));

        var metadata = _service.ReadMetadata(path);

        Assert.Equal("urn:uuid:bbbb", metadata.Identifier);
        Assert.Equal("9782075123456", metadata.Isbn);
    }

    [Fact]
    public void ReadMetadata_PasDIsbnDeclareRetourneNull()
    {
        var path = WriteEpub(EpubBuilder.Build()); // OPF par défaut : identifiant urn:uuid sans scheme

        var metadata = _service.ReadMetadata(path);

        Assert.NotNull(metadata.Identifier);
        Assert.Null(metadata.Isbn);
    }

    [Fact]
    public void ReadMetadata_ArchiveInvalideLeveEpubFormatException()
    {
        var path = WriteEpub("ceci n'est pas un zip"u8.ToArray(), "invalide.epub");

        Assert.Throws<EpubFormatException>(() => _service.ReadMetadata(path));
    }

    [Fact]
    public void ReadMetadata_ContainerXmlAbsentLeveEpubFormatException()
    {
        var path = WriteEpub(EpubBuilder.Build(includeContainer: false));

        var exception = Assert.Throws<EpubFormatException>(() => _service.ReadMetadata(path));
        Assert.Contains("container.xml", exception.Message);
    }

    [Fact]
    public void ReadMetadata_OpfDeclareAbsentLeveEpubFormatException()
    {
        var path = WriteEpub(EpubBuilder.Build(
            opfPath: "OEBPS/content.opf",
            containerOpfFullPath: "OEBPS/absent.opf"));

        var exception = Assert.Throws<EpubFormatException>(() => _service.ReadMetadata(path));
        Assert.Contains("absent.opf", exception.Message);
    }

    [Fact]
    public void ReadMetadata_FichierIntrouvableLeveFileNotFound()
    {
        var path = Path.Combine(_tempDirectory, "n-existe-pas.epub");

        Assert.Throws<FileNotFoundException>(() => _service.ReadMetadata(path));
    }
}