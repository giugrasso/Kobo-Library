using System.IO;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Epub;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

public class KoboMetadataCoverSyncTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-meta-cover-sync-" + Guid.NewGuid().ToString("N"));

    public KoboMetadataCoverSyncTests() => Directory.CreateDirectory(_root);

    private readonly List<IDisposable> _disposables = new();

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            try { disposable.Dispose(); }
            catch { /* nettoyage */ }
        }
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    private sealed class FakeReplacementWriter : IKoboReplacementWriter
    {
        public List<KoboReplacementRequest> Requests { get; } = new();
        public KoboReplacementOutcome ReplaceMetadata(KoboReplacementRequest request)
        {
            Requests.Add(request);
            return new KoboReplacementOutcome(true, "sync-test",
                "remplacement simulé", ["Title", "Attribution", "Series", "SeriesNumber"],
                [], "backup.sqlite", null, null);
        }
    }

    // Deux PNG 1×1 valides et distincts (décodables par WPF Imaging).
    private static readonly byte[] OldPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    private static readonly byte[] LocalPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static void ExecuteSql(string dbPath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private sealed record Fixture(
        KoboDeviceInfo Device,
        string ContentId,
        string DeviceEpubPath,
        List<string> CacheFiles,
        Book LocalBook,
        FakeReplacementWriter Writer,
        KoboMetadataCoverSyncService Service,
        KoboCatalogReadResult Catalog,
        string BackupFolder);

    private Fixture CreateFixture(bool withCache = true)
    {
        var oldCover = OldPng;
        var localCover = LocalPng;
        var localCoverPath = Path.Combine(_root, "cover-local.png");
        File.WriteAllBytes(localCoverPath, localCover);

        var deviceBytes = EpubBuilder.Build(opfContent: """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">urn:uuid:meta-cover-test</dc:identifier>
                <dc:title>Ancien titre liseuse</dc:title>
                <dc:creator>Ancien auteur</dc:creator>
                <dc:language>fr</dc:language>
              </metadata>
              <manifest>
                <item id="coverimage" href="cover.png" media-type="image/png" properties="cover-image"/>
              </manifest>
              <spine/>
            </package>
            """, extraEntries: zip => EpubBuilder.AddBinaryEntry(zip, "OEBPS/cover.png", oldCover));

        var builder = new KoboDatabaseBuilder();
        _disposables.Add(builder);
        const string contentId = "file:///mnt/onboard/KoboLibrary/Auteur/Titre/Titre.epub";
        builder.AddBook(contentId, "Ancien titre liseuse", "Ancien auteur",
            isbn: "urn:uuid:11111111-2222-3333-4444-555555555555",
            createLocalFile: false);
        var device = builder.Build();
        var deviceEpubPath = Path.Combine(builder.DeviceDirectory, "KoboLibrary", "Auteur", "Titre", "Titre.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(deviceEpubPath)!);
        File.WriteAllBytes(deviceEpubPath, deviceBytes);
        ExecuteSql(builder.DatabasePath,
            $"UPDATE content SET ImageId = 'img-test' WHERE ContentID = '{contentId}';");

        var cacheFiles = new List<string>();
        if (withCache)
        {
            var cacheDir = Path.Combine(KoboPlacement.DeviceRoot(device), ".kobo-images", "11", "22");
            Directory.CreateDirectory(cacheDir);
            var full = Path.Combine(cacheDir, "img-test - N3_LIBRARY_FULL.parsed");
            var grid = Path.Combine(cacheDir, "img-test - N3_LIBRARY_GRID.parsed");
            File.WriteAllBytes(full, KoboCoverImageRenderer.RenderJpeg(oldCover, 20, 30, false));
            File.WriteAllBytes(grid, KoboCoverImageRenderer.RenderJpeg(oldCover, 10, 15, false));
            cacheFiles.Add(full);
            cacheFiles.Add(grid);
        }

        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);

        var localBook = new Book
        {
            Id = 1,
            Title = "Titre local",
            Author = "Auteur local",
            Series = "Saga",
            VolumeNumber = "2",
            Isbn = "9782290353431",
            CoverPath = localCoverPath,
            KoboContentId = contentId,
            FilePath = Path.Combine(_root, "local.epub"),
        };
        File.WriteAllBytes(localBook.FilePath, deviceBytes);

        var backupFolder = Path.Combine(_root, "backups");
        var backup = new KoboBackupService(connections, backupFolder);
        var writer = new FakeReplacementWriter();
        var service = new KoboMetadataCoverSyncService(connections, writer, backup);
        return new Fixture(device, contentId, deviceEpubPath, cacheFiles, localBook, writer, service,
            catalog, backupFolder);
    }

    [Fact]
    public void PlanDetecteMetadonneesEpubEtCouvertureDifferentes()
    {
        var f = CreateFixture();

        var plan = f.Service.BuildPlan(f.Device, [f.LocalBook], f.Catalog);

        var entry = Assert.Single(plan.Entries);
        Assert.True(entry.MetadataDiffers);
        Assert.True(entry.EpubDiffers);
        Assert.True(entry.CoverDiffers);
        Assert.Equal("img-test", entry.ImageId);
        Assert.Equal(f.ContentId, entry.ContentId);
    }

    [Fact]
    public void ApplyMetAJourEpubCouvertureEtAppelleLeWriterDeRemplacement()
    {
        var f = CreateFixture();
        var plan = f.Service.BuildPlan(f.Device, [f.LocalBook], f.Catalog);
        var localCover = File.ReadAllBytes(f.LocalBook.CoverPath!);

        var result = f.Service.Apply(f.Device, plan);

        var item = Assert.Single(result.Items);
        Assert.True(item.Success, item.Message);
        Assert.True(item.MetadataUpdated);
        Assert.True(item.EpubUpdated);
        Assert.True(item.CoverUpdated);
        Assert.Equal(0, result.FailedCount);

        // Le writer de remplacement contrôlé est passé par le service, avec
        // le bon ContentID et les métadonnées locales.
        var request = Assert.Single(f.Writer.Requests);
        Assert.Equal(f.ContentId, request.Book.KoboContentId);
        Assert.Equal("Titre local", request.Book.Title);
        Assert.Equal("Auteur local", request.Book.Author);
        Assert.Equal("Saga", request.Book.Series);
        Assert.Equal("2", request.Book.VolumeNumber);

        // EPUB de la liseuse réécrit avec les métadonnées + couverture locales.
        var meta = new EpubService().ReadMetadata(f.DeviceEpubPath);
        Assert.Equal("Titre local", meta.Title);
        Assert.Equal(new[] { "Auteur local" }, meta.Authors);
        Assert.Equal("Saga", meta.Series);
        Assert.Equal("2", meta.VolumeNumber);
        Assert.Equal(localCover, meta.CoverImage);

        // Caches de couverture réécrits aux mêmes dimensions.
        var expectedFull = KoboCoverImageRenderer.RenderJpeg(localCover, 20, 30, false);
        var expectedGrid = KoboCoverImageRenderer.RenderJpeg(localCover, 10, 15, false);
        Assert.Equal(expectedFull, File.ReadAllBytes(f.CacheFiles[0]));
        Assert.Equal(expectedGrid, File.ReadAllBytes(f.CacheFiles[1]));

        // Originaux sauvegardés sur le PC avant remplacement.
        Assert.True(Directory.Exists(Path.Combine(f.BackupFolder, "EpubOriginals")));
        Assert.True(Directory.Exists(Path.Combine(f.BackupFolder, "CoverCacheOriginals")));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(f.BackupFolder, "EpubOriginals"), "*.epub",
            SearchOption.AllDirectories));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(f.BackupFolder, "CoverCacheOriginals"), "*.parsed",
            SearchOption.AllDirectories));
    }

    [Fact]
    public void PlanVideQuandToutEstDejaConforme()
    {
        var f = CreateFixture();
        var plan = f.Service.BuildPlan(f.Device, [f.LocalBook], f.Catalog);
        f.Service.Apply(f.Device, plan);
        // Le fichier local doit correspondre à ce qui est maintenant sur la
        // liseuse pour la comparaison d'identité binaire, mais le lien ContentID
        // suffit ici : on relit le catalogue et on replanifie.
        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(f.Device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(f.Device, schema);
        // Le writer est simulé : la base n'a pas réellement changé, on ignore
        // donc le diff de métadonnées base pour ce test ; on vérifie l'absence
        // de diff EPUB/couverture/cache.
        var plan2 = f.Service.BuildPlan(f.Device, [f.LocalBook], catalog);
        var entry = Assert.Single(plan2.Entries);
        Assert.False(entry.EpubDiffers);
        Assert.False(entry.CoverDiffers);
    }

    [Fact]
    public void CouvertureLocaleMoinsResolueNeRemplacePasCelleDeLEpub()
    {
        // Miniature locale 1×1 face à une couverture existante 20×30 : la
        // couverture de l'EPUB doit être conservée (pas de dégradation),
        // seules les métadonnées sont mises à jour.
        var oldCover = KoboCoverImageRenderer.RenderJpeg(OldPng, 20, 30, false);
        var deviceBytes = EpubBuilder.Build(opfContent: """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">urn:uuid:meta-cover-small</dc:identifier>
                <dc:title>Ancien titre</dc:title>
                <dc:creator>Ancien auteur</dc:creator>
                <dc:language>fr</dc:language>
              </metadata>
              <manifest>
                <item id="coverimage" href="cover.jpg" media-type="image/jpeg" properties="cover-image"/>
              </manifest>
              <spine/>
            </package>
            """, extraEntries: zip => EpubBuilder.AddBinaryEntry(zip, "OEBPS/cover.jpg", oldCover));

        var builder = new KoboDatabaseBuilder();
        _disposables.Add(builder);
        const string contentId = "file:///mnt/onboard/KoboLibrary/Auteur/Titre/Titre.epub";
        builder.AddBook(contentId, "Ancien titre", "Ancien auteur", createLocalFile: false);
        var device = builder.Build();
        var deviceEpubPath = Path.Combine(builder.DeviceDirectory, "KoboLibrary", "Auteur", "Titre", "Titre.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(deviceEpubPath)!);
        File.WriteAllBytes(deviceEpubPath, deviceBytes);

        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);

        var localCoverPath = Path.Combine(_root, "miniature.png");
        File.WriteAllBytes(localCoverPath, LocalPng); // 1×1
        var localBook = new Book
        {
            Id = 2,
            Title = "Titre local",
            Author = "Auteur local",
            CoverPath = localCoverPath,
            KoboContentId = contentId,
            FilePath = localCoverPath,
        };
        var service = new KoboMetadataCoverSyncService(connections, new FakeReplacementWriter(),
            new KoboBackupService(connections, Path.Combine(_root, "backups2")));

        var plan = service.BuildPlan(device, [localBook], catalog);

        var entry = Assert.Single(plan.Entries);
        Assert.True(entry.EpubDiffers);       // métadonnées OPF différentes
        Assert.False(entry.CoverDiffers);     // couverture locale non retenue
        Assert.Contains(plan.Warnings, w => w.Contains("moins résolue"));
    }

    [Fact]
    public void CouvertureEtroiteEstRecadreeAuFormatKobo()
    {
        // Couverture 100×160 (rapport 0,625) plus étroite que le cadre Kobo
        // (355×479 ≈ 0,741) : elle doit être recadrée (100×135) et remplacée.
        var oldCover = KoboCoverImageRenderer.RenderJpeg(OldPng, 100, 160, false);
        var deviceBytes = EpubBuilder.Build(opfContent: """
            <?xml version="1.0" encoding="UTF-8"?>
            <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
              <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:identifier id="uid">urn:uuid:meta-cover-aspect</dc:identifier>
                <dc:title>Titre</dc:title>
                <dc:creator>Auteur</dc:creator>
                <dc:language>fr</dc:language>
              </metadata>
              <manifest>
                <item id="coverimage" href="cover.jpg" media-type="image/jpeg" properties="cover-image"/>
              </manifest>
              <spine/>
            </package>
            """, extraEntries: zip => EpubBuilder.AddBinaryEntry(zip, "OEBPS/cover.jpg", oldCover));

        var builder = new KoboDatabaseBuilder();
        _disposables.Add(builder);
        const string contentId = "file:///mnt/onboard/KoboLibrary/Auteur/Titre/Titre.epub";
        builder.AddBook(contentId, "Titre", "Auteur", createLocalFile: false);
        var device = builder.Build();
        var deviceEpubPath = Path.Combine(builder.DeviceDirectory, "KoboLibrary", "Auteur", "Titre", "Titre.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(deviceEpubPath)!);
        File.WriteAllBytes(deviceEpubPath, deviceBytes);

        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);
        var localCoverPath = Path.Combine(_root, "cover-100x160.jpg");
        File.WriteAllBytes(localCoverPath, oldCover);
        var book = new Book
        {
            Id = 3, Title = "Titre", Author = "Auteur",
            CoverPath = localCoverPath, KoboContentId = contentId, FilePath = localCoverPath,
        };
        var service = new KoboMetadataCoverSyncService(connections, new FakeReplacementWriter(),
            new KoboBackupService(connections, Path.Combine(_root, "backups-aspect")));

        var plan = service.BuildPlan(device, [book], catalog);
        var entry = Assert.Single(plan.Entries);
        Assert.True(entry.CoverDiffers);
        Assert.True(entry.EpubDiffers);

        var result = service.Apply(device, plan);
        Assert.True(Assert.Single(result.Items).Success);

        var meta = new EpubService().ReadMetadata(deviceEpubPath);
        var (w, h) = KoboCoverImageRenderer.ReadDimensions(meta.CoverImage!);
        // Recadrage au format Kobo puis mise à l'échelle minimale écran Kobo
        // (1072×1447) pour que cover.xhtml remplisse la vignette.
        Assert.Equal(KoboCoverImageRenderer.MinNormalizedHeight, h);
        Assert.True(w >= KoboCoverImageRenderer.MinNormalizedWidth, $"{w}x{h}");
        Assert.True(KoboCoverImageRenderer.IsAspectRatio(meta.CoverImage!, 355, 479), $"{w}x{h}");
    }

    [Fact]
    public void ReplacementWriterMetAJourSeriesNumberFloat()
    {
        var builder = new KoboDatabaseBuilder();
        _disposables.Add(builder);
        builder.AddBook("g1", "Titre", "Auteur");
        ExecuteSql(builder.DatabasePath, "ALTER TABLE content ADD COLUMN SeriesNumberFloat REAL;");
        ExecuteSql(builder.DatabasePath, "ALTER TABLE content ADD COLUMN SeriesID TEXT;");
        ExecuteSql(builder.DatabasePath, "UPDATE content SET SeriesNumberFloat = 0, SeriesID = NULL WHERE ContentID = 'g1';");
        var device = builder.Build();

        var connections = new KoboConnectionManager();
        var library = new LibraryService(Path.Combine(_root, "lib-series-float"));
        var journal = new KoboWriteJournalRepository(new LibraryDatabase(library.DatabasePath));
        var backup = new KoboBackupService(connections, Path.Combine(_root, "backups-series-float"));
        var writer = new KoboReplacementWriter(connections, backup, journal)
        {
            SnapshotStabilityDelay = TimeSpan.FromMilliseconds(10),
        };
        var book = new Book
        {
            Id = 1, KoboContentId = "g1", Title = "Titre", Author = "Auteur",
            Series = "Saga", VolumeNumber = "2",
        };

        var outcome = writer.ReplaceMetadata(new KoboReplacementRequest(book, device));

        Assert.True(outcome.Success, outcome.Message);
        Assert.Contains("SeriesNumber", outcome.ModifiedColumns);
        Assert.Contains("SeriesNumberFloat", outcome.ModifiedColumns);
        Assert.Contains("SeriesID", outcome.ModifiedColumns);
        using var connection = new SqliteConnection($"Data Source={device.DatabasePath};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT SeriesNumberFloat, SeriesID FROM content WHERE ContentID = 'g1';";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(2.0, Convert.ToDouble(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture));
        Assert.Equal("Saga", reader.GetValue(1)?.ToString());
    }

    [Fact]
    public void EmbedInNewFilesMetAJourUnNouvelEpubSansToucherLaSource()
    {
        var f = CreateFixture(withCache: false);
        // Destination = copie du nouvel EPUB (ancien OPF/couverture) sur le volume.
        var destination = Path.Combine(_root, "nouveau-sur-liseuse.epub");
        File.Copy(f.DeviceEpubPath, destination);
        var sourceMetaBefore = new EpubService().ReadMetadata(f.DeviceEpubPath);
        var item = new KoboFileSyncItemResult(
            f.LocalBook, true, KoboPlacementKind.NewToSend, "copié", destination);

        var result = f.Service.EmbedInNewFiles([item]);

        var updated = Assert.Single(result.Items);
        Assert.True(updated.Success, updated.Message);
        Assert.True(updated.EpubUpdated);
        var meta = new EpubService().ReadMetadata(destination);
        Assert.Equal("Titre local", meta.Title);
        Assert.Equal(File.ReadAllBytes(f.LocalBook.CoverPath!), meta.CoverImage);
        // Le fichier source (liseuse fictive) n'a pas été touché par l'embed.
        Assert.Equal(sourceMetaBefore.Title, new EpubService().ReadMetadata(f.DeviceEpubPath).Title);
    }
}
