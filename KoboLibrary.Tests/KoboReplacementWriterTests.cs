using System.Text;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests du writer de REMPLACEMENT CONTRÔLÉ (Phase 2) sur bases synthétiques
/// WAL dans des dossiers temporaires C: uniquement. Aucune Kobo réelle n'est
/// accédée ; DeviceWritesAllowed reste false ; le writer n'est câblé sur
/// aucune interface. Les crochets internes (StageHook / SameVolumeOverride)
/// servent uniquement à injecter les conditions de refus des tests.
/// </summary>
public class KoboReplacementWriterTests : IDisposable
{
    private readonly KoboValidationSandbox _sandbox = new();

    public void Dispose() => _sandbox.Dispose();

    private string Dossier(string nom)
    {
        var chemin = Path.Combine(_sandbox.Root, nom);
        Directory.CreateDirectory(chemin);
        return chemin;
    }

    private static KoboDeviceInfo DevicePour(string db) =>
        new(Path.GetDirectoryName(db)!, "KOBOeReader-simulee", db);

    private static Book Livre(string title = "La psy [TEST]", string contentId = "x",
        string? isbn = "9782290353431") => new()
    {
        KoboContentId = contentId,
        Title = title,
        Author = "Freida McFadden",
        Series = "Serie test",
        VolumeNumber = "1",
        Isbn = isbn,
    };

    private (KoboReplacementWriter Writer, KoboBackupService Backup, KoboWriteJournalRepository Journal)
        CreerWriter(string dossier, string? nomBibliotheque = null, Func<string, string, bool>? volumeOverride = null)
    {
        var libraryRoot = Path.Combine(dossier, nomBibliotheque ?? "library-" + Guid.NewGuid().ToString("N"));
        var library = new LibraryService(libraryRoot);
        var database = new LibraryDatabase(library.DatabasePath);
        var journal = new KoboWriteJournalRepository(database);
        var connections = new KoboConnectionManager();
        var backup = new KoboBackupService(connections, Path.Combine(dossier, "sauvegardes"));
        var writer = new KoboReplacementWriter(connections, backup, journal)
        {
            SnapshotStabilityDelay = TimeSpan.FromMilliseconds(10),
            SameVolumeOverride = volumeOverride,
        };
        return (writer, backup, journal);
    }

    private static string? LireModeJournal(string db)
    {
        using var connection = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return command.ExecuteScalar()?.ToString();
    }

    private static void AssertAucunFichierDans(string dossier)
    {
        if (Directory.Exists(dossier))
            Assert.Empty(Directory.GetFiles(dossier));
    }

    // ---- succès nominal --------------------------------------------------------

    [Fact]
    public void Nominal_Succes_PreserveColonnesEtTables_EtRestaurationDepuisSauvegarde()
    {
        var dossier = Dossier("nominal");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var colonnesAvant = KoboValidationSupport.LireLigneContentRw(db);
        var tablesAvant = KoboValidationSupport.DumpTablesRw(db, "Bookmark", "WordList");
        Assert.Equal("wal", LireModeJournal(db));
        var (writer, backup, journal) = CreerWriter(dossier);

        string? workingPath = null;
        string? workingIdentity = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "work-ready") return;
            workingPath = ctx.WorkingPath;
            workingIdentity = KoboValidationSupport.Identite(ctx.WorkingPath!);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.True(resultat.Success, resultat.Message);
        Assert.False(string.IsNullOrEmpty(resultat.SyncId));
        Assert.Null(resultat.FailureCode);
        Assert.Equal(["Title"], resultat.ModifiedColumns);
        Assert.Contains(resultat.Steps, s => s.Contains("Snapshot 2 stable", StringComparison.Ordinal));
        Assert.Contains(resultat.Steps, s => s.Contains("Remplacement atomique effectué", StringComparison.Ordinal));
        Assert.Contains(resultat.Steps, s => s.Contains("Vérification après remplacement", StringComparison.Ordinal));

