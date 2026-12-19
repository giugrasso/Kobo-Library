using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests du module Kobo sur des copies SYNTHÉTIQUES de KoboReader.sqlite
/// (voir <see cref="KoboDatabaseBuilder"/>), couvrant les scénarios du
/// cahier des charges : versions de schéma, tables/colonnes absentes, base
/// corrompue, base verrouillée, déconnexion, échec de sauvegarde, conflits,
/// idempotence, conservation de la progression et des annotations.
/// Aucune écriture sur la liseuse n'est testée : phase lecture seule.
/// </summary>
public class KoboSyncTests : IDisposable
{
    private readonly string _libraryRoot =
        Path.Combine(Path.GetTempPath(), "kobolibrary-kobo-sync-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_libraryRoot))
        {
            try { Directory.Delete(_libraryRoot, recursive: true); }
            catch (IOException) { /* verrou résiduel */ }
        }
    }

    private LibraryService CreateLibrary() => new(_libraryRoot);

    private (KoboSyncService Service, KoboSyncRepository Local, KoboSyncHistoryService History)
        CreateSyncService(LibraryService library, string? backupFolder = null)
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
            new KoboBackupService(connections, backupFolder ?? Path.Combine(_libraryRoot, "backups-" + Guid.NewGuid().ToString("N"))),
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

    // ---- Inspection et compatibilité de schéma --------------------------------

