using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Résultat d'une opération de sauvegarde : succès, chemin du fichier,
/// vérification (contrôle d'intégrité) effectuée sur la copie elle-même, et
/// empreinte/taille/version DbVersion consignées dans le manifeste.</summary>
public sealed record KoboBackupResult(
    bool Success,
    string? BackupPath,
    bool Verified,
    string Message,
    string Sha256 = "",
    long SizeBytes = 0,
    int DbVersion = 0);

/// <summary>Manifeste d'une sauvegarde vérifiée (fichier sidecar JSON, écrit
/// EN DERNIER et de manière atomique) : empreinte SHA-256, taille, date,
/// version DbVersion de la base sauvegardée, résultat du contrôle
/// d'intégrité. Une sauvegarde sans manifeste n'est pas considérée comme
/// vérifiée (survie aux crash : le manifeste n'existe que si la sauvegarde
/// est complète et vérifiée).</summary>
public sealed record KoboBackupManifest(
    string FileName,
    string Sha256,
    long SizeBytes,
    string CreatedAtUtc,
    int DbVersion,
    string IntegrityResult);

/// <summary>
/// Sauvegarde datée et VÉRIFIÉE de KoboReader.sqlite — TOUJOURS stockée sur
/// le PC (<c>Documents\KoboLibrary\KoboBackups</c> par défaut), jamais sur la
/// liseuse. Règles :
/// <list type="bullet">
///   <item><description>Copie via l'API de sauvegarde SQLite en ligne
///   (sqlite3_backup) depuis une connexion <c>ReadWrite</c> SANS ÉCRITURE :
///   snapshot cohérent, fichiers WAL pris en compte par SQLite, et aucun
///   sidecar <c>-wal</c>/<c>-shm</c> laissé sur la source (une connexion
///   <c>ReadOnly</c> en laisse sur une base WAL) — jamais de simple
///   File.Copy du fichier principal seul, ni de copie principale + -wal +
///   -shm (aucune garantie de cohérence si la base peut être modifiée
///   pendant la copie ; cf. <see cref="KoboConnectionManager"/>).</description></item>
///   <item><description>Écriture ATOMIQUE : la copie est d'abord produite dans
///   un fichier temporaire du même dossier, puis déplacée (File.Move atomique
///   sur le même volume) sous son nom définitif daté unique — une sauvegarde
///   valide n'est jamais écrasée ni remplacée. En cas de crash en cours de
///   copie, seul le fichier temporaire résiduel existe (jamais un nom
///   définitif partiel).</description></item>
///   <item><description>Chaque sauvegarde vérifiée reçoit un MANIFESTE (sidecar
///   JSON écrit en dernier, atomiquement) : SHA-256, taille, date UTC, version
///   DbVersion, résultat du contrôle d'intégrité. Sans manifeste, la
///   sauvegarde n'est pas annoncée comme vérifiée.</description></item>
///   <item><description>La copie est vérifiée (PRAGMA integrity_check ouvert
///   sur la copie) avant d'être annoncée comme exploitable ; une copie non
///   vérifiée est supprimée (seule la copie qu'on vient de créer) et le
///   résultat est un échec. Une sauvegarde vérifiée n'est JAMAIS supprimée
///   automatiquement par cette classe.</description></item>
///   <item><description>Si aucun snapshot fiable ne peut être produit
///   (ouverture source impossible — <see cref="KoboDeviceAccessException"/>),
///   l'opération est INTERROMPUE : aucune sauvegarde partielle n'est
///   annoncée comme valide.</description></item>
/// </list>
/// </summary>
public sealed class KoboBackupService
{
    /// <summary>Dossier des sauvegardes (Documents\KoboLibrary\KoboBackups) —
    /// TOUJOURS sur le PC.</summary>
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

    /// <summary>Chemin du manifeste (sidecar JSON) d'une sauvegarde.</summary>
    public static string ManifestPathFor(string backupPath) => backupPath + ".manifest.json";

