using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Tests du catalogue de la liseuse, de la comparaison locale/liseuse,
/// du plan de préparation (lecture seule) et de l'association manuelle locale.
/// Bases synthétiques uniquement — aucune Kobo réelle, aucune écriture liseuse.</summary>
public class KoboCatalogTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-catalog-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    private LibraryService CreateLibrary() => new(Path.Combine(_root, "library-" + Guid.NewGuid().ToString("N")));

    private (KoboSyncService Service, KoboSyncRepository Local, KoboSyncHistoryService History)
        CreateSyncService(LibraryService library)
    {
        var database = new LibraryDatabase(library.DatabasePath);
        var connections = new KoboConnectionManager();
        var inspector = new KoboDatabaseInspector(connections);
        var local = new KoboSyncRepository(database);
        var history = new KoboSyncHistoryService(database);
        var service = new KoboSyncService(
            new KoboDeviceDetector(),
            connections,
            inspector,
            new KoboSchemaAdapter(),
            new KoboBackupService(connections, Path.Combine(_root, "backups-" + Guid.NewGuid().ToString("N"))),
            new KoboReadingDataImporter(connections, inspector),
            local,
            history,
            library);
        return (service, local, history);
    }

    private static Book AddLocalBook(LibraryService library, string fileName, string title, string author, string isbn = "")
    {
        var book = new Book
        {
            Title = title,
            Author = author,
            Isbn = isbn.Length > 0 ? isbn : null,
            FilePath = Path.Combine(library.LibraryRoot, fileName),
        };
        return library.Books.Add(book);
    }

    [Fact]
    public void CatalogueLitTitresProgressionSeriesAnnotationsSansModifierLaBase()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Livre un", "Auteur Un", isbn: "9782290353431",
            percentRead: 42, readStatus: 1, dateLastRead: "2026-12-10 08:30:00", timeSpentReading: 3600,
            series: "Saga", seriesNumber: "2");
        builder.AddBookmark("bm-1", "g1");
        var device = builder.Build();
        var shaAvant = LibraryService.ComputeSha256(device.DatabasePath);

        var connections = new KoboConnectionManager();
        var inspector = new KoboDatabaseInspector(connections);
        var schema = inspector.Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);

        var book = Assert.Single(catalog.Books);
        Assert.Equal("g1", book.ContentId);
        Assert.Equal("Livre un", book.Title);
        Assert.Equal("Auteur Un", book.Author);
        Assert.Equal("9782290353431", book.Isbn);
        Assert.Equal("Saga", book.Series);
        Assert.Equal("2", book.SeriesNumber);
        Assert.Equal("Saga #2", book.SeriesLabel);
        Assert.Equal(42, book.PercentRead);
        Assert.Equal(1, book.ReadStatus);
        Assert.Equal("2026-12-10 08:30:00", book.DateLastRead);
        Assert.Equal(3600, book.TimeSpentReading);
        Assert.Equal(1, book.AnnotationCount);
        Assert.False(book.IsSideloaded);
        Assert.Empty(catalog.Warnings);
        Assert.Equal(shaAvant, LibraryService.ComputeSha256(device.DatabasePath));
    }

    [Fact]
    public void ComparaisonDistingueAssociesLocauxSeulsLiseuseSeuleEtSuggestions()
    {
        var localMatched = new Book { Id = 1, Title = "Livre un", Author = "Auteur", KoboContentId = "g1" };
        var localUnlinked = new Book { Id = 2, Title = "Titre similaire", Author = "Auteur deux" };
        var localKnownMissing = new Book
        {
            Id = 3, Title = "Titre similaire", Author = "Auteur deux", KoboContentId = "absent",
        };
        var catalog = new[]
        {
            new KoboCatalogBook("g1", "Livre un", "Auteur", "9782290353431", "Saga", "1",
                42, 1, "2026-12-10 08:30:00", 3600, 1, false),
            new KoboCatalogBook("g2", "Titre similaire", "Auteur deux", null, "", "",
                10, 0, "", 0, 0, false),
            new KoboCatalogBook("g3", "Seule liseuse", "Auteur trois", null, "", "",
                0, 0, "", 0, 0, true),
        };

        var comparison = KoboLibraryComparisonService.Compare([localMatched, localUnlinked, localKnownMissing], catalog);

        var matched = Assert.Single(comparison.Matched);
        Assert.Equal(1, matched.Local.Id);
        Assert.Equal("g1", matched.Device.ContentId);

        Assert.Equal(2, comparison.LocalOnly.Count);
        Assert.False(comparison.LocalOnly.Single(l => l.Local.Id == 2).KnownLinkMissingOnDevice);
        Assert.True(comparison.LocalOnly.Single(l => l.Local.Id == 3).KnownLinkMissingOnDevice);

        Assert.Equal(2, comparison.DeviceOnly.Count); // g2 et g3 (g1 associé)
        var suggestion = Assert.Single(comparison.Suggestions);
        Assert.Equal(2, suggestion.LocalBookId);
        Assert.Equal("g2", suggestion.DeviceContentId);
        Assert.Equal(80, suggestion.Score);
        // Un lien Kobo connu n'est jamais reproposé pour un autre ContentID.
        Assert.DoesNotContain(comparison.Suggestions, s => s.LocalBookId == 3);
    }

    [Fact]
    public void PlanTransfertNeProposeQueDesDifferencesUtilesSansEffacement()
    {
        var localMatched = new Book
        {
            Id = 1, Title = "Nouveau titre", Author = "Auteur", Series = "Saga",
            VolumeNumber = "3", KoboContentId = "g1",
        };
        var localEmptySeries = new Book
        {
            Id = 2, Title = "Autre titre", Author = "Auteur", Series = "",
            VolumeNumber = "", KoboContentId = "g2",
        };
        var localAbsent = new Book
        {
            Id = 3, Title = "Livre absent", Author = "Auteur", Series = "Cycle",
            VolumeNumber = "1", Isbn = "9782290353431",
        };
        var catalog = new[]
        {
            new KoboCatalogBook("g1", "Ancien titre", "Auteur", null, "Saga", "2",
                42, 1, "2026-12-10 08:30:00", 0, 0, false),
            new KoboCatalogBook("g2", "Autre titre", "Auteur", null, "Saga", "1",
                10, 0, "", 0, 0, false),
            new KoboCatalogBook("g3", "Seule liseuse", "Auteur trois", null, "", "",
                100, 1, "2026-12-11 09:00:00", 120, 2, false),
        };

        var plan = KoboTransferPlanner.Build([localMatched, localEmptySeries, localAbsent], catalog);

        Assert.Contains("lecture seule", plan.Disclaimer, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("métadonnées", plan.Disclaimer, StringComparison.OrdinalIgnoreCase);

        var metadata = Assert.Single(plan.Items, i => i.Kind == KoboTransferPlanner.KindMetadata);
        Assert.Equal(1, metadata.LocalBookId);
        Assert.Contains(metadata.Details, d => d.StartsWith("Titre", StringComparison.Ordinal));
        Assert.Contains(metadata.Details, d => d.StartsWith("Tome", StringComparison.Ordinal));
        // Série identique : aucune proposition ; série locale vide : aucune
        // proposition d'effacement de la valeur de la liseuse.
        Assert.DoesNotContain(metadata.Details, d => d.StartsWith("Série", StringComparison.Ordinal));
        Assert.DoesNotContain(plan.Items, i => i.LocalBookId == 2);

        var absent = Assert.Single(plan.Items, i => i.Kind == KoboTransferPlanner.KindLocalAbsent);
        Assert.Equal(3, absent.LocalBookId);
        Assert.Contains(absent.Details, d => d.Contains("Cycle", StringComparison.Ordinal));

        var deviceOnly = Assert.Single(plan.Items, i => i.Kind == KoboTransferPlanner.KindDeviceOnly);
        Assert.Equal("g3", deviceOnly.DeviceContentId);
        Assert.Contains(deviceOnly.Details, d => d.Contains("100 %", StringComparison.Ordinal));
        Assert.Contains(deviceOnly.Details, d => d.Contains("Annotations : 2", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DiagnosticExposeCatalogueComparaisonEtPlanDePreparation()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("file:///mnt/onboard/Livre un.kepub.epub", "Livre un", "Auteur Un",
            percentRead: 42, dateLastRead: "2026-12-10 08:30:00");
        builder.AddBook("file:///mnt/onboard/Livre deux.kepub.epub", "Livre deux", "Auteur Deux",
            percentRead: 10);
        var device = builder.Build();
        var shaAvant = LibraryService.ComputeSha256(device.DatabasePath);

        var library = CreateLibrary();
        AddLocalBook(library, "Livre un.epub", "Livre un", "Auteur Un");
        var (service, _, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.Catalog);
        Assert.Equal(2, result.Catalog!.Books.Count);
        Assert.NotNull(result.Comparison);
        var matched = Assert.Single(result.Comparison!.Matched);
        Assert.Equal("Livre un", matched.Device.Title);
        Assert.Empty(result.Comparison.LocalOnly);
        Assert.Single(result.Comparison.DeviceOnly);
        Assert.NotNull(result.TransferPlan);
        Assert.NotEmpty(result.TransferPlan!.Items);
        Assert.False(result.Assessment!.DeviceWritesAllowed);
        Assert.Equal(shaAvant, LibraryService.ComputeSha256(device.DatabasePath));
        // Aucune écriture : l'API d'écriture reste refusée.
        Assert.Throws<NotSupportedException>(() => service.PushMetadata(library.Books.GetAll()[0], device));
    }

    [Fact]
    public void AssociationManuelleMetAJourLaBibliothequeLocaleSansToucherLaLiseuse()
    {
        const string deviceContentId = "file:///mnt/onboard/Livre liseuse.kepub.epub";
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook(deviceContentId, "Livre liseuse", "Auteur", percentRead: 42);
        var device = builder.Build();
        var shaAvant = LibraryService.ComputeSha256(device.DatabasePath);
        var library = CreateLibrary();
        var book = AddLocalBook(library, "Livre local.epub", "Livre local", "Auteur");
        var other = AddLocalBook(library, "Autre.epub", "Autre", "Auteur");
        other.KoboContentId = "ancien";
        library.Books.Update(other);
        var (service, _, history) = CreateSyncService(library);

        var result = service.LinkBookManually(book.Id, deviceContentId, device);

        Assert.True(result.Success, result.Message);
        var updated = library.Books.GetAll().Single(b => b.Id == book.Id);
        Assert.Equal(deviceContentId, updated.KoboContentId);
        Assert.Equal(KoboSyncStates.Synced, updated.KoboSyncState);
        Assert.Equal(device.DisplayLabel, updated.KoboDeviceLabel);
        Assert.Equal(shaAvant, LibraryService.ComputeSha256(device.DatabasePath));
        Assert.Contains(history.GetRecent(), e => e.Mode == "association-manuelle" && e.Status == "success");

        // Un identifiant Kobo déjà connu n'est jamais écrasé.
        var conflict = service.LinkBookManually(other.Id, deviceContentId, device);
        Assert.False(conflict.Success);
        Assert.Contains("conservé", conflict.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ancien", library.Books.GetAll().Single(b => b.Id == other.Id).KoboContentId);

        // ContentID inexistant sur la liseuse : refus.
        var third = AddLocalBook(library, "Troisieme.epub", "Troisieme", "Auteur");
        var missing = service.LinkBookManually(third.Id, "inconnu", device);
        Assert.False(missing.Success);
        Assert.Contains("n'existe pas", missing.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", library.Books.GetAll().Single(b => b.Id == third.Id).KoboContentId);
        Assert.Equal(shaAvant, LibraryService.ComputeSha256(device.DatabasePath));
    }
}
