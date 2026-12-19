using System.IO;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Résultat d'une opération de sauvegarde : succès, chemin du fichier,
/// vérification (contrôle d'intégrité) effectuée sur la copie elle-même.</summary>
public sealed record KoboBackupResult(bool Success, string? BackupPath, bool Verified, string Message);

/// <summary>
/// Sauvegarde datée et VÉRIFIÉE de KoboReader.sqlite avant toute opération
/// d'écriture sur la liseuse (phase ultérieure ; la sauvegarde vérifiée est
/// déjà utilisable en diagnostic). Règles :
/// <list type="bullet">
///   <item><description>Copie via l'API de sauvegarde SQLite en ligne
///   (sqlite3_backup) depuis une connexion lecture seule : snapshot cohérent,
///   fichiers WAL/-shm pris en compte par SQLite — jamais de simple
///   File.Copy du fichier principal seul, ni de copie principale + -wal +
///   -shm (aucune garantie de cohérence si la base peut être modifiée
///   pendant la copie ; cf. <see cref="KoboConnectionManager"/>).</description></item>
///   <item><description>Nom daté unique : une sauvegarde valide n'est jamais
///   écrasée ni remplacée par une autre.</description></item>
///   <item><description>La copie est vérifiée (PRAGMA integrity_check ouvert
///   sur la copie) avant d'être annoncée comme exploitable ; une copie non
///   vérifiée est supprimée (seule la copie qu'on vient de créer) et le
///   résultat est un échec.</description></item>
///   <item><description>Si aucun snapshot fiable ne peut être produit
///   (ouverture source impossible — <see cref="KoboDeviceAccessException"/>),
///   l'opération est INTERROMPUE : aucune sauvegarde partielle n'est
///   annoncée comme valide.</description></item>
/// </list>
/// </summary>
public sealed class KoboBackupService
{
    /// <summary>Dossier des sauvegardes (Documents\KoboLibrary\KoboBackups).</summary>
    public string BackupFolder { get; }

    private readonly KoboConnectionManager _connections;

    public KoboBackupService(KoboConnectionManager connections, string? backupFolder = null)
    {
        _connections = connections;
        BackupFolder = backupFolder
            ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "KoboLibrary", "KoboBackups");
    }

    /// <summary>Crée une sauvegarde datée et la vérifie. Ne lève jamais :
    /// retourne un <see cref="KoboBackupResult"/> (échec détaillé en français).</summary>
    public KoboBackupResult CreateVerifiedBackup(KoboDeviceInfo device)
    {
        Directory.CreateDirectory(BackupFolder);
        var backupPath = UniqueBackupPath();

        try
        {
            _connections.EnsureDevicePresent(device);

            // Source en lecture seule ; l'API de sauvegarde gère le WAL.
            using (var source = _connections.OpenReadOnly(device))
            using (var destination = new SqliteConnection($"Data Source={backupPath};Pooling=False"))
            {
                destination.Open();
                // API de sauvegarde SQLite en ligne (sqlite3_backup) : snapshot
                // cohérent, fichiers WAL/-shm gérés par SQLite elle-même.
                source.BackupDatabase(destination, "main", "main");
            }

            _connections.EnsureDevicePresent(device);

            // Vérification de la copie elle-même : intégrité + table content lisible.
            using (var verification = new SqliteConnection($"Data Source={backupPath};Pooling=False;Mode=ReadOnly"))
            {
                verification.Open();
                var (ok, message) = KoboConnectionManager.CheckIntegrity(verification);
                if (!ok)
                {
                    DeleteOwnBackup(backupPath);
                    return new KoboBackupResult(false, null, false,
                        $"Sauvegarde non vérifiée (intégrité : {message}) — abandonnée, aucune sauvegarde existante n'a été touchée.");
                }

                using var command = verification.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM content;";
                var rows = command.ExecuteScalar();
                return new KoboBackupResult(true, backupPath, true,
                    $"Sauvegarde vérifiée : {backupPath} (intégrité ok, table content : {rows} ligne(s)).");
            }
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            DeleteOwnBackup(backupPath);
            return new KoboBackupResult(false, null, false, $"Liseuse déconnectée pendant la sauvegarde : {ex.Message}");
        }
        catch (KoboDeviceAccessException ex)
        {
            DeleteOwnBackup(backupPath);
            return new KoboBackupResult(false, null, false,
                $"Aucun snapshot fiable possible — sauvegarde interrompue : {ex.Message}");
        }
        catch (IOException ex)
        {
            DeleteOwnBackup(backupPath);
            return new KoboBackupResult(false, null, false, $"Échec de sauvegarde (E/S) : {ex.Message}");
        }
        catch (SqliteException ex)
        {
            DeleteOwnBackup(backupPath);
            return new KoboBackupResult(false, null, false, $"Échec de sauvegarde (SQLite) : {ex.Message}");
        }
    }

    /// <summary>Nom daté unique — n'écrase jamais une sauvegarde existante.</summary>
    private string UniqueBackupPath()
    {
        var candidate = Path.Combine(BackupFolder,
            $"KoboReader-{DateTime.UtcNow:yyyyMMdd-HHmmss}.sqlite");
        var suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(BackupFolder,
                $"KoboReader-{DateTime.UtcNow:yyyyMMdd-HHmmss} ({suffix}).sqlite");
            suffix++;
        }
        return candidate;
    }

    /// <summary>Supprime UNIQUEMENT la copie que cette méthode vient de créer
    /// (non vérifiée ou partielle) — jamais une sauvegarde antérieure.</summary>
    private static void DeleteOwnBackup(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // La copie résiduelle sera signalee par le message d'échec.
        }
    }
}