    /// <summary>Crée une sauvegarde datée et la vérifie. Ne lève jamais :
    /// retourne un <see cref="KoboBackupResult"/> (échec détaillé en français).</summary>
    public KoboBackupResult CreateVerifiedBackup(KoboDeviceInfo device)
    {
        // Chemins calculés avant le try (UniqueBackupPath ne dépend pas de
        // l'existence du dossier — File.Exists ne lève pas) pour rester à
        // portée des catch ; la création du dossier est dans le try (le
        // contrat « ne lève jamais » couvre aussi un dossier non créable).
        var finalPath = UniqueBackupPath();
        var tempPath = finalPath + ".part-" + Guid.NewGuid().ToString("N");

        try
        {
            Directory.CreateDirectory(BackupFolder);
            _connections.EnsureDevicePresent(device);

            // Source en ReadWrite SANS écriture : l'API de sauvegarde gère le
            // WAL et la fermeture propre ne laisse aucun sidecar -wal/-shm
            // (une connexion ReadOnly en laisse sur une base WAL).
            // Écriture dans un fichier temporaire d'abord (crash = pas de
            // fichier définitif partiel), puis déplacement atomique.
            using (var source = _connections.OpenForDiagnostics(device))
            using (var destination = new SqliteConnection($"Data Source={tempPath};Pooling=False"))
            {
                destination.Open();
                source.BackupDatabase(destination, "main", "main");
            }

            _connections.EnsureDevicePresent(device);
            File.Move(tempPath, finalPath);

            // Vérification de la copie elle-même (ReadWrite sans écriture : ne
            // laisse aucun sidecar) : intégrité + table content lisible +
            // version DbVersion relevée sur la copie.
            bool verifiedOk;
            string integrityMessage;
            object? rows;
            int? dbVersion;
            using (var verification = OpenLocalForDiagnostics(finalPath))
            {
                verification.Open();
                var (ok, message) = KoboConnectionManager.CheckIntegrity(verification);
                verifiedOk = ok;
                integrityMessage = message;
                rows = null;
                dbVersion = null;
                if (ok)
                {
                    using var command = verification.CreateCommand();
                    command.CommandText = "SELECT COUNT(*) FROM content;";
                    rows = command.ExecuteScalar();
                    dbVersion = ReadDbVersion(verification);
                }
            }

            if (!verifiedOk)
            {
                DeleteOwnFiles(tempPath, finalPath);
                return new KoboBackupResult(false, null, false,
                    $"Sauvegarde non vérifiée (intégrité : {integrityMessage}) — abandonnée, aucune sauvegarde existante n'a été touchée.");
            }

            // Manifeste : empreinte, taille, date, DbVersion — écrit en DERNIER
            // et atomiquement (sidecar temporaire puis Move). En cas d'échec
            // d'écriture du manifeste, la sauvegarde n'est PAS annoncée comme
            // vérifiée (sans manifeste = non vérifiée).
            var manifest = new KoboBackupManifest(
                Path.GetFileName(finalPath),
                ComputeSha256(finalPath),
                new FileInfo(finalPath).Length,
                DateTime.UtcNow.ToString("O"),
                dbVersion ?? 0,
                integrityMessage);
            try
            {
                WriteManifestAtomically(finalPath, manifest);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DeleteOwnFiles(tempPath, finalPath);
                return new KoboBackupResult(false, null, false,
                    $"Copie créée mais manifeste impossible à écrire — sauvegarde non retenue : {ex.Message}");
            }

            return new KoboBackupResult(true, finalPath, true,
                $"Sauvegarde vérifiée : {finalPath} (intégrité ok, table content : {rows} ligne(s), " +
                $"DbVersion {dbVersion.ToString() ?? "?"}, SHA-256 {manifest.Sha256[..16]}…).",
                manifest.Sha256, manifest.SizeBytes, dbVersion ?? 0);
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            DeleteOwnFiles(tempPath, finalPath);
            return new KoboBackupResult(false, null, false, $"Liseuse déconnectée pendant la sauvegarde : {ex.Message}");
        }
        catch (KoboDeviceAccessException ex)
        {
            DeleteOwnFiles(tempPath, finalPath);
            return new KoboBackupResult(false, null, false,
                $"Aucun snapshot fiable possible — sauvegarde interrompue : {ex.Message}");
        }
        catch (IOException ex)
        {
            DeleteOwnFiles(tempPath, finalPath);
            return new KoboBackupResult(false, null, false, $"Échec de sauvegarde (E/S) : {ex.Message}");
        }
        catch (SqliteException ex)
        {
            DeleteOwnFiles(tempPath, finalPath);
            return new KoboBackupResult(false, null, false, $"Échec de sauvegarde (SQLite) : {ex.Message}");
        }
    }

