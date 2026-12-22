using KoboLibrary.Services;
using Xunit;

namespace KoboLibrary.Tests;

public class EpubImportServiceTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "kobolibrary-import-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private string SourceFolder => Path.Combine(_tempDirectory, "source");

    private LibraryService CreateService() => new(Path.Combine(_tempDirectory, "library"));

    private string WriteEpub(string fileName, byte[] content)
    {
        Directory.CreateDirectory(SourceFolder);
        var path = Path.Combine(SourceFolder, fileName);
        File.WriteAllBytes(path, content);
        return path;
    }

    [Fact]
    public void ListEpubFiles_TrieEtIgnoreLesNonEpub()
    {
        Directory.CreateDirectory(SourceFolder);
        File.WriteAllBytes(Path.Combine(SourceFolder, "b.epub"), EpubBuilder.BuildBook("B", "uid-b"));
        File.WriteAllBytes(Path.Combine(SourceFolder, "a.epub"), EpubBuilder.BuildBook("A", "uid-a"));
        File.WriteAllText(Path.Combine(SourceFolder, "notes.txt"), "pas un EPUB");
        Directory.CreateDirectory(Path.Combine(SourceFolder, "sous-dossier"));
        File.WriteAllBytes(Path.Combine(SourceFolder, "sous-dossier", "c.epub"), EpubBuilder.BuildBook("C", "uid-c"));

        var files = EpubImportService.ListEpubFiles(SourceFolder);

        Assert.Equal(
            new[] { "a.epub", "b.epub" },
            files.Select(Path.GetFileName));
    }

    [Fact]
    public void ListEpubFiles_DossierAbsentLeveDirectoryNotFound()
    {
        var absent = Path.Combine(_tempDirectory, "absent");
        Assert.Throws<DirectoryNotFoundException>(() => EpubImportService.ListEpubFiles(absent));
    }

    [Fact]
    public async Task ImportFilesAsync_ImporteLesEpubsAvecLeursMetadonnees()
    {
        var service = CreateService();
        var import = new EpubImportService(service);
        var files = new[]
        {
            WriteEpub("roman-a.epub", EpubBuilder.BuildBook("Roman A", "uid-a")),
            WriteEpub("roman-b.epub", EpubBuilder.BuildBook("Roman B", "uid-b"))
        };

        var report = await import.ImportFilesAsync(files);

        Assert.Empty(report.Failures);
        Assert.Empty(report.Ignored);
        Assert.Equal(2, report.Books.Count);
        Assert.Contains(report.Books, b => b.Title == "Roman A" && b.Author == "Auteur Un");
        Assert.Contains(report.Books, b => b.Title == "Roman B");

        // Persistance SQLite : les ouvrages sont relus avec leurs métadonnées.
        var persisted = service.Books.GetAll();
        Assert.Equal(2, persisted.Count);
        Assert.All(persisted, b => Assert.False(string.IsNullOrEmpty(b.ContentHash)));

        // Les fichiers sources sont préservés (règle : import = copie).
        Assert.All(files, f => Assert.True(File.Exists(f)));
    }

    [Fact]
    public async Task ImportConcurrentDeuxInstances_MemeContenu_UnSeulLivre()
    {
        // Import manuel et watcher utilisent chacun leur instance : le
        // sémaphore partagé doit sérialiser la détection de doublons.
        var service = CreateService();
        var file = WriteEpub("concurrent.epub", EpubBuilder.BuildBook("Concurrent", "uid-concurrent"));
        var first = new EpubImportService(service);
        var second = new EpubImportService(service);

        var reports = await Task.WhenAll(
            first.ImportFilesAsync([file]),
            second.ImportFilesAsync([file]));

        Assert.Single(service.Books.GetAll());
        Assert.Equal(1, reports.Sum(r => r.Books.Count));
        Assert.Equal(1, reports.Sum(r => r.Ignored.Count));
    }

    [Fact]
    public void ImportFiles_MemeContenuDeuxFois_IgnoreLeDoublon()
    {
        var service = CreateService();
        var import = new EpubImportService(service);
        var contenu = EpubBuilder.BuildBook("Roman unique", "uid-unique");
        var premier = WriteEpub("unique.epub", contenu);
        var second = WriteEpub("unique-copie.epub", contenu);

        var report = import.ImportFiles(new[] { premier, second });

        Assert.Single(report.Books);
        Assert.Equal(new[] { "unique-copie.epub" }, report.Ignored);
        Assert.Empty(report.Failures);

        // Rien de copié pour le doublon ; le premier est bien dans la bibliothèque.
        Assert.False(File.Exists(Path.Combine(service.LibraryRoot, "unique-copie.epub")));
        Assert.True(File.Exists(Path.Combine(service.LibraryRoot, "unique.epub")));
        Assert.Single(service.Books.GetAll());
    }

    [Fact]
    public void ImportFiles_ConserveLisbnDeclareDansLopf()
    {
        var service = CreateService();
        var import = new EpubImportService(service);
        var opf = """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf"
                     xmlns:dc="http://purl.org/dc/elements/1.1/"
                     xmlns:opf="http://www.idpf.org/2007/opf"
                     version="3.0" unique-identifier="uid">
              <metadata>
                <dc:identifier id="uid">urn:uuid:isbn-import-test</dc:identifier>
                <dc:identifier id="isbn" opf:scheme="ISBN">9780000000002</dc:identifier>
                <dc:title>Livre avec ISBN</dc:title>
                <dc:creator>Auteur ISBN</dc:creator>
                <dc:language>fr</dc:language>
              </metadata>
              <manifest/>
              <spine/>
            </package>
            """;
        var file = WriteEpub("isbn.epub", EpubBuilder.Build(opfContent: opf));

        var report = import.ImportFiles([file]);

        var book = Assert.Single(report.Books);
        Assert.Equal("9780000000002", book.Isbn);
        var persisted = Assert.Single(service.Books.GetAll());
        Assert.Equal("9780000000002", persisted.Isbn);
    }

    [Fact]
    public void ImportFiles_FichierCorrompu_EchoueSansBloquerLesAutresEtSansOrphelin()
    {
        var service = CreateService();
        var import = new EpubImportService(service);
        var valide = WriteEpub("valide.epub", EpubBuilder.BuildBook("Valide", "uid-valide"));
        Directory.CreateDirectory(SourceFolder);
        var corrompu = Path.Combine(SourceFolder, "corrompu.epub");
        File.WriteAllText(corrompu, "ceci n'est pas une archive EPUB");

        var report = import.ImportFiles(new[] { corrompu, valide });

        Assert.Single(report.Books);
        Assert.Single(report.Failures);
        Assert.Contains("corrompu.epub", report.Failures[0]);

        // La copie orpheline du fichier corrompu a été retirée de la bibliothèque.
        Assert.False(File.Exists(Path.Combine(service.LibraryRoot, "corrompu.epub")));
        Assert.True(File.Exists(corrompu)); // la source est intacte
        Assert.Single(service.Books.GetAll());
    }
}