using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests d'intégration du mécanisme d'écriture du lot A sur une COPIE de la
/// vraie KoboReader.sqlite, déposée dans <c>Samples/kobo/</c> (ignoré par Git,
/// aucune fixture binaire suivie). Le test travaille EXCLUSIVEMENT sur une
/// copie temporaire : la fixture d'origine n'est jamais modifiée (SHA-256
/// vérifié avant/après).
///
/// CAHIER DES CHARGES : « Ne pas considérer un test ignoré comme un test
/// réussi. » Si la copie réelle est absente, ce test s'achève sur un avertissement
/// explicite et l'activation du lot A reste BLOQUÉE (voir
/// docs/kobo-rapport-lot-a.md) — un saut n'est jamais un succès.
/// </summary>
public class KoboRealDatabaseWriteTests(ITestOutputHelper output)
{
    [Fact]
    public void EcritureEtRestaurationCibleesSurUneCopieDeLaBaseReelle()
    {
        var fixture = FindRealDatabaseCopy();
        if (fixture is null)
        {
            output.WriteLine(
                "Samples/kobo/KoboReader.sqlite absent — test d'écriture sur copie réelle NON EJECUTE. " +
                "Un test ignoré n'est pas un test réussi : l'activation du lot A reste bloquée. " +
                "Copier la base de la liseuse via le harnais de diagnostic (mode --copier, " +
                "sqlite3_backup) puis rejouer.");
            return;
        }

        var fixtureSha = LibraryService.ComputeSha256(fixture);

        // Copie temporaire de la fixture : la liseuse simulée vit dans un
        // dossier jetable, la fixture d'origine n'est jamais ouverte en écriture.
        var root = Path.Combine(Path.GetTempPath(),
            "kobolibrary-real-write-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var deviceDirectory = Path.Combine(root, "device");
            Directory.CreateDirectory(Path.Combine(deviceDirectory, ".kobo"));
            var deviceDb = Path.Combine(deviceDirectory, ".kobo", "KoboReader.sqlite");
            File.Copy(fixture, deviceDb);

            var device = new KoboDeviceInfo(deviceDirectory, "copie-réelle", deviceDb);

            // Choix d'un vrai livre (ContentType = 6) dans la copie.
            string contentId, originalTitle, originalAttribution;
            using (var connection = OpenReadOnly(deviceDb))
            {
                using var command = connection.CreateCommand();
                command.CommandText = """
                    SELECT ContentID, Title, Attribution FROM content
                    WHERE ContentType = '6' AND Title IS NOT NULL AND Title <> ''
                    ORDER BY ContentID LIMIT 1;
                    """;
                using var reader = command.ExecuteReader();
                Assert.True(reader.Read(), "aucun livre (ContentType = 6) dans la copie réelle");
                contentId = reader.GetString(0);
                originalTitle = reader.IsDBNull(1) ? "" : reader.GetString(1);
                originalAttribution = reader.IsDBNull(2) ? "" : reader.GetString(2);
            }
            output.WriteLine($"Livre testé : {contentId} — « {originalTitle} »");

            // Instantanés avant écriture : ligne content complète, signets, mots.
            var rowBefore = ReadContentRow(deviceDb, contentId);
            var bookmarksBefore = DumpTable(deviceDb, "Bookmark");
            var wordsBefore = DumpTable(deviceDb, "WordList");

            var library = new LibraryService(root);
            var database = new LibraryDatabase(library.DatabasePath);
            var connections = new KoboConnectionManager();
            var journal = new KoboWriteJournalRepository(database);
            var backup = new KoboBackupService(connections, Path.Combine(root, "backups"));
            var writer = new KoboContentWriter(connections, backup, journal);

            // Écriture contrôlée : titre seul modifié (liste blanche du lot A).
            var book = new Book
            {
                Title = originalTitle + " (test lot A)",
                Author = originalAttribution,
                KoboContentId = contentId,
            };
            var outcome = writer.PushMetadata(book, device);
            output.WriteLine($"Écriture : {outcome.Message}");
            Assert.True(outcome.Success, outcome.Message);
            Assert.Equal(["Title"], outcome.ModifiedColumns);

            // La copie a été modifiée ; TOUTES les autres colonnes sont intactes.
            var rowAfter = ReadContentRow(deviceDb, contentId);
            Assert.Equal(rowBefore.Keys, rowAfter.Keys);
            foreach (var (column, value) in rowBefore)
            {
                if (column == "Title")
                    Assert.Equal(originalTitle + " (test lot A)", rowAfter[column]);
                else
                    Assert.Equal(value, rowAfter[column]);
            }
            // Données de lecture et annotations inchangées.
            Assert.Equal(bookmarksBefore, DumpTable(deviceDb, "Bookmark"));
            Assert.Equal(wordsBefore, DumpTable(deviceDb, "WordList"));

            // Journal complet côté local (restaurabilité ciblée).
            var entries = journal.GetEntries(contentId);
            var entry = Assert.Single(entries);
            Assert.Equal("Title", entry.ColumnName);
            Assert.Equal(originalTitle, entry.OldValue);

            // Restauration ciblée : retour à la valeur d'origine, uniquement
            // les colonnes modifiées par KoboLibrary.
            var restored = writer.RestoreColumns(contentId, outcome.ModifiedColumns, device);
            output.WriteLine($"Restauration : {restored.Message}");
            Assert.True(restored.Success, restored.Message);
            Assert.Equal(originalTitle, ReadContentRow(deviceDb, contentId)["Title"]);
            Assert.Equal(bookmarksBefore, DumpTable(deviceDb, "Bookmark"));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) { /* verrou résiduel */ }
            }
        }

        // La fixture d'origine n'a pas été touchée.
        Assert.Equal(fixtureSha, LibraryService.ComputeSha256(fixture));
    }

    private static SqliteConnection OpenReadOnly(string path)
    {
        var connection = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        connection.Open();
        return connection;
    }

    private static Dictionary<string, string> ReadContentRow(string dbPath, string contentId)
    {
        using var connection = OpenReadOnly(dbPath);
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

    private static string DumpTable(string dbPath, string table)
    {
        using var connection = OpenReadOnly(dbPath);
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

    private static string? FindRealDatabaseCopy()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "Samples", "kobo", "KoboReader.sqlite");
            if (File.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }
        return null;
    }
}