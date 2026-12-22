using KoboLibrary.Models;
using KoboLibrary.Services;
using Xunit;

namespace KoboLibrary.Tests;

public class LibraryServiceTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "kobolibrary-lib-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private LibraryService CreateService() => new(_tempDirectory);

    private string CreateSourceEpub(string fileName, string content = "contenu EPUB fictif")
    {
        Directory.CreateDirectory(_tempDirectory);
        var path = Path.Combine(_tempDirectory, "source", fileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void ImportEpubCopieLeFichierDansLaBibliotheque()
    {
        var source = CreateSourceEpub("roman.epub");
        var service = CreateService();

        var imported = service.ImportEpub(source);
        var destination = imported.Path;

        Assert.Equal(Path.Combine(service.LibraryRoot, "roman.epub"), destination);
        Assert.True(File.Exists(destination));
        Assert.True(File.Exists(source)); // la source est préservée
        // L'empreinte retournée correspond au contenu du fichier copié.
        Assert.Equal(LibraryService.ComputeSha256(destination), imported.ContentHash);
    }

    [Fact]
    public void ImportEpubNeJamaisEcraserRenommeAutomatiquement()
    {
        var source = CreateSourceEpub("doublon.epub", "version 1");
        var service = CreateService();

        var premier = service.ImportEpub(source).Path;
        File.WriteAllText(source, "version 2");
        var second = service.ImportEpub(source).Path;

        Assert.Equal(Path.Combine(service.LibraryRoot, "doublon.epub"), premier);
        Assert.Equal(Path.Combine(service.LibraryRoot, "doublon (2).epub"), second);
        Assert.Equal("version 1", File.ReadAllText(premier));
        Assert.Equal("version 2", File.ReadAllText(second));
    }

    [Fact]
    public void ImportEpubFichierIntrouvableLeveFileNotFound()
    {
        var service = CreateService();
        var path = Path.Combine(_tempDirectory, "absent.epub");

        Assert.Throws<FileNotFoundException>(() => service.ImportEpub(path));
    }

    [Fact]
    public void ImportEpubMemeContenuDejaImporteLeveDuplicateBookException()
    {
        var service = CreateService();
        var source = CreateSourceEpub("roman.epub");
        var copied = service.ImportEpub(source);

        // Un ouvrage en base avec cette empreinte (flux réel : MainWindow ajoute
        // le livre après l'import) — le même contenu sous un autre nom est refusé.
        service.Books.Add(new Book { Title = "Roman déjà là", FilePath = copied.Path, ContentHash = copied.ContentHash });

        var renamed = CreateSourceEpub("autre-nom.epub", File.ReadAllText(source));

        var exception = Assert.Throws<DuplicateBookException>(() => service.ImportEpub(renamed));

        Assert.Equal("Roman déjà là", exception.ExistingBookTitle);
        Assert.Contains("Roman déjà là", exception.Message);
        // Rien n'a été copié dans la bibliothèque.
        Assert.False(File.Exists(Path.Combine(service.LibraryRoot, "autre-nom.epub")));
    }

    [Fact]
    public void ImportEpubDoublonDetecteLesLivresImportesAvantLaMigrationV4()
    {
        var service = CreateService();
        var source = CreateSourceEpub("ancienne.epub");

        // Livre pré-migration v4 : ligne en base SANS empreinte, fichier sur disque.
        service.Books.Add(new Book { Title = "Livre ancien", FilePath = source });

        // Le même contenu, renommé : l'empreinte du livre ancien est calculée
        // à la volée (backfill) → doublon détecté.
        var renamed = CreateSourceEpub("copie-renommee.epub", File.ReadAllText(source));

        Assert.Throws<DuplicateBookException>(() => service.ImportEpub(renamed));

        // L'empreinte a été persistée sur le livre existant.
        var loaded = Assert.Single(service.Books.GetAll());
        Assert.Equal(LibraryService.ComputeSha256(source), loaded.ContentHash);
    }

    [Fact]
    public void SaveCoverEcritAvecExtensionSelonMimeType()
    {
        var service = CreateService();
        var epubPath = Path.Combine(service.LibraryRoot, "livre.epub");
        File.WriteAllBytes(epubPath, [1, 2, 3]);
        var cover = new byte[] { 0x89, 0x50, 0x4E, 0x47 };

        var destination = service.SaveCover(epubPath, cover, "image/png");

        Assert.Equal(Path.Combine(service.CoversRoot, "livre.png"), destination);
        Assert.Equal(cover, File.ReadAllBytes(destination!));
    }

    [Fact]
    public void SaveCoverNeJamaisEcraserRenommeAutomatiquement()
    {
        var service = CreateService();
        var epubPath = Path.Combine(service.LibraryRoot, "livre.epub");
        File.WriteAllBytes(epubPath, [1]);

        var first = service.SaveCover(epubPath, [1, 2], "image/png");
        var second = service.SaveCover(epubPath, [3, 4], "image/png");

        Assert.Equal(Path.Combine(service.CoversRoot, "livre.png"), first);
        Assert.Equal(Path.Combine(service.CoversRoot, "livre (2).png"), second);
        Assert.Equal(new byte[] { 1, 2 }, File.ReadAllBytes(first!));
        Assert.Equal(new byte[] { 3, 4 }, File.ReadAllBytes(second!));
    }

    [Fact]
    public void SaveCoverSansDonneesRetourneNull()
    {
        var service = CreateService();
        var epubPath = Path.Combine(service.LibraryRoot, "sans-couverture.epub");
        File.WriteAllBytes(epubPath, [1]);

        Assert.Null(service.SaveCover(epubPath, null, "image/jpeg"));
        Assert.Null(service.SaveCover(epubPath, [], "image/jpeg"));
    }

    [Fact]
    public void LeDossierCoversEstCreeAuConstructeur()
    {
        var service = CreateService();

        Assert.True(Directory.Exists(service.CoversRoot));
    }

    [Fact]
    public void SaveDownloadedCover_EcritDansCoversAvecBonneExtension()
    {
        var service = CreateService();
        var data = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 9, 8, 7 };

        var destination = service.SaveDownloadedCover(data, "image/jpeg", "Dune");

        Assert.Equal(Path.Combine(service.CoversRoot, "Dune.jpg"), destination);
        Assert.Equal(data, File.ReadAllBytes(destination));
    }

    [Fact]
    public void SaveDownloadedCover_NJamaisEcrase_RenomageAutomatique()
    {
        var service = CreateService();
        var first = new byte[] { 1, 1, 1 };
        var second = new byte[] { 2, 2, 2 };

        var destination1 = service.SaveDownloadedCover(first, "image/png", "Dune");
        var destination2 = service.SaveDownloadedCover(second, "image/png", "Dune");

        Assert.Equal(Path.Combine(service.CoversRoot, "Dune.png"), destination1);
        Assert.Equal(Path.Combine(service.CoversRoot, "Dune (2).png"), destination2);
        Assert.Equal(first, File.ReadAllBytes(destination1)); // l'original reste intact
        Assert.Equal(second, File.ReadAllBytes(destination2));
    }

    [Fact]
    public void SaveDownloadedCover_SanitizesInvalidCharacters()
    {
        var service = CreateService();

        var destination = service.SaveDownloadedCover([1, 2], "image/jpeg", "Mon/Livre: Édité? 2024");

        var name = Path.GetFileName(destination);
        Assert.DoesNotContain('/', name);
        Assert.DoesNotContain(':', name);
        Assert.DoesNotContain('?', name);
        Assert.True(File.Exists(destination));
    }

    [Fact]
    public void SaveDownloadedCover_RejectsEmptyData()
    {
        var service = CreateService();

        Assert.Throws<ArgumentException>(() => service.SaveDownloadedCover([], "image/jpeg", "Dune"));
        Assert.Throws<ArgumentNullException>(() => service.SaveDownloadedCover(null!, "image/jpeg", "Dune"));
    }

    [Fact]
    public void LeServiceExposseUnDepotDeLivresFonctionnelDansLaBibliotheque()
    {
        var service = CreateService();

        Assert.Equal(Path.Combine(service.LibraryRoot, "library.db"), service.DatabasePath);

        service.Books.Add(new Book { Title = "Livre persisté", FilePath = Path.Combine(service.LibraryRoot, "x.epub") });

        var loaded = Assert.Single(service.Books.GetAll());
        Assert.Equal("Livre persisté", loaded.Title);
    }
}