    /// <summary>Vérifie une sauvegarde existante : présence, empreinte
    /// SHA-256 comparée au manifeste, contrôle d'intégrité. Une sauvegarde
    /// SANS manifeste n'est pas considérée comme vérifiée (crash possible en
    /// cours de création).</summary>
    public (bool Exists, bool ManifestOk, bool IntegrityOk, string Message) VerifyBackup(string backupPath)
    {
        if (!File.Exists(backupPath))
            return (false, false, false, $"Fichier de sauvegarde introuvable : {backupPath}");

        var manifest = ReadManifest(backupPath);
        if (manifest is null)
            return (true, false, false,
                "Aucun manifeste : cette sauvegarde n'est pas considérée comme vérifiée " +
                "(création interrompue, ou fichier copé de l'extérieur).");

        var actualSha = ComputeSha256(backupPath);
        if (!actualSha.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            return (true, false, false,
                $"Empreinte SHA-256 divergente du manifeste (attendu {manifest.Sha256[..16]}…, obtenu {actualSha[..16]}…) — sauvegarde altérée.");

        try
        {
            // ReadWrite sans écriture : refermé proprement, ce diagnostic ne
            // laisse aucun sidecar -wal/-shm à côté de la sauvegarde.
            using var connection = OpenLocalForDiagnostics(backupPath);
            connection.Open();
            var (ok, message) = KoboConnectionManager.CheckIntegrity(connection);
            return ok
                ? (true, true, true, $"Sauvegarde vérifiée : empreinte et intégrité ok (DbVersion {manifest.DbVersion.ToString() ?? "?"}).")
                : (true, true, false, $"Contrôle d'intégrité en échec : {message}");
        }
        catch (SqliteException ex)
        {
            return (true, true, false, $"Ouverture de la sauvegarde impossible : {ex.Message}");
        }
    }

    /// <summary>Restaure une sauvegarde vérifiée VERS UNE COPIE (chemin de
    /// destination distinct — jamais directement sur la liseuse sans
    /// validation explicite) : la sauvegarde est d'abord re-vérifiée (empreinte
    /// + intégrité), puis recopiée via sqlite3_backup, et la destination est
    /// contrôlée après restauration. La destination existante est écrasée :
    /// n'utiliser que sur une copie jetable ou après confirmation utilisateur.
    /// Ne lève jamais : retourne un résultat détaillé.</summary>
    public KoboBackupResult RestoreVerifiedBackup(string backupPath, string destinationPath)
    {
        var (exists, manifestOk, integrityOk, message) = VerifyBackup(backupPath);
        if (!exists || !manifestOk || !integrityOk)
            return new KoboBackupResult(false, null, false,
                $"Restauration refusée — sauvegarde non vérifiée : {message}");

        var directory = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        try
        {
            using (var source = OpenLocalForDiagnostics(backupPath))
            {
                source.Open();
                using var destination = new SqliteConnection($"Data Source={destinationPath};Pooling=False");
                destination.Open();
                source.BackupDatabase(destination, "main", "main");
            }

            // ReadWrite sans écriture : aucun sidecar laissé sur la copie restaurée.
            using (var verification = OpenLocalForDiagnostics(destinationPath))
            {
                verification.Open();
                var (ok, integrityMessage) = KoboConnectionManager.CheckIntegrity(verification);
                return ok
                    ? new KoboBackupResult(true, destinationPath, true,
                        $"Restauration vérifiée : {destinationPath} ({message})")
                    : new KoboBackupResult(false, null, false,
                        $"Restauration recopiée mais intégrité en échec : {integrityMessage}");
            }
        }
        catch (IOException ex)
        {
            return new KoboBackupResult(false, null, false, $"Restauration impossible (E/S) : {ex.Message}");
        }
        catch (SqliteException ex)
        {
            return new KoboBackupResult(false, null, false, $"Restauration impossible (SQLite) : {ex.Message}");
        }
    }

    /// <summary>Manifeste d'une sauvegarde (null si absent ou illisible — une
    /// sauvegarde sans manifeste lisible n'est jamais considérée comme
    /// vérifiée).</summary>
    public static KoboBackupManifest? ReadManifest(string backupPath)
    {
        try
        {
            var manifestPath = ManifestPathFor(backupPath);
            if (!File.Exists(manifestPath))
                return null;
            return JsonSerializer.Deserialize<KoboBackupManifest>(File.ReadAllText(manifestPath));
        }
        catch (IOException)
        {
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Manifeste écrit atomiquement : sidecar temporaire puis
    /// déplacement — en cas de crash, soit le manifeste complet existe, soit
    /// rien (la sauvegarde correspondante n'est alors pas « vérifiée »).</summary>
    private static void WriteManifestAtomically(string backupPath, KoboBackupManifest manifest)
    {
        var manifestPath = ManifestPathFor(backupPath);
        var tempPath = manifestPath + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(tempPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tempPath, manifestPath, overwrite: true);
        }
        catch
        {
            try { File.Delete(tempPath); } catch (IOException) { /* résiduel signalé par l'appelant */ }
            throw;
        }
    }

    /// <summary>Connexion locale ReadWrite SANS ÉCRITURE pour les diagnostics et
    /// vérifications sur les fichiers de sauvegarde/restauration côté PC :
    /// ne laisse aucun sidecar -wal/-shm après fermeture (contrairement à
    /// Mode=ReadOnly sur une base WAL).</summary>
    private static SqliteConnection OpenLocalForDiagnostics(string path) =>
        new($"Data Source={path};Pooling=False;Mode=ReadWrite");

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    /// <summary>Version DbVersion relevée sur la copie (défensif : la table
    /// peut être absente d'une base non Kobo).</summary>
    private static int? ReadDbVersion(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT version FROM DbVersion LIMIT 1;";
            var value = command.ExecuteScalar();
            return value is null ? null : Convert.ToInt32(value);
        }
        catch (SqliteException)
        {
            return null;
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

    /// <summary>Supprime UNIQUEMENT les fichiers que cette méthode vient de
    /// créer (copie non vérifiée, temporaire, manifeste orphelin) — jamais une
    /// sauvegarde antérieure.</summary>
    private static void DeleteOwnFiles(string tempPath, string finalPath)
    {
        foreach (var path in new[]
                 {
                     tempPath, tempPath + "-wal", tempPath + "-shm",
                     finalPath, finalPath + "-wal", finalPath + "-shm",
                     ManifestPathFor(finalPath),
                 })
            DeleteIfOwn(path);
    }

    private static void DeleteIfOwn(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // Le résiduel sera signalé par le message d'échec.
        }
    }
}