    [Fact]
    public void InspectionDuneBaseStandardReconnaitLaFamille()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        var (service, _, _) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        Assert.Equal(KoboSchemaStatus.Known, result.Assessment!.Status);
        Assert.Equal(176, result.Schema!.DbVersion);
        Assert.False(result.Assessment.DeviceWritesAllowed, "phase lecture seule : écritures refusées");
    }

    [Theory]
    [InlineData(100)]
    [InlineData(176)]
    [InlineData(200)]
    public void PlusieursVersionsDbVersionSontReconnues(int version)
    {
        using var builder = new KoboDatabaseBuilder { DbVersionValue = version };
        var device = builder.Build();
        var (service, _, _) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        Assert.Equal(version, result.Schema!.DbVersion);
        Assert.Equal(KoboSchemaStatus.Known, result.Assessment!.Status);
    }

    [Fact]
    public void TableContentAbsenteLeSchemaEstInconnu()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.ExcludedTables.Add("content");
        var device = builder.Build();
        var (service, _, history) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        Assert.False(result.Success);
        Assert.Equal(KoboSchemaStatus.Unknown, result.Assessment!.Status);
        Assert.Contains("error", history.GetRecent().Select(e => e.Status));
    }

    [Fact]
    public void ColonneIdentificationAbsenteLeSchemaEstIncompatible()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.ExcludedColumns.Add(("content", "Title"));
        var device = builder.Build();
        var (service, _, _) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        Assert.False(result.Success);
        Assert.Equal(KoboSchemaStatus.Incompatible, result.Assessment!.Status);
        Assert.Contains("content.Title", result.Assessment!.MissingElements);
    }

    [Fact]
    public void ColonneUtileAbsenteLeSchemaEstIncompatible()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.ExcludedColumns.Add(("content", "___PercentRead"));
        var device = builder.Build();
        var (service, _, _) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        // Phase lecture seule conservatrice : schéma incomplet = refus,
        // mais les éléments manquants sont listés pour le rapport technique.
        Assert.False(result.Success);
        Assert.Equal(KoboSchemaStatus.Incompatible, result.Assessment!.Status);
        Assert.Contains("content.___PercentRead", result.Assessment!.MissingElements);
    }

    // ---- Base corrompue / verrouillée / déconnectée ---------------------------

    [Fact]
    public void BaseCorrompueEstRefuseeAvecMessageClair()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        builder.Corrupt();
        var (service, _, history) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        Assert.False(result.Success);
        Assert.NotEmpty(result.Message);
        Assert.Contains("error", history.GetRecent().Select(e => e.Status));
    }

    [Fact]
    public void BaseVerrouilleeEstSignaleeSanCrash()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        using (builder.Lock())
        {
            var (service, _, _) = CreateSyncService(CreateLibrary());
            var result = service.RunReadOnlySync(device);
            Assert.False(result.Success);
            Assert.NotEmpty(result.Message);
        }
    }

    [Fact]
    public void LiseuseDisparueInterromptProprement()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        Directory.Delete(builder.DeviceDirectory, recursive: true); // débranchement
        var (service, _, history) = CreateSyncService(CreateLibrary());

        var result = service.RunReadOnlySync(device);

        Assert.False(result.Success);
        Assert.Contains("plus accessible", result.Message);
        var entry = Assert.Single(history.GetRecent());
        Assert.Equal("error", entry.Status);
    }

    // ---- Sauvegarde vérifiée ---------------------------------------------------

    [Fact]
    public void SauvegardeVerifieeEstCreeEtNomsUniques()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Premier livre", "Auteur Un");
        var device = builder.Build();
        var backupFolder = Path.Combine(_libraryRoot, "backups");
        var (service, _, _) = CreateSyncService(CreateLibrary(), backupFolder);

        var first = service.CreateVerifiedBackup(device);
        var second = service.CreateVerifiedBackup(device);

        Assert.True(first.Success, first.Message);
        Assert.True(first.Verified);
        Assert.True(second.Success, second.Message);
        Assert.True(second.Verified);
        Assert.NotEqual(first.BackupPath, second.BackupPath); // jamais écrasée
        Assert.True(File.Exists(first.BackupPath));
        Assert.True(File.Exists(second.BackupPath));
    }

    [Fact]
    public void SauvegardeDuneBaseCorrompueEchoueSansRemplacerLexistant()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        var backupFolder = Path.Combine(_libraryRoot, "backups");
        var (service, _, _) = CreateSyncService(CreateLibrary(), backupFolder);

        var good = service.CreateVerifiedBackup(device);
        Assert.True(good.Success);

        builder.Corrupt();
        var bad = service.CreateVerifiedBackup(device);

        Assert.False(bad.Success);
        Assert.False(bad.Verified);
        // La sauvegarde valide antérieure est intacte ; la copie non vérifiée a été retirée.
        Assert.True(File.Exists(good.BackupPath));
        Assert.Empty(Directory.GetFiles(backupFolder).Except([good.BackupPath!]));
    }

    // ---- Import des données de lecture ------------------------------------------

    [Fact]
    public void ImporteProgressionAnnotationsEtMots()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("file:///mnt/onboard/Auteur Un/Premier livre.kepub.epub",
            "Premier livre", "Auteur Un", percentRead: 42, readStatus: 1,
            dateLastRead: "2026-12-10 08:30:00", timeSpentReading: 3600);
        builder.AddBookmark("bm-1", "file:///mnt/onboard/Auteur Un/Premier livre.kepub.epub",
            text: "citation importante", annotation: "mon commentaire");
        builder.AddWord("sérendipité", "file:///mnt/onboard/Auteur Un/Premier livre.kepub.epub");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Premier livre.epub", "Premier livre", "Auteur Un");
        var (service, local, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        var state = Assert.Single(local.GetReadingStates());
        Assert.Equal(42, state.PercentRead);
        Assert.Equal(3600, state.TimeSpentReading);
        Assert.Equal("2026-12-10 08:30:00", state.DateLastRead);

        var annotation = Assert.Single(local.GetAnnotations());
        Assert.Equal("citation importante", annotation.QuotedText);
        Assert.Equal("mon commentaire", annotation.Annotation);

        Assert.Single(local.GetWords());

        // Le livre local a été lié automatiquement (nom de fichier, score 90).
        var book = Assert.Single(library.Books.GetAll());
        Assert.Equal("file:///mnt/onboard/Auteur Un/Premier livre.kepub.epub", book.KoboContentId);
        Assert.Equal(KoboSyncStates.Synced, book.KoboSyncState);
    }

    [Fact]
    public void SynchronisationRepeteeEstIdempotente()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Livre", "Auteur", percentRead: 10);
        builder.AddBookmark("bm-1", "g1");
        builder.AddWord("mot");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        var first = service.RunReadOnlySync(device);
        var second = service.RunReadOnlySync(device);

        Assert.True(first.Success, first.Message);
        Assert.True(second.Success, second.Message);
        Assert.Single(local.GetReadingStates());
        Assert.Single(local.GetAnnotations());
        Assert.Single(local.GetWords());
    }

    [Fact]
    public void ProgressionPlusRecenteNestJamaisEcraseeParPlusAncienne()
    {
        using var builder = new KoboDatabaseBuilder();
        const string contentId = "g1";
        builder.AddBook(contentId, "Livre", "Auteur", percentRead: 80,
            dateLastRead: "2026-12-15 12:00:00");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        Assert.True(service.RunReadOnlySync(device).Success);

        // La liseuse « redescend » à une ancienne progression : elle ne doit
        // pas remplacer la progression récente déjà importée.
        using (var connection = new SqliteConnection($"Data Source={device.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE content SET ___PercentRead = 10, DateLastRead = '2026-12-01 09:00:00' WHERE ContentID = $id;";
            command.Parameters.AddWithValue("$id", contentId);
            command.ExecuteNonQuery();
        }

        Assert.True(service.RunReadOnlySync(device).Success);

        var state = Assert.Single(local.GetReadingStates());
        Assert.Equal(80, state.PercentRead);
        Assert.Equal("2026-12-15 12:00:00", state.DateLastRead);
    }

    [Fact]
    public void AnnotationsConservéesSiLeLivreEstRenommeOuDeplace()
    {
        using var builder = new KoboDatabaseBuilder();
        const string contentId = "file:///mnt/onboard/Ancien Nom/livre.kepub.epub";
        builder.AddBook(contentId, "Livre", "Auteur");
        builder.AddBookmark("bm-1", contentId, text: "citation", annotation: "note");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        Assert.True(service.RunReadOnlySync(device).Success);
        Assert.Single(local.GetAnnotations());

        // Le livre local est renommé/déplacé (nouveau FilePath) : l'annotation,
        // indexée par BookmarkID de la liseuse, doit survivre.
        var book = Assert.Single(library.Books.GetAll());
        book.FilePath = Path.Combine(library.LibraryRoot, "sous-dossier", "nouveau nom.epub");
        library.Books.Update(book);

        Assert.True(service.RunReadOnlySync(device).Success);
        var annotation = Assert.Single(local.GetAnnotations());
        Assert.Equal("bm-1", annotation.BookmarkId);
        Assert.Equal("citation", annotation.QuotedText);
    }

    [Fact]
    public void CouvertureAbsenteNSempedePasImport()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Livre sans couverture", "Auteur", imageId: "");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre sans couverture", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        Assert.Single(local.GetReadingStates());
    }

    [Fact]
    public void LectureSeuleNeModifiePasLaBaseDeLaLiseuse()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Livre", "Auteur", percentRead: 5);
        builder.AddBookmark("bm-1", "g1");
        var device = builder.Build();

        var before = LibraryService.ComputeSha256(device.DatabasePath);
        var (service, _, _) = CreateSyncService(CreateLibrary());
        Assert.True(service.RunReadOnlySync(device).Success);
        var after = LibraryService.ComputeSha256(device.DatabasePath);

        Assert.Equal(before, after); // aucun octet n'a changé côté liseuse
    }

    // ---- Refus d'écriture (phase lecture seule) ---------------------------------

    [Fact]
    public void EcritureDeMetadonneesRefuseeTantQueNonValidee()
    {
        var library = CreateLibrary();
        var (service, _, _) = CreateSyncService(library);
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        var book = AddLocalBook(library, "Livre.epub", "Livre", "Auteur");

        Assert.Throws<NotSupportedException>(() => service.PushMetadata(book, device));
        Assert.Throws<NotSupportedException>(() => new KoboMetadataSynchronizer().Push(book, device));
        Assert.Throws<NotSupportedException>(() => new KoboCoverSynchronizer().Push(book, device));
    }

    // ---- Historique ---------------------------------------------------------------

    [Fact]
    public void HistoriqueConserveLesOperations()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Livre", "Auteur");
        var device = builder.Build();
        var (service, _, history) = CreateSyncService(CreateLibrary());

        service.RunReadOnlySync(device);
        service.CreateVerifiedBackup(device);

        var entries = history.GetRecent();
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.Mode == "diagnostic+import" && e.Status == "success");
        Assert.Contains(entries, e => e.Mode == "sauvegarde" && e.Status == "success");
    }
}

