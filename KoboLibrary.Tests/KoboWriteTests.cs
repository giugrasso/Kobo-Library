using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests d'intégration du mécanisme d'écriture du LOT A (métadonnées
/// bibliographiques dans la table content) sur des copies SYNTHÉTIQUES de
/// KoboReader.sqlite (voir <see cref="KoboDatabaseBuilder"/>) : titre, auteur,
/// série et tome, modifications multiples, échec au milieu d'une transaction,
/// rollback, nombre de lignes inattendu, ContentID introuvable, ISBN
/// différents, déconnexion simulée, base verrouillée, réouverture, persistance
/// après réindexation simulée, conservation de toutes les autres colonnes et
/// des données de lecture/annotations, restauration ciblée (et son refus
/// conservateur). Scénarios du cahier des charges « Dernière revue avant
/// activation du lot A », points 2 à 4.
///
/// Ces tests n'activent RIEN sur la liseuse réelle : le mécanisme
/// <see cref="KoboContentWriter"/> n'est appelé que par eux, jamais par
/// l'interface (<c>DeviceWritesAllowed</c> reste false).
/// </summary>
public class KoboWriteTests : IDisposable
{
    private readonly string _libraryRoot =
        Path.Combine(Path.GetTempPath(), "kobolibrary-kobo-write-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_libraryRoot))
        {
            try { Directory.Delete(_libraryRoot, recursive: true); }
            catch (IOException) { /* verrou résiduel */ }
        }
    }

    private LibraryService CreateLibrary() => new(_libraryRoot);

    private (KoboContentWriter Writer, KoboWriteJournalRepository Journal, KoboBackupService Backup)
        CreateWriter(LibraryService library, KoboConnectionManager? connections = null)
    {
        var database = new LibraryDatabase(library.DatabasePath);
        connections ??= new KoboConnectionManager();
        var journal = new KoboWriteJournalRepository(database);
        var backup = new KoboBackupService(
            connections, Path.Combine(_libraryRoot, "backups-" + Guid.NewGuid().ToString("N")));
        return (new KoboContentWriter(connections, backup, journal), journal, backup);
    }

    private static Book LocalBook(string contentId, string title, string author,
        string series = "", string volume = "", string isbn = "") => new()
    {
        Title = title,
        Author = author,
        Series = series,
        VolumeNumber = volume,
        Isbn = isbn.Length > 0 ? isbn : null,
        KoboContentId = contentId,
    };

    // ---- helpers base de la liseuse simulée -----------------------------------

    private static void ExecuteOnDevice(string dbPath, string sql)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static void SetDeviceColumn(string dbPath, string column, string contentId, string value) =>
        ExecuteOnDevice(dbPath,
            $"UPDATE content SET \"{column}\" = '{value.Replace("'", "''")}' WHERE ContentID = '{contentId}';");

    private static string ReadDeviceValue(string dbPath, string column, string contentId)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT \"{column}\" FROM content WHERE ContentID = $contentId;";
        command.Parameters.AddWithValue("$contentId", contentId);
        var value = command.ExecuteScalar();
        return value is null or DBNull ? "" : value.ToString() ?? "";
    }

    /// <summary>Coupes instantanées de toutes les colonnes d'une ligne content
    /// (valeur TEXT ; NULL rendue vide) — pour vérifier la conservation des
    /// colonnes non concernées.</summary>
    private static Dictionary<string, string> ReadContentRow(string dbPath, string contentId)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM content WHERE ContentID = $contentId;";
        command.Parameters.AddWithValue("$contentId", contentId);
        var row = new Dictionary<string, string>(StringComparer.Ordinal);
        using var reader = command.ExecuteReader();
        if (reader.Read())
            for (var i = 0; i < reader.FieldCount; i++)
                row[reader.GetName(i)] = reader.IsDBNull(i) ? "" : reader.GetValue(i).ToString() ?? "";
        return row;
    }

    /// <summary>Empreinte textuelle de toutes les lignes d'une table
    /// (Bookmark, WordList) — données de lecture/annotations à ne jamais
    /// toucher.</summary>
    private static string DumpTable(string dbPath, string table)
    {
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM \"{table}\" ORDER BY 1, 2, 3;";
        var lines = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var values = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                values[i] = reader.IsDBNull(i) ? "<null>" : reader.GetValue(i).ToString() ?? "";
            lines.Add(string.Join("\u0001", values));
        }
        return string.Join("\n", lines);
    }

    // ---- écritures simples -----------------------------------------------------

    [Fact]
    public void ModificationDeTitreEcritEtJournalisee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Ancien titre", "Auteur Un", isbn: "9782290353431");
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(
            LocalBook("g1", "Nouveau titre", "Auteur Un", isbn: "9782290353431"), device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(["Title"], outcome.ModifiedColumns);
        Assert.Equal("Nouveau titre", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        // Auteur inchangé (déjà identique côté liseuse).
        Assert.Equal("Auteur Un", ReadDeviceValue(device.DatabasePath, "Attribution", "g1"));

        var entry = Assert.Single(journal.GetEntries("g1"));
        Assert.Equal("Title", entry.ColumnName);
        Assert.Equal("Ancien titre", entry.OldValue);
        Assert.Equal("Nouveau titre", entry.NewValue);
        Assert.Equal(176, entry.DbVersion);
        Assert.NotEmpty(entry.SyncId);
        Assert.NotEmpty(entry.WrittenAt);

        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Success, batch.Status);
        Assert.Equal(176, batch.DbVersion);
        Assert.Equal("ok", batch.IntegrityBefore);
        Assert.Equal("ok", batch.IntegrityAfter);
    }

    [Fact]
    public void ValeurLocaleVideOuPlaceholderNEffaceJamaisLaLiseuse()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre liseuse", "Auteur liseuse",
            series: "Série liseuse", seriesNumber: "2");
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var book = new Book
        {
            Title = "Titre liseuse",
            Author = Book.PlaceholderAuthor,
            Series = "",
            VolumeNumber = "   ",
            KoboContentId = "g1",
        };

        var outcome = writer.PushMetadata(book, device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Empty(outcome.ModifiedColumns);
        Assert.Equal("Auteur liseuse", ReadDeviceValue(device.DatabasePath, "Attribution", "g1"));
        Assert.Equal("Série liseuse", ReadDeviceValue(device.DatabasePath, "Series", "g1"));
        Assert.Equal("2", ReadDeviceValue(device.DatabasePath, "SeriesNumber", "g1"));
        Assert.Empty(journal.GetEntries("g1"));
    }

    [Fact]
    public void ModificationDauteurEcriteSeule()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre inchangé", "Ancien auteur");
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre inchangé", "Nouvel auteur"), device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(["Attribution"], outcome.ModifiedColumns);
        Assert.Equal("Nouvel auteur", ReadDeviceValue(device.DatabasePath, "Attribution", "g1"));
        Assert.Equal("Titre inchangé", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        Assert.Single(journal.GetEntries("g1"));
    }

    [Fact]
    public void ModificationDeSerieEtNumeroDeTome()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Livre de série", "Auteur Un");
        SetDeviceColumn(builder.DatabasePath, "Series", "g1", "Trilogie d'origine");
        SetDeviceColumn(builder.DatabasePath, "SeriesNumber", "g1", "1");
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(
            LocalBook("g1", "Livre de série", "Auteur Un", series: "Trilogie corrigée", volume: "2"),
            device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(["Series", "SeriesNumber"], outcome.ModifiedColumns);
        Assert.Equal("Trilogie corrigée", ReadDeviceValue(device.DatabasePath, "Series", "g1"));
        Assert.Equal("2", ReadDeviceValue(device.DatabasePath, "SeriesNumber", "g1"));

        var entries = journal.GetEntries("g1");
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.ColumnName == "Series" && e.OldValue == "Trilogie d'origine"
            && e.NewValue == "Trilogie corrigée");
        Assert.Contains(entries, e => e.ColumnName == "SeriesNumber" && e.OldValue == "1" && e.NewValue == "2");
    }

    [Fact]
    public void PlusieursModificationsSurUnMemeLivre()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre initial", "Auteur initial", isbn: "9782290353431");
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(
            LocalBook("g1", "Titre final", "Auteur final", series: "Série", volume: "3",
                isbn: "9782290353431"),
            device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(["Title", "Attribution", "Series", "SeriesNumber"], outcome.ModifiedColumns);
        Assert.Equal("Titre final", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        Assert.Equal("Auteur final", ReadDeviceValue(device.DatabasePath, "Attribution", "g1"));
        Assert.Equal("Série", ReadDeviceValue(device.DatabasePath, "Series", "g1"));
        Assert.Equal("3", ReadDeviceValue(device.DatabasePath, "SeriesNumber", "g1"));
        Assert.Equal(4, journal.GetEntries("g1").Count);
        // Une seule instruction UPDATE : un seul lot, une seule sauvegarde.
        Assert.Single(journal.GetRecentBatches());
    }

    [Fact]
    public void AucuneModificationNecessaireNEcritRien()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur");
        var device = builder.Build();
        var (writer, journal, backup) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre", "Auteur"), device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Empty(outcome.ModifiedColumns);
        Assert.Contains("aucune modification", outcome.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(journal.GetEntries("g1"));
        // Aucune écriture => aucune sauvegarde nécessaire.
        Assert.Empty(Directory.Exists(backup.BackupFolder)
            ? Directory.GetFiles(backup.BackupFolder) : []);
    }

    // ----garde-fous : rollback, lignes, ContentID, ISBN -------------------------

    [Fact]
    public void EchecAuMilieuDeLaTransactionAnnuleLEcriture()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre d'origine", "Auteur");
        // Trigger de test : toute modification du titre échoue (RAISE(ABORT)).
        ExecuteOnDevice(builder.DatabasePath, """
            CREATE TRIGGER trg_test_abort BEFORE UPDATE ON content
            WHEN NEW.Title <> OLD.Title
            BEGIN
                SELECT RAISE(ABORT, 'echec simulate');
            END;
            """);
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);

        Assert.False(outcome.Success);
        Assert.Contains("annulée", outcome.Message);
        // La liseuse est intacte : aucune écriture partielle.
        Assert.Equal("Titre d'origine", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        // Rien journalisé comme écrit ; le lot porte l'échec.
        Assert.Empty(journal.GetEntries("g1"));
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Failed, batch.Status);
    }

    [Fact]
    public void NombreDeLignesInattenduProvoqueUnRollback()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre d'origine", "Auteur");
        // Trigger de test : l'UPDATE ne modifie aucune ligne (RAISE(IGNORE)) —
        // le nombre de lignes modifiées (0) diffère de l'attendu (1).
        ExecuteOnDevice(builder.DatabasePath, """
            CREATE TRIGGER trg_test_ignore BEFORE UPDATE ON content
            BEGIN
                SELECT RAISE(IGNORE);
            END;
            """);
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);

        Assert.False(outcome.Success);
        Assert.Contains("ligne(s) modifiée(s)", outcome.Message);
        Assert.Equal("Titre d'origine", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        Assert.Empty(journal.GetEntries("g1"));
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.RolledBack, batch.Status);
    }

    [Fact]
    public void ContentIDIntrouvableEcritureRefusee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur");
        var device = builder.Build();
        var (writer, journal, backup) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("gid/inexistant", "Titre", "Auteur"), device);

        Assert.False(outcome.Success);
        Assert.Contains("n'existe plus", outcome.Message);
        Assert.Empty(journal.GetEntries("gid/inexistant"));
        // Aucun écriture tentée => aucune sauvegarde produite.
        Assert.False(Directory.Exists(backup.BackupFolder)
            && Directory.GetFiles(backup.BackupFolder).Length > 0);
    }

    [Fact]
    public void LivreNonLieAEcritureRefusee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur");
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        var book = LocalBook("g1", "Titre", "Auteur");
        book.KoboContentId = "";
        var outcome = writer.PushMetadata(book, device);

        Assert.False(outcome.Success);
        Assert.Contains("lien", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LigneQuiNestPlusUnLivreRefusee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur");
        // La ligne passe en type non-livre (ContentType différent de 6).
        ExecuteOnDevice(builder.DatabasePath, "UPDATE content SET ContentType = '1' WHERE ContentID = 'g1';");
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);

        Assert.False(outcome.Success);
        Assert.Equal("Titre", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
    }

    [Fact]
    public void IsbnDifferentsEcritureRefusee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur", isbn: "978-2-290-35343-1");
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        // Même ISBN après normalisation (ponctuation) : accepté.
        var accepted = writer.PushMetadata(
            LocalBook("g1", "Titre modifié", "Auteur", isbn: "9782290353431"), device);
        Assert.True(accepted.Success, accepted.Message);

        // ISBN réellement différent : édition différente, refus.
        builder.AddBook("g2", "Autre édition", "Auteur", isbn: "9782000000009");
        var device2 = builder.Build();
        var (writer2, _, _) = CreateWriter(CreateLibrary());
        var refused = writer2.PushMetadata(
            LocalBook("g2", "Autre édition", "Auteur", isbn: "9782290353431"), device2);
        Assert.False(refused.Success);
        Assert.Contains("édition", refused.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Autre édition", ReadDeviceValue(device2.DatabasePath, "Title", "g2"));
    }

    // ---- déconnexion, verrou, réouverture, réindexation ------------------------

    [Fact]
    public void LiseuseDeconnecteeEcritureInterrompue()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur");
        builder.Build();
        Directory.Delete(builder.DeviceDirectory, recursive: true); // débranchement simulé
        var device = new KoboDeviceInfo(
            builder.DeviceDirectory, "KOBOeReader-simulee", builder.DatabasePath);
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);

        Assert.False(outcome.Success);
        Assert.Contains("déconnectée", outcome.Message);
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Failed, batch.Status);
    }

    [Fact]
    public void BaseVerrouilleeEcritureRefusee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre d'origine", "Auteur");
        var device = builder.Build();
        // Délai d'attente réduit : la base verrouillée doit interrompre
        // l'opération rapidement, jamais l'attendre indéfiniment.
        var connections = new KoboConnectionManager { WriteBusyTimeoutSeconds = 1 };
        var (writer, journal, _) = CreateWriter(CreateLibrary(), connections);

        using (builder.Lock())
        {
            var outcome = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);
            Assert.False(outcome.Success);
            Assert.Contains("SQLite", outcome.Message);
        }

        // Rien n'a été écrit pendant le verrou.
        Assert.Equal("Titre d'origine", ReadDeviceValue(device.DatabasePath, "Title", "g1"));

        // Une fois le verrou libéré, la base redevient écritible.
        var outcomeAfter = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);
        Assert.True(outcomeAfter.Success, outcomeAfter.Message);
        Assert.Equal("Titre modifié", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        Assert.Contains(journal.GetRecentBatches(), b => b.Status == KoboWriteBatchStatuses.Failed);
    }

    [Fact]
    public void ValeursPersisteesApresReouvertureDeLaBase()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur");
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre relu", "Auteur"), device);
        Assert.True(outcome.Success, outcome.Message);

        // Redémarrage simulé : nouvelle connexion, nouvelles instances.
        var (writer2, _, _) = CreateWriter(CreateLibrary());
        var second = writer2.PushMetadata(LocalBook("g1", "Titre relu", "Auteur"), device);
        Assert.True(second.Success);
        Assert.Empty(second.ModifiedColumns); // déjà à jour, rien à réécrire
        Assert.Equal("Titre relu", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
    }

    [Fact]
    public void PersistanceApresReindexationSimulee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur", percentRead: 42);
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre corrigé", "Auteur corrigé"), device);
        Assert.True(outcome.Success, outcome.Message);

        // Activité du firmware simulée : progression de lecture modifiée, puis
        // réécriture complète du fichier (VACUUM = réindexation/compaction).
        ExecuteOnDevice(builder.DatabasePath,
            "UPDATE content SET ___PercentRead = 77, DateLastRead = '2026-12-19 09:00:00' WHERE ContentID = 'g1';");
        ExecuteOnDevice(builder.DatabasePath, "VACUUM;");

        Assert.Equal("Titre corrigé", ReadDeviceValue(builder.DatabasePath, "Title", "g1"));
        Assert.Equal("Auteur corrigé", ReadDeviceValue(builder.DatabasePath, "Attribution", "g1"));
        Assert.Equal("77", ReadDeviceValue(builder.DatabasePath, "___PercentRead", "g1"));
    }

    // ---- conservation des autres colonnes et des données de lecture ------------

    [Fact]
    public void EcritureNeToucheQueLesColonnesDeLaListeBlanche()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur", isbn: "9782290353431",
            percentRead: 42, readStatus: 0, dateLastRead: "2026-12-10 08:30:00",
            timeSpentReading: 3600, imageId: "image-1");
        var device = builder.Build();
        var before = ReadContentRow(device.DatabasePath, "g1");
        var (writer, _, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre nouveau", "Auteur"), device);

        Assert.True(outcome.Success, outcome.Message);
        var after = ReadContentRow(device.DatabasePath, "g1");

        Assert.Equal(before.Keys, after.Keys); // mêmes colonnes, même schéma
        foreach (var (column, value) in before)
        {
            if (outcome.ModifiedColumns.Contains(column))
                Assert.NotEqual(value, after[column]); // seulement les colonnes écrites changent
            else
                Assert.Equal(value, after[column]); // tout le reste est intact
        }
    }

    [Fact]
    public void DonneesDeLectureEtAnnotationsIntactes()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur", percentRead: 42, readStatus: 0,
            dateLastRead: "2026-12-10 08:30:00", timeSpentReading: 3600);
        builder.AddBookmark("bm-1", "g1", text: "citation", annotation: "note", hidden: 1,
            volumeId: "volume-distinct");
        builder.AddWord("sérendipité", "g1");
        var device = builder.Build();
        var bookmarksBefore = DumpTable(device.DatabasePath, "Bookmark");
        var wordsBefore = DumpTable(device.DatabasePath, "WordList");
        var (writer, _, _) = CreateWriter(CreateLibrary());

        var outcome = writer.PushMetadata(LocalBook("g1", "Titre nouveau", "Auteur"), device);

        Assert.True(outcome.Success, outcome.Message);
        Assert.Equal(bookmarksBefore, DumpTable(device.DatabasePath, "Bookmark"));
        Assert.Equal(wordsBefore, DumpTable(device.DatabasePath, "WordList"));
        // Colonnes de lecture de content inchangées.
        Assert.Equal("42", ReadDeviceValue(device.DatabasePath, "___PercentRead", "g1"));
        Assert.Equal("3600", ReadDeviceValue(device.DatabasePath, "TimeSpentReading", "g1"));
        Assert.Equal("2026-12-10 08:30:00", ReadDeviceValue(device.DatabasePath, "DateLastRead", "g1"));
    }

    // ---- restauration ciblée ----------------------------------------------------

    [Fact]
    public void RestaurationCibleeRemetLaValeurDOrigine()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre d'origine", "Auteur");
        var device = builder.Build();
        var (writer, journal, _) = CreateWriter(CreateLibrary());

        var pushed = writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device);
        Assert.True(pushed.Success, pushed.Message);

        var restored = writer.RestoreColumns("g1", ["Title"], device);

        Assert.True(restored.Success, restored.Message);
        Assert.Equal(["Title"], restored.ModifiedColumns);
        Assert.Equal("Titre d'origine", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
        // La restauration est elle-même journalisée (ancienne = valeur écrite,
        // nouvelle = valeur d'origine rétablie).
        var entries = journal.GetEntries("g1");
        Assert.Equal(2, entries.Count);
        Assert.Contains(entries, e => e.ColumnName == "Title"
            && e.OldValue == "Titre modifié" && e.NewValue == "Titre d'origine");
    }

    [Fact]
    public void SecondeRestaurationNeRecreasePasLaValeurIntermediaire()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre d'origine", "Auteur");
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        Assert.True(writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device).Success);
        Assert.True(writer.RestoreColumns("g1", ["Title"], device).Success);

        // Une seconde restauration : la valeur d'origine est déjà rétablie —
        // rien à faire, et surtout pas réécrire la valeur intermédiaire.
        var second = writer.RestoreColumns("g1", ["Title"], device);

        Assert.True(second.Success, second.Message);
        Assert.Empty(second.ModifiedColumns);
        Assert.Equal("Titre d'origine", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
    }

    [Fact]
    public void RestaurationRefuseeSiLaValeurAChangeDepuis()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre d'origine", "Auteur");
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        Assert.True(writer.PushMetadata(LocalBook("g1", "Titre modifié", "Auteur"), device).Success);
        // Quelque chose d'autre (liseuse, utilisateur) modifie la colonne depuis.
        SetDeviceColumn(builder.DatabasePath, "Title", "g1", "Titre externe");

        var restored = writer.RestoreColumns("g1", ["Title"], device);

        // Refus conservateur : jamais d'écrasement d'une valeur inexpliquée.
        Assert.Empty(restored.ModifiedColumns);
        Assert.Contains("refusée", restored.Message);
        Assert.Equal("Titre externe", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
    }

    [Fact]
    public void RestaurationHorsPerimetreOuSansJournalRefusee()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Titre", "Auteur", percentRead: 42);
        var device = builder.Build();
        var (writer, _, _) = CreateWriter(CreateLibrary());

        // Colonne de lecture : hors périmètre du lot A, jamais restaurable.
        var outside = writer.RestoreColumns("g1", ["ReadStatus"], device);
        Assert.Empty(outside.ModifiedColumns);
        Assert.Contains("hors périmètre", outside.Message);
        Assert.Equal("42", ReadDeviceValue(device.DatabasePath, "___PercentRead", "g1"));

        // Contenu jamais modifié par KoboLibrary : rien à restaurer.
        var unknown = writer.RestoreColumns("g1", ["Title"], device);
        Assert.Empty(unknown.ModifiedColumns);
        Assert.Contains("aucune modification journalisée", unknown.Message);
        Assert.Equal("Titre", ReadDeviceValue(device.DatabasePath, "Title", "g1"));
    }
}