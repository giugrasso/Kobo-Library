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
        // La sauvegarde valide antérieure est intacte ; la copie non vérifiée a
        // été retirée. Le manifeste sidecar de la sauvegarde valide est présent.
        Assert.True(File.Exists(good.BackupPath));
        Assert.Empty(Directory.GetFiles(backupFolder)
            .Except([good.BackupPath!, KoboBackupService.ManifestPathFor(good.BackupPath!)]));
        Assert.True(File.Exists(KoboBackupService.ManifestPathFor(good.BackupPath!)));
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

        // Le conflit est enregistré et présenté à l'utilisateur — la valeur
        // stockée n'a jamais été écrasée.
        var conflict = Assert.Single(local.GetUnresolvedConflicts());
        Assert.Equal(KoboConflictKinds.Progression, conflict.Kind);
        Assert.Equal("g1", conflict.ContentId);
    }

    [Fact]
    public void DateAppareilInvalideNeDoitRienEcraser()
    {
        using var builder = new KoboDatabaseBuilder();
        const string contentId = "g1";
        builder.AddBook(contentId, "Livre", "Auteur", percentRead: 80, readStatus: 1,
            dateLastRead: "2026-12-15 12:00:00");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        Assert.True(service.RunReadOnlySync(device).Success);

        // La liseuse remonte une progression PLUS ÉLEVÉE mais avec une date
        // invalide : aucune règle de résolution fiable → rien n'est écrasé.
        using (var connection = new SqliteConnection($"Data Source={device.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE content SET ___PercentRead = 100, DateLastRead = 'pas une date' WHERE ContentID = $id;";
            command.Parameters.AddWithValue("$id", contentId);
            command.ExecuteNonQuery();
        }

        var result = service.RunReadOnlySync(device);
        Assert.True(result.Success, result.Message);

        var state = Assert.Single(local.GetReadingStates());
        Assert.Equal(80, state.PercentRead); // valeur conservée
        Assert.Equal("uncertain", state.SyncStatus);
        var conflict = Assert.Single(local.GetUnresolvedConflicts());
        Assert.Equal(KoboConflictKinds.Progression, conflict.Kind);
        Assert.Contains(result.Conflicts, c => c.Contains("date"));
    }

    [Fact]
    public void AnnotationAppareilPlusAncienneConsauvegardeeConflitEnregistre()
    {
        using var builder = new KoboDatabaseBuilder();
        const string contentId = "g1";
        builder.AddBook(contentId, "Livre", "Auteur", dateLastRead: "2026-12-10 08:30:00");
        builder.AddBookmark("bm-1", contentId, text: "version récente",
            dateModified: "2026-12-10 10:00:00");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        Assert.True(service.RunReadOnlySync(device).Success);

        // La liseuse « redescend » : annotation modifiée avec une date plus
        // ancienne → la version stockée est conservée, conflit enregistré.
        using (var connection = new SqliteConnection($"Data Source={device.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Bookmark SET Text = 'version ancienne', DateModified = '2026-12-01 10:00:00' WHERE BookmarkID = 'bm-1';";
            command.ExecuteNonQuery();
        }

        var result = service.RunReadOnlySync(device);
        Assert.True(result.Success, result.Message);

        var annotation = Assert.Single(local.GetAnnotations());
        Assert.Equal("version récente", annotation.QuotedText); // conservée

        var conflict = Assert.Single(local.GetUnresolvedConflicts());
        Assert.Equal(KoboConflictKinds.Annotation, conflict.Kind);
        Assert.Contains(result.Conflicts, c => c.Contains("bm-1"));
    }

    [Fact]
    public void SignetMasqueConserveHiddenEtVolumeId()
    {
        using var builder = new KoboDatabaseBuilder();
        const string contentId = "g1";
        builder.AddBook(contentId, "Livre", "Auteur");
        builder.AddBookmark("bm-masque", contentId, text: "signet masqué",
            hidden: 1, volumeId: "volume-distinct");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);
        Assert.True(result.Success, result.Message);

        // Hidden et VolumeID sont préservés tels quels (jamais interprétés,
        // jamais supprimés — point 5 de la relecture technique).
        var annotation = Assert.Single(local.GetAnnotations());
        Assert.Equal("bm-masque", annotation.BookmarkId);
        Assert.Equal(1, annotation.Hidden);
        Assert.Equal("volume-distinct", annotation.VolumeId);
        Assert.Equal(contentId, annotation.ContentId);
    }

    [Fact]
    public void SignetAvecHiddenTexteFalseImporteSansEchec()
    {
        // Observation réelle du 22/12/2026 (DbVersion 176) : un signet
        // « dogear » récent stocke Bookmark.Hidden en TEXTE 'false' alors que
        // la colonne est déclarée INTEGER — l'import ne doit pas lever.
        using var builder = new KoboDatabaseBuilder();
        const string contentId = "g1";
        builder.AddBook(contentId, "Livre", "Auteur");
        builder.AddBookmark("bm-dogear", contentId, text: "signet de page");
        var device = builder.Build();
        using (var connection = new SqliteConnection($"Data Source={device.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Bookmark SET Hidden = 'false', Type = 'dogear' WHERE BookmarkID = 'bm-dogear';";
            command.ExecuteNonQuery();
        }

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);
        Assert.True(result.Success, result.Message);

        var annotation = Assert.Single(local.GetAnnotations());
        Assert.Equal("bm-dogear", annotation.BookmarkId);
        Assert.Equal(0, annotation.Hidden);
    }

    [Fact]
    public void IncoherenceReadStatusPercentReadSignaleeSansCorrection()
    {
        using var builder = new KoboDatabaseBuilder();
        // 100 % lu mais ReadStatus 0 (seule valeur observée sur des livres non
        // lus) : incohérence apparente — signalée, JAMAIS corrigée.
        builder.AddBook("g1", "Livre incohérent", "Auteur", percentRead: 100, readStatus: 0,
            dateLastRead: "2026-12-10 08:30:00");
        var device = builder.Build();

        var library = CreateLibrary();
        AddLocalBook(library, "Livre.epub", "Livre incohérent", "Auteur");
        var (service, local, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);
        Assert.True(result.Success, result.Message);

        var state = Assert.Single(local.GetReadingStates());
        Assert.Equal(100, state.PercentRead); // valeurs intactes
        Assert.Equal(0, state.ReadStatus);

        Assert.Contains(result.Import!.Warnings, w => w.Contains("incohérence apparente"));
        var conflict = Assert.Single(local.GetUnresolvedConflicts());
        Assert.Equal(KoboConflictKinds.Coherence, conflict.Kind);
    }

    [Fact]
    public void LienKoboConnuJamaisRelieConflitEnregistre()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("file:///mnt/onboard/Livre.kepub.epub", "Livre", "Auteur", isbn: "9782290353431",
            dateLastRead: "2026-12-10 08:30:00");
        var device = builder.Build();

        var library = CreateLibrary();
        var book = AddLocalBook(library, "Livre.epub", "Livre", "Auteur", isbn: "978-2-290-35343-1");
        // Un identifiant Kobo est déjà connu pour cet ouvrage : il doit être
        // conservé même si un meilleur candidat (ISBN identique) existe.
        book.KoboContentId = "g-ancien";
        library.Books.Update(book);

        var (service, local, _) = CreateSyncService(library);
        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);

        var updated = Assert.Single(library.Books.GetAll());
        Assert.Equal("g-ancien", updated.KoboContentId); // lien conservé

        var conflict = Assert.Single(local.GetUnresolvedConflicts());
        Assert.Equal(KoboConflictKinds.Link, conflict.Kind);
        Assert.Contains(result.Conflicts, c => c.Contains("identifiant Kobo différent"));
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
        builder.AddBook("g1", "Livre", "Auteur", dateLastRead: "2026-12-10 08:30:00");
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
    private static Book Local(string title, string author, string isbn = "", string fileName = "livre.epub", long id = 1) => new()
    {
        Id = id,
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
    public void IsbnKeyIgnoreLesFaussesValeursDeLaLiseuse()
    {
        // La colonne ISBN réelle des livres sideloadés contient souvent un
        // identifiant Calibre, un UUID ou un ASIN, pas un ISBN.
        Assert.Equal("", KoboBookMatcher.IsbnKey("urn:uuid:d534317a-9a78-4cc8-8fd5-824a806b06a4"));
        Assert.Equal("", KoboBookMatcher.IsbnKey("84375a0d-b9df-45e6-9b6c-1e8a305981cf"));
        Assert.Equal("", KoboBookMatcher.IsbnKey("calibre:50055"));
        Assert.Equal("", KoboBookMatcher.IsbnKey("B0DZ2K4HKC"));
        // Vrais ISBN conservés (10 ou 13 chiffres, tirets/espaces ignorés).
        Assert.Equal("9782290353431", KoboBookMatcher.IsbnKey("978-2-290-35343-1"));
        Assert.Equal("0306406152", KoboBookMatcher.IsbnKey("0-306-40615-2"));
        Assert.Equal("9782290353431", KoboBookMatcher.IsbnKey("urn:isbn:978-2-290-35343-1"));
    }

    [Fact]
    public void FausseValeurIsbnLiseuseNAEmpechePasLaSuggestionTitreAuteur()
    {
        var device = new[] { new DeviceBook("g1", "Le Pumpkin Spice Café", "Laurie Gilmore", "calibre:104") };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Le Pumpkin Spice Café", "Laurie Gilmore", "9791033921363")], device);

        Assert.Empty(autoLinks);
        var suggestion = Assert.Single(suggestions);
        Assert.Equal(80, suggestion.Score);
    }

    [Fact]
    public void IsbnValidesDifferentsSansMemeTitreNeProduitAucuneSuggestion()
    {
        var device = new[] { new DeviceBook("g1", "Un autre livre", "Autre auteur", "9782222222227") };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Mon titre", "Mon auteur", "9782290353431")], device);

        Assert.Empty(autoLinks);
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
    public void FichierKepubLocalEtEpubLiseuseSeLie()
    {
        // Le fichier local a lui-même l'extension .kepub.epub (importé tel
        // quel) : la base de nom doit être comparée sans l'extension double.
        var device = new[] { new DeviceBook(
            "file:///mnt/onboard/Dossier/Mon livre.epub", "Titre", "Auteur", null) };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Titre", "Auteur", fileName: "Mon livre.kepub.epub")], device);

        Assert.Equal("file:///mnt/onboard/Dossier/Mon livre.epub", Assert.Single(autoLinks).Value);
        Assert.Empty(suggestions);
    }

    [Fact]
    public void TitreEtAuteurResteSuggestionSansGarantieSupplementaire()
    {
        // v2 : titre + auteur normalisés identiques = SUGGESTION uniquement —
        // deux ouvrages distincts peuvent porter le même titre/auteur ; aucune
        // association définitive automatique sans ISBN ni nom de fichier.
        var device = new[] { new DeviceBook("g1", "La Ferme des sapins", "Laurie Gilmore", null) };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("La ferme des SAPINS !", "laurie  gilmore")], device);

        Assert.Empty(autoLinks);
        var suggestion = Assert.Single(suggestions);
        Assert.Equal(80, suggestion.Score);
        Assert.Contains("suggestion", suggestion.Reason);
    }

    [Fact]
    public void IsbnDifferentsEditionDifferentesSuggestionSeule()
    {
        // Deux ISBN distincts des deux côtés = deux éditions distinctes :
        // jamais d'association automatique, même si titre et auteur
        // correspondent exactement.
        var device = new[] { new DeviceBook("g1", "Même titre", "Même auteur", "9782222222227") };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Même titre", "Même auteur", "9782290353431")], device);

        Assert.Empty(autoLinks);
        var suggestion = Assert.Single(suggestions);
        Assert.Equal(40, suggestion.Score);
        Assert.Contains("édition différente", suggestion.Reason);
    }

    [Fact]
    public void CollisionDeNomsDeFichierResteSuggestion()
    {
        // Deux livres de la liseuse portent la même base de nom : l'identité
        // par nom de fichier n'est plus certaine → suggestion.
        var device = new[]
        {
            new DeviceBook("file:///mnt/onboard/A/Mon livre.kepub.epub", "Livre", "A", null),
            new DeviceBook("file:///mnt/onboard/B/Mon livre.kepub.epub", "Livre", "B", null),
        };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [Local("Livre", "A", fileName: "Mon livre.epub")], device);

        Assert.Empty(autoLinks);
        Assert.NotEmpty(suggestions);
    }

    [Fact]
    public void CollisionCroiseeDeuxLocauxMemeLivreLiseuse()
    {
        // Deux ouvrages locaux revendiquent le même livre de la liseuse
        // (ISBN identique des deux côtés) : aucun lien automatique.
        var device = new[] { new DeviceBook("g1", "Livre", "Auteur", "9782290353431") };
        var (autoLinks, suggestions) = KoboBookMatcher.Match(
            [
                Local("Livre un", "Auteur", "978-2-290-35343-1", fileName: "a.epub", id: 1),
                Local("Livre deux", "Auteur", "978-2-290-35343-1", fileName: "b.epub", id: 2),
            ], device);

        Assert.Empty(autoLinks);
        Assert.Equal(2, suggestions.Count);
        Assert.All(suggestions, s => Assert.Contains("collision", s.Reason));
    }

    [Fact]
    public void IdentifiantKoboConnuConservéParLeMatcher()
    {
        // Le lien existant (ContentID connu) fait foi, même si un autre
        // candidat semble meilleur (titre + auteur identiques).
        var local = Local("Titre local", "Auteur", fileName: "ancien.epub");
        local.KoboContentId = "file:///mnt/onboard/A/livre.kepub.epub";
        var device = new[]
        {
            new DeviceBook("file:///mnt/onboard/A/livre.kepub.epub", "Titre appareil", "Auteur", null),
            new DeviceBook("file:///mnt/onboard/B/livre.kepub.epub", "Titre local", "Auteur", null),
        };
        var (autoLinks, _) = KoboBookMatcher.Match([local], device);

        Assert.Equal("file:///mnt/onboard/A/livre.kepub.epub", Assert.Single(autoLinks).Value);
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
        // ContentID réels encodés en URI (espaces/accents en pourcent) : décodés
        // avant comparaison, sinon le score 90 « nom de fichier identique » ne
        // se déclenche jamais pour les noms avec espaces ou accents.
        Assert.Equal("Mon livre",
            KoboBookMatcher.FileNameStem("file:///mnt/onboard/Dossier/Mon%20livre.kepub.epub"));
        Assert.Equal("Noël à Paris",
            KoboBookMatcher.FileNameStem("file:///mnt/onboard/No%C3%ABl%20%C3%A0%20Paris.epub"));
    }

    [Fact]
    public void ExtraitLaBaseDeNomDesFichiersLocaux()
    {
        // Les DEUX extensions sont gérées des deux côtés (« .kepub.epub »
        // puis « .epub ») — point 3 de la relecture technique.
        Assert.Equal("Mon livre", KoboBookMatcher.LocalFileNameStem(@"bibliotheque\Mon livre.epub"));
        Assert.Equal("Mon livre", KoboBookMatcher.LocalFileNameStem(@"bibliotheque\Mon livre.kepub.epub"));
        Assert.Equal("Mon livre", KoboBookMatcher.LocalFileNameStem("/bibliotheque/Mon livre.epub"));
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