/// <summary>Tests purs de l'identification stable local ↔ liseuse.</summary>
public class KoboBookMatcherTests
{
    private static Book Local(string title, string author, string isbn = "", string fileName = "livre.epub") => new()
    {
        Id = 1,
        Title = title,
        Author = author,
        Isbn = isbn.Length > 0 ? isbn : null,
        FilePath = Path.Combine("bibliotheque", fileName),
    };

    [Fact]
    public void IsbnIdentiqueLienAutomatique()
    {
        var device = new[] { new DeviceBook("g1", "Autre titre", "Autre auteur", "9782290353431") };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Mon titre", "Mon auteur", "978-2-290-35343-1")], device);

        Assert.Equal("g1", Assert.Single(autoLinks).Value);
        Assert.Empty(suggestions);
    }

    [Fact]
    public void NomDeFichierSideloadeLienAutomatique()
    {
        var device = new[] { new DeviceBook(
            "file:///mnt/onboard/Watson, Sue/Premier rencard.kepub.epub",
            "Premier rencard", "Sue Watson", null) };
        var (autoLinks, _) = KoboBookMatcher.Match(
            [Local("Titre différent", "Autre", fileName: "Premier rencard.epub")], device);

        Assert.Equal("file:///mnt/onboard/Watson, Sue/Premier rencard.kepub.epub", Assert.Single(autoLinks).Value);
    }