        // Identité, SHA, intégrité et absence de sidecars après remplacement.
        Assert.NotNull(workingIdentity);
        Assert.Equal(workingIdentity, KoboValidationSupport.Identite(db));
        Assert.NotEqual(avant.Identite, KoboValidationSupport.Identite(db));
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.False(apres.SidecarsPresents);
        Assert.NotEqual(avant.Sha256, apres.Sha256);
        Assert.Equal("wal", LireModeJournal(db));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        Assert.NotNull(workingPath);
        Assert.False(File.Exists(workingPath!)); // déplacé vers la cible

        // Colonnes non concernées et tables Bookmark/WordList préservées.
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
        var colonnesApres = KoboValidationSupport.LireLigneContentRw(db);
        Assert.Equal(colonnesAvant.Keys.OrderBy(k => k, StringComparer.Ordinal),
            colonnesApres.Keys.OrderBy(k => k, StringComparer.Ordinal));
        foreach (var cle in colonnesAvant.Keys)
        {
            if (cle == "Title")
                Assert.Equal("La psy [TEST]", colonnesApres[cle]);
            else
                Assert.Equal(colonnesAvant[cle], colonnesApres[cle]);
        }
        Assert.Equal(tablesAvant, KoboValidationSupport.DumpTablesRw(db, "Bookmark", "WordList"));

