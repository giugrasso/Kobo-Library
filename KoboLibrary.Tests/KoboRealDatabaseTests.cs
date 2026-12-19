using KoboLibrary.Data;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Xunit;
using Xunit.Abstractions;

namespace KoboLibrary.Tests;

/// <summary>
/// Test sur une COPIE de la vraie base KoboReader.sqlite, déposée dans
/// <c>Samples/kobo/</c> à la racine du dépôt (ignoré par Git — aucune fixture
/// binaire n'est suivie ; même motif que <see cref="SamplesEpubTests"/>).
/// Passe silencieusement si la copie est absente.
/// Vérifie en LECTURE SEULE : inspection du schéma, import complet, et absence
/// de toute modification du fichier (SHA-256 avant/après) — point 7 de la
/// relecture technique : commencer par les tests sur une copie de la base
/// réelle, avant toute écriture sur la liseuse.
/// </summary>
public class KoboRealDatabaseTests(ITestOutputHelper output)
{
    [Fact]
    public void CopieDeLaBaseReelleLectureSeuleSuccesEtFichierInchange()
    {
        var databasePath = FindRealDatabaseCopy();
        if (databasePath is null)
        {
            output.WriteLine(
                "Samples/kobo/KoboReader.sqlite absent — test sur copie réelle ignoré. " +
                "Copier la base de la liseuse via le harnais de diagnostic (mode --copier, " +
                "sqlite3_backup) puis rejouer.");
            return;
        }

        var before = LibraryService.ComputeSha256(databasePath);
        var device = new KoboDeviceInfo(
            Path.GetDirectoryName(databasePath)!, "copie-réelle", databasePath);

        var root = Path.Combine(Path.GetTempPath(), "kobolibrary-real-db-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            var library = new LibraryService(root);
            var database = new LibraryDatabase(library.DatabasePath);
            var connections = new KoboConnectionManager();
            var inspector = new KoboDatabaseInspector(connections);
            var sync = new KoboSyncService(
                new KoboDeviceDetector(),
                connections,
                inspector,
                new KoboSchemaAdapter(),
                new KoboBackupService(connections, Path.Combine(root, "backups")),
                new KoboReadingDataImporter(connections, inspector),
                new KoboSyncRepository(database),
                new KoboSyncHistoryService(database),
                library);

            var result = sync.RunReadOnlySync(device);

            output.WriteLine($"Schéma : {result.Assessment?.Status} — famille {result.Assessment?.Family} " +
                $"(DbVersion {result.Schema?.DbVersion?.ToString() ?? "?"}, journal {result.Schema?.JournalMode})");
            output.WriteLine($"Import : {result.Import?.ReadingStates} état(s) de lecture, " +
                $"{result.Import?.Annotations} annotation(s), {result.Import?.Words} mot(s)");
            output.WriteLine($"Liens automatiques : {result.Import?.AutoLinks.Count}, " +
                $"suggestions : {result.Import?.Suggestions.Count}, conflits : {result.Conflicts.Count}");
            foreach (var warning in result.Import?.Warnings ?? [])
                output.WriteLine($"⚠ {warning}");

            Assert.True(result.Success, result.Message);
            Assert.Equal(KoboSchemaStatus.Known, result.Assessment!.Status);
            Assert.NotNull(result.Import);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                try { Directory.Delete(root, recursive: true); }
                catch (IOException) { /* verrou résiduel */ }
            }
        }

        var after = LibraryService.ComputeSha256(databasePath);
        Assert.Equal(before, after); // lecture seule : aucun octet n'a été modifié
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