    [Fact]
    public void TitreEtAuteurNormalisesLienAutomatique()
    {
        var device = new[] { new DeviceBook("g1", "La Ferme des sapins", "Laurie Gilmore", null) };
        var (autoLinks, _) = KoboBookMatcher.Match(
            [Local("La ferme des SAPINS !", "laurie  gilmore")], device);

        Assert.Equal("g1", Assert.Single(autoLinks).Value);
    }

    [Fact]
    public void TitreSeulResteSuggestion()
    {
        var device = new[] { new DeviceBook("g1", "Même titre", "Auteur différent", null) };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Même titre", "Mon auteur")], device);

        Assert.Empty(autoLinks);
        var suggestion = Assert.Single(suggestions);
        Assert.Equal(50, suggestion.Score);
    }

    [Fact]
    public void EgaliteDeCandidatsResteSuggestion()
    {
        var device = new[]
        {
            new DeviceBook("g1", "Même titre", "Même auteur", null),
            new DeviceBook("g2", "Même titre", "Même auteur", null),
        };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Même titre", "Même auteur")], device);

        Assert.Empty(autoLinks);
        Assert.Contains(suggestions, s => s.Reason.Contains("égalité"));
    }

    [Fact]
    public void ExtraitLaBaseDeNomDesContentIdSideloade()
    {
        Assert.Equal("Mon livre",
            KoboBookMatcher.FileNameStem("file:///mnt/onboard/Dossier/Mon livre.kepub.epub"));
        Assert.Equal("Mon livre",
            KoboBookMatcher.FileNameStem("file:///mnt/onboard/Dossier/Mon livre.epub"));
        Assert.Equal("", KoboBookMatcher.FileNameStem("ABC123")); // identifiant Kobo natif : pas de nom de fichier
    }

    [Fact]
    public void NormalisationInsensibleAuxAccentsEtALaCasse()
    {
        Assert.Equal("noel", KoboBookMatcher.Normalize("Noël"));
        Assert.Equal("ile aux arbres", KoboBookMatcher.Normalize("Île aux arbres"));
        Assert.Equal("l ile aux arbres", KoboBookMatcher.Normalize("L'Île aux Arbres !"));
        Assert.Equal("", KoboBookMatcher.Normalize("   "));
    }
}