        // Sauvegarde indépendante, manifeste, jamais comparée au SHA source.
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.True(File.Exists(KoboBackupService.ManifestPathFor(resultat.BackupPath!)));
        var backupSha = KoboValidationSupport.Sha256(resultat.BackupPath!);
        var manifest = KoboBackupService.ReadManifest(resultat.BackupPath!);
        Assert.NotNull(manifest);
        Assert.Equal(backupSha, manifest!.Sha256);
        Assert.Equal(KoboValidationSupport.Taille(resultat.BackupPath!), manifest.SizeBytes);
        Assert.Equal("ok", manifest.IntegrityResult);
        Assert.NotEqual(avant.Sha256, backupSha);
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(resultat.BackupPath!));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(resultat.BackupPath!));
        Assert.False(File.Exists(resultat.BackupPath! + "-wal"));
        Assert.False(File.Exists(resultat.BackupPath! + "-shm"));

        // Journal : lot succès + étapes + entrée par colonne.
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Success, batch.Status);
        Assert.Equal(176, batch.DbVersion);
        Assert.Equal("ok", batch.IntegrityBefore);
        Assert.Equal("ok", batch.IntegrityAfter);
        Assert.Contains("Étapes", batch.Message);
        Assert.Contains("Snapshot 2 stable", batch.Message);
        Assert.Contains("Sauvegarde vérifiée", batch.Message);
        Assert.Contains("Remplacement atomique effectué", batch.Message);
        var entry = Assert.Single(journal.GetEntries("x"));
        Assert.Equal("Title", entry.ColumnName);
        Assert.Equal("La psy", entry.OldValue);
        Assert.Equal("La psy [TEST]", entry.NewValue);
        Assert.Equal(resultat.SyncId, entry.SyncId);

        // Restauration depuis la sauvegarde sur une copie synthétique.
        var destination = Path.Combine(dossier, "restauration", "KoboReader.sqlite");
        var restaure = backup.RestoreVerifiedBackup(resultat.BackupPath!, destination);
        Assert.True(restaure.Success, restaure.Message);
        var snapRestaure = KoboValidationSupport.CapturerSnapshot(destination);
        Assert.Equal("ok", snapRestaure.Integrite);
        Assert.False(snapRestaure.SidecarsPresents);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(destination));
        Assert.Equal(tablesAvant, KoboValidationSupport.DumpTablesRw(destination, "Bookmark", "WordList"));
        Assert.Equal(backupSha, KoboValidationSupport.Sha256(resultat.BackupPath!));
        Assert.False(File.Exists(resultat.BackupPath! + "-wal"));
        Assert.False(File.Exists(resultat.BackupPath! + "-shm"));
    }

    [Fact]
    public void Nominal_AucuneModificationNeNecessiteNiSauvegardeNiRemplacement()
    {
        var dossier = Dossier("sans-changement");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre("La psy"), device));

        Assert.True(resultat.Success, resultat.Message);
        Assert.Empty(resultat.ModifiedColumns);
        Assert.Null(resultat.BackupPath);
        Assert.Contains("aucune modification", resultat.Message, StringComparison.OrdinalIgnoreCase);
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        AssertAucunFichierDans(backup.BackupFolder);
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Success, batch.Status);
        Assert.Empty(journal.GetEntries("x"));
    }

    // ---- cibles occupées / sidecars / snapshots --------------------------------

    [Fact]
    public void CibleOccupee_ParDescripteurBrut_RefusDetenteurWindows()
    {
        var dossier = Dossier("occupee-brut");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        using (var holder = new FileStream(db, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));
            Assert.False(resultat.Success);
            Assert.Equal(KoboReplacementFailureCodes.Holder, resultat.FailureCode);
            Assert.Null(resultat.BackupPath);
            Assert.Contains("détenteur", resultat.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(avant.Sha256, KoboValidationSupport.Sha256(db));
            Assert.Equal(avant.Identite, KoboValidationSupport.Identite(db));
        }

        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
        AssertAucunFichierDans(backup.BackupFolder);
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Failed, batch.Status);
        Assert.Contains("REFUS", batch.Message);
    }

    [Fact]
    public void CibleOccupee_ParConnexionSqliteIdle_RefusDetenteurWindows()
    {
        var dossier = Dossier("occupee-sqlite");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        using (var idle = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite))
        {
            // Connexion ouverte sans requête : handle Windows détenu, aucun sidecar.
            var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));
            Assert.False(resultat.Success);
            Assert.Equal(KoboReplacementFailureCodes.Holder, resultat.FailureCode);
            Assert.Null(resultat.BackupPath);
            Assert.Equal(avant.Sha256, KoboValidationSupport.Sha256(db));
        }
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
        AssertAucunFichierDans(backup.BackupFolder);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void SidecarsPresents_RefusAvantTouteOuvertureOuSauvegarde()
    {
        var dossier = Dossier("sidecars");
        var basePropre = KoboValidationSupport.CreerBase(Path.Combine(dossier, "base"));
        var db = KoboValidationSupport.CreerEtatWalNonCheckpointe(
            basePropre, Path.Combine(dossier, "cible"), "en-attente");
        Assert.True(File.Exists(db + "-wal"));
        Assert.True(KoboValidationSupport.Taille(db + "-wal") > 0);
        var device = DevicePour(db);
        var shaPrincipal = KoboValidationSupport.Sha256(db);
        var identite = KoboValidationSupport.Identite(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.Sidecars, resultat.FailureCode);
        Assert.Null(resultat.BackupPath);
        Assert.True(File.Exists(db + "-wal"));
        Assert.Equal(shaPrincipal, KoboValidationSupport.Sha256(db));
        Assert.Equal(identite, KoboValidationSupport.Identite(db));
        AssertAucunFichierDans(backup.BackupFolder);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void SnapshotsInstables_RefusSansSauvegarde()
    {
        var dossier = Dossier("snapshots");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "snapshot-1") return;
            using var c = KoboValidationSupport.Ouvrir(ctx.TargetPath, SqliteOpenMode.ReadWrite);
            using var command = c.CreateCommand();
            command.CommandText = "UPDATE content SET Title='snapshot-instable' WHERE ContentID='x';";
            command.ExecuteNonQuery();
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.Snapshot, resultat.FailureCode);
        Assert.Null(resultat.BackupPath);
        AssertAucunFichierDans(backup.BackupFolder);
        Assert.Equal("snapshot-instable", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    // ---- sauvegarde invalide / manifeste absent / copie altérée ----------------

    [Fact]
    public void SauvegardeInvalide_RefusEtCibleInchangee()
    {
        var dossier = Dossier("backup-invalide");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "backup-created" || ctx.BackupPath is null) return;
            var bytes = File.ReadAllBytes(ctx.BackupPath);
            bytes[Math.Min(100, bytes.Length - 1)] ^= 0xFF;
            File.WriteAllBytes(ctx.BackupPath, bytes);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.Backup, resultat.FailureCode);
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!)); // sauvegarde non supprimée
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void ManifesteAbsent_RefusEtCibleInchangee()
    {
        var dossier = Dossier("manifeste-absent");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "backup-created" || ctx.BackupPath is null) return;
            File.Delete(KoboBackupService.ManifestPathFor(ctx.BackupPath));
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.Manifest, resultat.FailureCode);
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.False(File.Exists(KoboBackupService.ManifestPathFor(resultat.BackupPath!)));
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal([resultat.BackupPath!], Directory.GetFiles(backup.BackupFolder));
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void CopieTravailAlteree_RefusEtNettoyageTemporaire()
    {
        var dossier = Dossier("travail-modifie");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? workingPath = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "work-ready") return;
            workingPath = ctx.WorkingPath;
            File.AppendAllText(ctx.WorkingPath!, "X");
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.WorkCopy, resultat.FailureCode);
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.NotNull(workingPath);
        Assert.False(File.Exists(workingPath!)); // temporaire nettoyé
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void ModificationTierceDeLaCible_RefusAuSnapshotFinal()
    {
        var dossier = Dossier("tiers");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? workingPath = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "work-ready") return;
            workingPath = ctx.WorkingPath;
            using var c = KoboValidationSupport.Ouvrir(ctx.TargetPath, SqliteOpenMode.ReadWrite);
            using var command = c.CreateCommand();
            command.CommandText = "UPDATE content SET Title='evolution-nickel' WHERE ContentID='x';";
            command.ExecuteNonQuery();
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.TargetChanged, resultat.FailureCode);
        Assert.Equal("evolution-nickel", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        Assert.NotNull(workingPath);
        Assert.False(File.Exists(workingPath!));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.True(backup.VerifyBackup(resultat.BackupPath!).IntegrityOk);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    // ---- volume, diagnostic impossible -----------------------------------------

    [Fact]
    public void VolumeDifferent_RefusSansSauvegarde()
    {
        var dossier = Dossier("volume");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier, volumeOverride: (_, _) => false);

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.Volume, resultat.FailureCode);
        Assert.Null(resultat.BackupPath);
        AssertAucunFichierDans(backup.BackupFolder);
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void CibleAbsente_RefusJournalise()
    {
        var dossier = Dossier("absente");
        var db = Path.Combine(dossier, "absente", "KoboReader.sqlite");
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.TargetMissing, resultat.FailureCode);
        Assert.Null(resultat.BackupPath);
        Assert.False(File.Exists(db));
        AssertAucunFichierDans(backup.BackupFolder);
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Failed, batch.Status);
        Assert.Contains("REFUS", batch.Message);
    }

    [Fact]
    public void CibleCorrompue_RefusEtFichierInchange()
    {
        var dossier = Dossier("corrompue");
        var dir = Path.Combine(dossier, "cible");
        Directory.CreateDirectory(dir);
        var db = Path.Combine(dir, "KoboReader.sqlite");
        var bytes = new byte[1024];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(db, bytes);
        var shaAvant = KoboValidationSupport.Sha256(db);
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Contains(resultat.FailureCode,
            new[] { KoboReplacementFailureCodes.Integrity, KoboReplacementFailureCodes.TargetAccess });
        Assert.Null(resultat.BackupPath);
        Assert.Equal(shaAvant, KoboValidationSupport.Sha256(db));
        AssertAucunFichierDans(backup.BackupFolder);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    // ---- échec du remplacement / échec post-remplacement -----------------------

    [Fact]
    public void EchecDuRemplacement_CibleIntacte_TemporaireNettoye()
    {
        var dossier = Dossier("echec-move");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        FileStream? holder = null;
        string? workingPath = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "before-move") return;
            workingPath = ctx.WorkingPath;
            holder = new FileStream(ctx.TargetPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        };
        try
        {
            var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

            Assert.False(resultat.Success);
            Assert.Equal(KoboReplacementFailureCodes.MoveFailed, resultat.FailureCode);
            Assert.NotNull(resultat.BackupPath);
            Assert.True(File.Exists(resultat.BackupPath!));
            Assert.NotNull(workingPath);
            Assert.False(File.Exists(workingPath!));
            Assert.Equal(avant.Sha256, KoboValidationSupport.Sha256(db));
            Assert.Equal(avant.Identite, KoboValidationSupport.Identite(db));
            Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
        }
        finally
        {
            holder?.Dispose();
        }

        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
    }

    [Fact]
    public void EchecVerificationPostRemplacement_RefusEtSauvegardeRestaurable()
    {
        var dossier = Dossier("echec-post");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "after-move") return;
            File.AppendAllText(ctx.TargetPath, "CORRUPTION-POST-REMPLACEMENT");
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.PostVerification, resultat.FailureCode);
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        var verify = backup.VerifyBackup(resultat.BackupPath!);
        Assert.True(verify.Exists && verify.ManifestOk && verify.IntegrityOk, verify.Message);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
        Assert.Contains("sauvegarde", resultat.Message, StringComparison.OrdinalIgnoreCase);

        // La sauvegarde vérifiée reste restaurable sur une copie synthétique.
        var destination = Path.Combine(dossier, "restauration", "KoboReader.sqlite");
        var restaure = backup.RestoreVerifiedBackup(resultat.BackupPath!, destination);
        Assert.True(restaure.Success, restaure.Message);
        var snap = KoboValidationSupport.CapturerSnapshot(destination);
        Assert.Equal("ok", snap.Integrite);
        Assert.False(snap.SidecarsPresents);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(destination));
    }

    // ---- garde-fous logiques (ContentID, ISBN, liste blanche) ------------------

    [Fact]
    public void ContentIdIntrouvable_EtIsbnDifferent_RefusesSansSauvegarde()
    {
        var dossier = Dossier("garde-fous");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        var (writer, backup, journal) = CreerWriter(dossier);

        var introuvable = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(contentId: "inconnu"), device));
        Assert.False(introuvable.Success);
        Assert.Equal(KoboReplacementFailureCodes.ContentMissing, introuvable.FailureCode);
        Assert.Null(introuvable.BackupPath);

        var isbnDifferent = writer.ReplaceMetadata(new KoboReplacementRequest(
            Livre(isbn: "9782000000009"), device));
        Assert.False(isbnDifferent.Success);
        Assert.Equal(KoboReplacementFailureCodes.IsbnMismatch, isbnDifferent.FailureCode);
        Assert.Null(isbnDifferent.BackupPath);

        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        AssertAucunFichierDans(backup.BackupFolder);
        Assert.Equal(2, journal.GetRecentBatches().Count);
    }

    // ---- Compatibilité FAT32 — identité post-remplacement informative -----------
    // L'adaptation FAT32 est implémentée : l'identité de fichier après
    // remplacement n'est plus bloquante (elle est tracée dans les étapes),
    // tandis que taille, SHA-256, intégrité, schéma/DbVersion, colonnes,
    // nombre de livres/lignes content, Bookmark/WordList, mode journal,
    // absence de -wal/-shm/-journal et sauvegarde préopération re-vérifiée
    // restent strictement bloquants.

    private static void RemplacerParNouveauFichier(string chemin, byte[] contenu)
    {
        var temporaire = chemin + ".fat32-sim-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(temporaire, contenu);
        File.Move(temporaire, chemin, overwrite: true);
    }

    [Fact]
    public void FAT32_IdentiteConservee_Reussit()
    {
        var dossier = Dossier("fat32-identite-conservee");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var identiteInitiale = KoboValidationSupport.Identite(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? identiteTravail = null;
        string? shaTravail = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "work-ready") return;
            identiteTravail = KoboValidationSupport.Identite(ctx.WorkingPath!);
            shaTravail = KoboValidationSupport.Sha256(ctx.WorkingPath!);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.True(resultat.Success, resultat.Message);
        Assert.Equal(identiteTravail, KoboValidationSupport.Identite(db));
        Assert.NotEqual(identiteInitiale, KoboValidationSupport.Identite(db));
        Assert.Equal(shaTravail, KoboValidationSupport.Sha256(db));
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        Assert.False(File.Exists(db + "-journal"));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.Equal(KoboWriteBatchStatuses.Success, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void FAT32_IdentiteModifieeMemeContenu_ReussitEtTraceInformation()
    {
        var dossier = Dossier("fat32-identite-modifiee");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var identiteInitiale = KoboValidationSupport.Identite(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? identiteTravail = null;
        string? shaTravail = null;
        long tailleTravail = 0;
        string? identiteApresFAT32 = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage == "work-ready")
            {
                identiteTravail = KoboValidationSupport.Identite(ctx.WorkingPath!);
                shaTravail = KoboValidationSupport.Sha256(ctx.WorkingPath!);
                tailleTravail = KoboValidationSupport.Taille(ctx.WorkingPath!);
                return;
            }
            if (ctx.Stage != "after-move") return;
            var contenu = File.ReadAllBytes(ctx.TargetPath);
            RemplacerParNouveauFichier(ctx.TargetPath, contenu); // même contenu, même SHA, nouvelle identité (type FAT32)
            identiteApresFAT32 = KoboValidationSupport.Identite(ctx.TargetPath);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.True(resultat.Success, resultat.Message);
        Assert.Null(resultat.FailureCode);
        Assert.NotNull(identiteTravail);
        Assert.NotNull(identiteApresFAT32);
        Assert.NotEqual(identiteTravail, identiteApresFAT32);
        Assert.NotEqual(identiteInitiale, identiteApresFAT32);
        Assert.Equal(shaTravail, KoboValidationSupport.Sha256(db));
        Assert.Equal(tailleTravail, KoboValidationSupport.Taille(db));
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        Assert.False(File.Exists(db + "-journal"));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        var verify = backup.VerifyBackup(resultat.BackupPath!);
        Assert.True(verify.Exists && verify.ManifestOk && verify.IntegrityOk, verify.Message);
        Assert.Contains(resultat.Steps, s => s.Contains("information non bloquante", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(resultat.Steps, s => s.Contains("sauvegarde préopération vérifiée", StringComparison.OrdinalIgnoreCase));
        var batch = Assert.Single(journal.GetRecentBatches());
        Assert.Equal(KoboWriteBatchStatuses.Success, batch.Status);
        Assert.Equal("Title", Assert.Single(journal.GetEntries("x")).ColumnName);
    }

    [Fact]
    public void FAT32_IdentiteDifferenteSourceEtAncienneDestination_Reussit()
    {
        var dossier = Dossier("fat32-identite-diff-source-dest");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var identiteAncienneDestination = KoboValidationSupport.Identite(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? identiteSourceTravail = null;
        string? identiteNouvelle = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage == "work-ready")
            {
                identiteSourceTravail = KoboValidationSupport.Identite(ctx.WorkingPath!);
                return;
            }
            if (ctx.Stage != "after-move") return;
            var contenu = File.ReadAllBytes(ctx.TargetPath);
            RemplacerParNouveauFichier(ctx.TargetPath, contenu);
            identiteNouvelle = KoboValidationSupport.Identite(ctx.TargetPath);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.True(resultat.Success, resultat.Message);
        Assert.Null(resultat.FailureCode);
        Assert.NotNull(identiteSourceTravail);
        Assert.NotNull(identiteNouvelle);
        Assert.NotEqual(identiteSourceTravail, identiteNouvelle);
        Assert.NotEqual(identiteAncienneDestination, identiteNouvelle);
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal("ok", KoboValidationSupport.IntegriteRw(db));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        Assert.False(File.Exists(db + "-journal"));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(backup.VerifyBackup(resultat.BackupPath!).IntegrityOk);
        Assert.Contains(resultat.Steps, s => s.Contains("différente de la copie de travail", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(KoboWriteBatchStatuses.Success, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void FAT32_ShaIncorrect_Refuse()
    {
        var dossier = Dossier("fat32-sha-incorrect");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "after-move") return;
            // Modification en place : l'identité reste celle du fichier de travail,
            // seul le SHA-256 (et le contenu) change.
            var bytes = File.ReadAllBytes(ctx.TargetPath);
            bytes[0] ^= 0xFF;
            File.WriteAllBytes(ctx.TargetPath, bytes);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.PostVerification, resultat.FailureCode);
        Assert.Contains("SHA-256", resultat.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.True(backup.VerifyBackup(resultat.BackupPath!).IntegrityOk);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
        Assert.Empty(journal.GetEntries("x"));
    }

    [Fact]
    public void FAT32_FichierAbsent_Refuse()
    {
        var dossier = Dossier("fat32-fichier-absent");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "after-move") return;
            File.Delete(ctx.TargetPath);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.PostVerification, resultat.FailureCode);
        Assert.Contains("absente", resultat.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(db));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        var verify = backup.VerifyBackup(resultat.BackupPath!);
        Assert.True(verify.Exists && verify.ManifestOk && verify.IntegrityOk, verify.Message);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void FAT32_FichierRemplaceParUnTiers_Refuse()
    {
        var dossier = Dossier("fat32-tiers");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var identiteInitiale = KoboValidationSupport.Identite(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? identiteTiers = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "after-move") return;
            RemplacerParNouveauFichier(ctx.TargetPath, Encoding.UTF8.GetBytes("CONTENU-TIERS"));
            identiteTiers = KoboValidationSupport.Identite(ctx.TargetPath);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.PostVerification, resultat.FailureCode);
        Assert.NotNull(identiteTiers);
        Assert.NotEqual(identiteInitiale, identiteTiers);
        // L'identité n'est plus bloquante : le refus vient du contenu/SHA-256.
        Assert.Contains("SHA-256", resultat.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("CONTENU-TIERS", File.ReadAllText(db));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(File.Exists(resultat.BackupPath!));
        Assert.True(backup.VerifyBackup(resultat.BackupPath!).IntegrityOk);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }

    [Fact]
    public void FAT32_SauvegardeInvalideeApresRemplacement_RefusPostVerification()
    {
        var dossier = Dossier("fat32-backup-invalidee");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        string? backupPath = null;
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "after-move") return;
            // Simule un remplacement FAT32 valide puis la disparition du
            // manifeste de la sauvegarde préopération après le move.
            var contenu = File.ReadAllBytes(ctx.TargetPath);
            RemplacerParNouveauFichier(ctx.TargetPath, contenu);
            backupPath = ctx.BackupPath;
            if (ctx.BackupPath is not null)
                File.Delete(KoboBackupService.ManifestPathFor(ctx.BackupPath));
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.PostVerification, resultat.FailureCode);
        Assert.Contains("manifeste", resultat.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sauvegarde", resultat.Message, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(backupPath);
        Assert.True(File.Exists(backupPath!)); // sauvegarde conservée
        Assert.False(File.Exists(KoboBackupService.ManifestPathFor(backupPath!)));
        Assert.Equal("La psy [TEST]", KoboValidationSupport.LireTitreRw(db));
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
        Assert.Empty(journal.GetEntries("x"));
    }

    [Fact]
    public void FAT32_SidecarJournalApresRemplacement_RefusPostVerification()
    {
        var dossier = Dossier("fat32-sidecar-journal");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "cible"));
        var device = DevicePour(db);
        var (writer, backup, journal) = CreerWriter(dossier);
        writer.StageHook = ctx =>
        {
            if (ctx.Stage != "after-move") return;
            File.WriteAllBytes(ctx.TargetPath + "-journal", []);
        };

        var resultat = writer.ReplaceMetadata(new KoboReplacementRequest(Livre(), device));

        Assert.False(resultat.Success);
        Assert.Equal(KoboReplacementFailureCodes.PostVerification, resultat.FailureCode);
        Assert.Contains("-journal", resultat.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(db + "-journal"));
        Assert.NotNull(resultat.BackupPath);
        Assert.True(backup.VerifyBackup(resultat.BackupPath!).IntegrityOk);
        Assert.Equal(KoboWriteBatchStatuses.Failed, Assert.Single(journal.GetRecentBatches()).Status);
    }
}
