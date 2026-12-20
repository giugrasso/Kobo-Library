using KoboLibrary.Data;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>
/// Tests des sauvegardes vérifiées de KoboReader.sqlite (cahier des charges
/// « Dernière revue avant activation du lot A », point 1) : stockage sur le PC,
/// manifeste (SHA-256, taille, date, DbVersion, intégrité), non
/// écrasement/suppression automatique, survie aux crash (écriture atomique,
/// manifeste écrit en dernier), restauration testée sur une copie.
/// </summary>
public class KoboBackupTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-kobo-backup-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { /* verrou résiduel */ }
        }
    }

    private (KoboBackupService Service, KoboDeviceInfo Device) CreateServiceWithDevice()
    {
        var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Premier livre", "Auteur Un");
        var device = builder.Build();
        var connections = new KoboConnectionManager();
        var service = new KoboBackupService(connections, Path.Combine(_root, "backups"));
        return (service, device);
    }

    [Fact]
    public void SauvegardeStockeeSurLePcAvecManifesteComplet()
    {
        var (service, device) = CreateServiceWithDevice();

        var result = service.CreateVerifiedBackup(device);

        Assert.True(result.Success, result.Message);
        Assert.True(result.Verified);
        Assert.NotNull(result.BackupPath);
        // Stockée sur le PC (dossier de sauvegardes), pas sur la « liseuse ».
        Assert.StartsWith(service.BackupFolder, result.BackupPath);
        Assert.False(result.BackupPath!.Contains(Path.Combine(".kobo", "KoboReader.sqlite"),
            StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(result.BackupPath));

        // Manifeste sidecar : SHA-256, taille, date, DbVersion, intégrité.
        var manifest = KoboBackupService.ReadManifest(result.BackupPath);
        Assert.NotNull(manifest);
        Assert.Equal(LibraryService.ComputeSha256(result.BackupPath), manifest!.Sha256);
        Assert.Equal(result.Sha256, manifest.Sha256);
        Assert.Equal(new FileInfo(result.BackupPath).Length, manifest.SizeBytes);
        Assert.Equal(result.SizeBytes, manifest.SizeBytes);
        Assert.True(DateTime.TryParse(manifest.CreatedAtUtc, out var date) && date != default);
        Assert.Equal(176, manifest.DbVersion); // DbVersion de la base simulée
        Assert.Equal(result.DbVersion, manifest.DbVersion);
        Assert.Equal("ok", manifest.IntegrityResult);
    }

    [Fact]
    public void DeuxSauvegardesNeSontJamaisEcrasees()
    {
        var (service, device) = CreateServiceWithDevice();

        var first = service.CreateVerifiedBackup(device);
        var second = service.CreateVerifiedBackup(device);

        Assert.True(first.Success && second.Success);
        Assert.NotEqual(first.BackupPath, second.BackupPath);
        Assert.True(File.Exists(first.BackupPath));
        Assert.True(File.Exists(second.BackupPath));
        // Chaque sauvegarde a son manifeste ; aucun fichier temporaire résiduel
        // (écriture atomique : .part puis déplacement).
        Assert.True(File.Exists(KoboBackupService.ManifestPathFor(first.BackupPath!)));
        Assert.True(File.Exists(KoboBackupService.ManifestPathFor(second.BackupPath!)));
        Assert.Empty(Directory.GetFiles(service.BackupFolder, "*.part-*"));
    }

    [Fact]
    public void VerificationDuneSauvegardeSaine()
    {
        var (service, device) = CreateServiceWithDevice();
        var result = service.CreateVerifiedBackup(device);

        var (exists, manifestOk, integrityOk, message) = service.VerifyBackup(result.BackupPath!);

        Assert.True(exists);
        Assert.True(manifestOk);
        Assert.True(integrityOk);
        Assert.Contains("vérifiée", message);
    }

    [Fact]
    public void SauvegardeSansManifesteNestPasVerifiee()
    {
        // Crash simulé entre la copie et l'écriture du manifeste : le fichier
        // existe mais sans manifeste — il ne doit JAMAIS être annoncé comme
        // vérifiable ni utilisable pour une restauration.
        var (service, device) = CreateServiceWithDevice();
        var result = service.CreateVerifiedBackup(device);
        File.Delete(KoboBackupService.ManifestPathFor(result.BackupPath!));

        var (exists, manifestOk, integrityOk, message) = service.VerifyBackup(result.BackupPath!);

        Assert.True(exists);
        Assert.False(manifestOk);
        Assert.False(integrityOk);
        Assert.Contains("manifeste", message);

        var restore = service.RestoreVerifiedBackup(
            result.BackupPath!, Path.Combine(_root, "restauration.sqlite"));
        Assert.False(restore.Success);
        Assert.Contains("non vérifiée", restore.Message);
    }

    [Fact]
    public void SauvegardeAltereeEstDetectee()
    {
        var (service, device) = CreateServiceWithDevice();
        var result = service.CreateVerifiedBackup(device);

        // Un octet modifié dans la copie : l'empreinte diverge du manifeste.
        var bytes = File.ReadAllBytes(result.BackupPath!);
        bytes[100] ^= 0xFF;
        File.WriteAllBytes(result.BackupPath!, bytes);

        var (exists, manifestOk, _, message) = service.VerifyBackup(result.BackupPath!);

        Assert.True(exists);
        Assert.False(manifestOk);
        Assert.Contains("SHA-256", message);
    }

    [Fact]
    public void SauvegardeVerifieeSurviteAuRedemarrageDeApplication()
    {
        // Une sauvegarde vérifiée est un fichier sur disque : elle reste
        // disponible après un redémarrage complet de l'application (nouveau
        // service, nouveau gestionnaire de connexions) et se revérifie.
        var (service, device) = CreateServiceWithDevice();
        var result = service.CreateVerifiedBackup(device);
        Assert.True(result.Success);

        var restarted = new KoboBackupService(new KoboConnectionManager(), service.BackupFolder);
        var (exists, manifestOk, integrityOk, _) = restarted.VerifyBackup(result.BackupPath!);

        Assert.True(exists);
        Assert.True(manifestOk);
        Assert.True(integrityOk);
    }

    [Fact]
    public void RestaurationTesteeSurUneCopie()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("g1", "Premier livre", "Auteur Un");
        builder.AddBookmark("bm-1", "g1", text: "citation", annotation: "note");
        var device = builder.Build();
        var connections = new KoboConnectionManager();
        var service = new KoboBackupService(connections, Path.Combine(_root, "backups"));

        var backup = service.CreateVerifiedBackup(device);
        Assert.True(backup.Success, backup.Message);
        var backupSha = LibraryService.ComputeSha256(backup.BackupPath!);

        // Modification de la « liseuse » après la sauvegarde.
        using (var connection = new Microsoft.Data.Sqlite.SqliteConnection(
                   $"Data Source={device.DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "UPDATE content SET Title = 'Titre modifié après sauvegarde' WHERE ContentID = 'g1';";
            command.ExecuteNonQuery();
        }

        var destination = Path.Combine(_root, "restauration", "KoboReader.sqlite");
        var restored = service.RestoreVerifiedBackup(backup.BackupPath!, destination);

        Assert.True(restored.Success, restored.Message);
        Assert.True(File.Exists(destination));
        using (var verification = new Microsoft.Data.Sqlite.SqliteConnection(
                   $"Data Source={destination};Pooling=False;Mode=ReadOnly"))
        {
            verification.Open();
            using var command = verification.CreateCommand();
            command.CommandText = "SELECT Title FROM content WHERE ContentID = 'g1';";
            Assert.Equal("Premier livre", command.ExecuteScalar()?.ToString());
            command.CommandText = "SELECT COUNT(*) FROM Bookmark;";
            Assert.Equal(1L, Convert.ToInt64(command.ExecuteScalar()));
            var (ok, _) = KoboConnectionManager.CheckIntegrity(verification);
            Assert.True(ok);
        }
        // La sauvegarde d'origine n'est jamais modifiée par la restauration.
        Assert.Equal(backupSha, LibraryService.ComputeSha256(backup.BackupPath!));
    }

    [Fact]
    public void DossierDeSauvegardesParDefautSurLePC()
    {
        var connections = new KoboConnectionManager();
        var service = new KoboBackupService(connections);

        Assert.Contains("KoboLibrary", service.BackupFolder);
        Assert.Contains("KoboBackups", service.BackupFolder);
        Assert.DoesNotContain(".kobo", service.BackupFolder);
    }

    [Fact]
    public void ListeDesSauvegardesRetourneLesFichiersSansTemporaires()
    {
        var (service, device) = CreateServiceWithDevice();
        var first = service.CreateVerifiedBackup(device);
        var second = service.CreateVerifiedBackup(device);
        Assert.True(first.Success && second.Success);
        File.WriteAllText(Path.Combine(service.BackupFolder, "KoboReader-20000101-000000.sqlite.part-test"), "residu");

        var entries = service.ListBackups();

        Assert.Equal(2, entries.Count);
        Assert.All(entries, e => Assert.True(e.ManifestPresent));
        Assert.All(entries, e => Assert.Equal(176, e.DbVersion));
        Assert.All(entries, e => Assert.Equal("ok", e.IntegrityResult));
        Assert.DoesNotContain(entries, e => e.FileName.Contains(".part-"));
        Assert.Equal(entries.Select(e => e.FileName).OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase),
            entries.Select(e => e.FileName));
    }

    [Fact]
    public void VerificationEtTestRestaurationNeModifientPasLesOriginauxAvecSidecarsOrphelins()
    {
        var (service, device) = CreateServiceWithDevice();
        var backup = service.CreateVerifiedBackup(device);
        Assert.True(backup.Success, backup.Message);

        // Artefacts d'anciennes lectures ReadOnly : -wal 0 o + -shm 32 Ko à
        // côté de la sauvegarde. La vérification ne doit ni les supprimer ni
        // modifier la sauvegarde ou son manifeste.
        File.WriteAllBytes(backup.BackupPath! + "-wal", []);
        File.WriteAllBytes(backup.BackupPath! + "-shm", new byte[32768]);
        var shaBackup = LibraryService.ComputeSha256(backup.BackupPath!);
        var manifestPath = KoboBackupService.ManifestPathFor(backup.BackupPath!);
        var manifestContent = File.ReadAllText(manifestPath);

        var (exists, manifestOk, integrityOk, verifyMessage) = service.VerifyBackup(backup.BackupPath!);
        Assert.True(exists && manifestOk && integrityOk, verifyMessage);

        var test = service.VerifyBackupWithRestoreTest(backup.BackupPath!);
        Assert.True(test.Exists && test.ManifestOk && test.ShaOk && test.IntegrityOk && test.RestoreTestOk, test.Message);
        Assert.Contains("sauvegarde d'origine inchangée", test.Message, StringComparison.OrdinalIgnoreCase);

        // L'original et ses artefacts sont strictement intacts.
        Assert.Equal(shaBackup, LibraryService.ComputeSha256(backup.BackupPath!));
        Assert.Equal(manifestContent, File.ReadAllText(manifestPath));
        Assert.True(File.Exists(backup.BackupPath! + "-wal"));
        Assert.Equal(0, new FileInfo(backup.BackupPath! + "-wal").Length);
        Assert.True(File.Exists(backup.BackupPath! + "-shm"));
        Assert.Equal(32768, new FileInfo(backup.BackupPath! + "-shm").Length);
    }

    [Fact]
    public void TestRestaurationRefuseUneSauvegardeAlteree()
    {
        var (service, device) = CreateServiceWithDevice();
        var backup = service.CreateVerifiedBackup(device);
        Assert.True(backup.Success, backup.Message);

        var bytes = File.ReadAllBytes(backup.BackupPath!);
        bytes[100] ^= 0xFF;
        File.WriteAllBytes(backup.BackupPath!, bytes);

        var test = service.VerifyBackupWithRestoreTest(backup.BackupPath!);

        Assert.True(test.Exists);
        Assert.False(test.ManifestOk);
        Assert.False(test.ShaOk);
        Assert.False(test.IntegrityOk);
        Assert.False(test.RestoreTestOk);
        Assert.Contains("SHA-256", test.Message);
    }
}