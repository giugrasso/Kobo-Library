using System.Threading;
using KoboLibrary.Models;
using KoboLibrary.Services;
using Xunit;

namespace KoboLibrary.Tests;

public class EpubFolderWatcherTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "kobolibrary-watcher-tests-" + Guid.NewGuid().ToString("N"));

    // Accalmie et période de contrôle réduites pour que les tests restent rapides.
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(50);

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private string SourceFolder => Path.Combine(_tempDirectory, "source");

    private LibraryService CreateService() => new(Path.Combine(_tempDirectory, "library"));

    [Fact]
    public void UnNouveauFichierEstImporteApresAccalmie()
    {
        var service = CreateService();
        Directory.CreateDirectory(SourceFolder);
        using var watcher = new EpubFolderWatcher(service, null, Settle, Poll);

        using var signal = new ManualResetEventSlim();
        Book? importe = null;
        watcher.BookImported += book =>
        {
            importe = book;
            signal.Set();
        };

        watcher.Start(SourceFolder);
        File.WriteAllBytes(Path.Combine(SourceFolder, "roman.epub"),
            EpubBuilder.BuildBook("Roman surveillé", "uid-surveille"));

        Assert.True(signal.Wait(TimeSpan.FromSeconds(10)), "Aucun import automatique détecté.");
        Assert.NotNull(importe);
        Assert.Equal("Roman surveillé", importe!.Title);

        // Persistance : le livre est en base, une seule fois.
        var livre = Assert.Single(service.Books.GetAll());
        Assert.Equal("Roman surveillé", livre.Title);

        watcher.Stop();
        Assert.False(watcher.IsRunning);
        Assert.Null(watcher.FolderPath);
    }

    [Fact]
    public void LeScanInitialIgnoreLesDoublons()
    {
        var service = CreateService();
        Directory.CreateDirectory(SourceFolder);
        var path = Path.Combine(SourceFolder, "deja.epub");
        File.WriteAllBytes(path, EpubBuilder.BuildBook("Déjà là", "uid-deja"));

        // Le fichier est déjà dans la bibliothèque avant le démarrage du watcher.
        new EpubImportService(service).ImportOne(path);

        using var watcher = new EpubFolderWatcher(service, null, Settle, Poll);
        var reimporte = false;
        watcher.BookImported += _ => reimporte = true;

        watcher.Start(SourceFolder);
        Thread.Sleep(1500); // le scan initial a le temps d'être traité

        Assert.False(reimporte);
        Assert.Single(service.Books.GetAll());
    }

    [Fact]
    public void Start_DossierInexistantLeveDirectoryNotFound()
    {
        var service = CreateService();
        using var watcher = new EpubFolderWatcher(service, null, Settle, Poll);

        Assert.Throws<DirectoryNotFoundException>(
            () => watcher.Start(Path.Combine(_tempDirectory, "absent")));
    }
}