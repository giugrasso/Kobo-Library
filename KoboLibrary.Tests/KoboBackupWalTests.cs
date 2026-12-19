using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests synthétiques de la compatibilité WAL de KoboBackupService : les
/// connexions de sauvegarde/vérification/restauration sont ReadWrite sans
/// écriture et ne laissent aucun sidecar -wal/-shm sur la source WAL, sur la
/// sauvegarde ni sur la copie restaurée. Aucune Kobo réelle, aucun D:.
/// </summary>
public class KoboBackupWalTests : IDisposable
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

    [Fact]
    public void SauvegardeBaseWal_NeLaisseAucunSidecarEtSourceInchangee()
    {
        var dossier = Dossier("sauvegarde-wal");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "source"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", avant.Integrite);
        Assert.False(avant.SidecarsPresents);
        Assert.Equal("wal", LireModeJournal(db));

        var service = new KoboBackupService(new KoboConnectionManager(), Path.Combine(dossier, "backups"));
        var result = service.CreateVerifiedBackup(device);

        Assert.True(result.Success, result.Message);
        Assert.True(result.Verified);
        Assert.NotNull(result.BackupPath);
        Assert.True(File.Exists(result.BackupPath));

        // Source inchangée (SHA, taille, identité, mtime, intégrité) et sans sidecars.
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.True(KoboValidationSupport.SnapshotsEgaux(avant, apres));
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));

        // La sauvegarde est un fichier indépendant, intègre, sans sidecars.
        var snapBackup = KoboValidationSupport.CapturerSnapshot(result.BackupPath!);
        Assert.Equal("ok", snapBackup.Integrite);
        Assert.False(snapBackup.SidecarsPresents);
        Assert.False(File.Exists(result.BackupPath! + "-wal"));
        Assert.False(File.Exists(result.BackupPath! + "-shm"));
        Assert.NotEqual(avant.Identite, snapBackup.Identite);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(result.BackupPath!));

        // Manifeste : SHA de la sauvegarde (différent de la source — jamais comparé).
        var manifest = KoboBackupService.ReadManifest(result.BackupPath!);
        Assert.NotNull(manifest);
        var backupSha = KoboValidationSupport.Sha256(result.BackupPath!);
        Assert.Equal(backupSha, manifest!.Sha256);
        Assert.Equal(KoboValidationSupport.Taille(result.BackupPath!), manifest.SizeBytes);
        Assert.Equal("ok", manifest.IntegrityResult);
        Assert.Equal(176, manifest.DbVersion);
        Assert.NotEqual(avant.Sha256, backupSha);

        // La vérification ne laisse pas de sidecars et ne modifie pas la sauvegarde.
        var (exists, manifestOk, integrityOk, verifyMessage) = service.VerifyBackup(result.BackupPath!);
        Assert.True(exists && manifestOk && integrityOk, verifyMessage);
        Assert.Equal(backupSha, KoboValidationSupport.Sha256(result.BackupPath!));
        Assert.False(File.Exists(result.BackupPath! + "-wal"));
        Assert.False(File.Exists(result.BackupPath! + "-shm"));
    }

    [Fact]
    public void RestaurationBackupWal_NeLaisseAucunSidecarSurCopieNiSurSauvegarde()
    {
        var dossier = Dossier("restauration-wal");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "source"));
        var device = DevicePour(db);
        var tablesSource = KoboValidationSupport.DumpTablesRw(db, "Bookmark", "WordList");
        var service = new KoboBackupService(new KoboConnectionManager(), Path.Combine(dossier, "backups"));
        var backup = service.CreateVerifiedBackup(device);
        Assert.True(backup.Success, backup.Message);
        var backupSha = KoboValidationSupport.Sha256(backup.BackupPath!);

        var destination = Path.Combine(dossier, "restauration", "KoboReader.sqlite");
        var restore = service.RestoreVerifiedBackup(backup.BackupPath!, destination);

        Assert.True(restore.Success, restore.Message);
        Assert.True(restore.Verified);
        var snapDest = KoboValidationSupport.CapturerSnapshot(destination);
        Assert.Equal("ok", snapDest.Integrite);
        Assert.False(snapDest.SidecarsPresents);
        Assert.False(File.Exists(destination + "-wal"));
        Assert.False(File.Exists(destination + "-shm"));
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(destination));
        Assert.Equal(tablesSource, KoboValidationSupport.DumpTablesRw(destination, "Bookmark", "WordList"));

        // La sauvegarde d'origine n'est ni modifiée ni accompagnée de sidecars.
        Assert.Equal(backupSha, KoboValidationSupport.Sha256(backup.BackupPath!));
        Assert.False(File.Exists(backup.BackupPath! + "-wal"));
        Assert.False(File.Exists(backup.BackupPath! + "-shm"));
        var snapBackup = KoboValidationSupport.CapturerSnapshot(backup.BackupPath!);
        Assert.Equal("ok", snapBackup.Integrite);
        Assert.False(snapBackup.SidecarsPresents);
    }

    [Fact]
    public void SauvegardeApresLectureReadOnly_NettoieLesSidecarsSansModifierLaSource()
    {
        var dossier = Dossier("apres-readonly");
        var db = KoboValidationSupport.CreerBase(Path.Combine(dossier, "source"));
        var device = DevicePour(db);
        var avant = KoboValidationSupport.CapturerSnapshot(db);

        // Simule l'artefact d'une lecture ReadOnly antérieure (inspecteur,
        // ancienne version) : -wal 0 o + -shm laissés sur la base WAL.
        using (var ro = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadOnly))
        {
            Assert.Equal("La psy", KoboValidationSupport.LireTitre(ro));
        }
        Assert.True(File.Exists(db + "-wal"));
        Assert.Equal(0, KoboValidationSupport.Taille(db + "-wal"));
        Assert.True(File.Exists(db + "-shm"));
        Assert.True(KoboValidationSupport.Taille(db + "-shm") > 0);

        var service = new KoboBackupService(new KoboConnectionManager(), Path.Combine(dossier, "backups"));
        var result = service.CreateVerifiedBackup(device);

        Assert.True(result.Success, result.Message);
        Assert.False(File.Exists(db + "-wal"));
        Assert.False(File.Exists(db + "-shm"));
        var apres = KoboValidationSupport.CapturerSnapshot(db);
        Assert.Equal("ok", apres.Integrite);
        Assert.Equal(avant.Sha256, apres.Sha256);
        Assert.Equal(avant.Identite, apres.Identite);
        Assert.Equal(avant.Taille, apres.Taille);
        Assert.Equal(avant.MtimeUtc, apres.MtimeUtc);
        Assert.Equal("La psy", KoboValidationSupport.LireTitreRw(result.BackupPath!));
        var snapBackup = KoboValidationSupport.CapturerSnapshot(result.BackupPath!);
        Assert.Equal("ok", snapBackup.Integrite);
        Assert.False(snapBackup.SidecarsPresents);
    }

    private static string? LireModeJournal(string db)
    {
        using var connection = KoboValidationSupport.Ouvrir(db, SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA journal_mode;";
        return command.ExecuteScalar()?.ToString();
    }
}
