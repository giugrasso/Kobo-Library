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

/// <summary>Entrée du catalogue des sauvegardes présentes dans le dossier PC
/// (aucune vérification lourde : simple inventaire de fichiers + lecture du
/// manifeste s'il existe).</summary>
public sealed record KoboBackupEntry(
    string Path,
    string FileName,
    long SizeBytes,
    DateTime LastWriteUtc,
    bool ManifestPresent,
    int DbVersion,
    string IntegrityResult);

/// <summary>Résultat détaillé de la vérification complète d'une sauvegarde,
/// avec test de restauration optionnel sur une copie temporaire (jamais sur
/// l'original, jamais sur la liseuse).</summary>
public sealed record KoboBackupVerification(
    bool Exists,
    bool ManifestOk,
    bool ShaOk,
    bool IntegrityOk,
    bool RestoreTestOk,
    string Message,
    string? BackupPath = null);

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
        // Vrai seulement après le File.Move réussi : tant que le fichier
        // définitif n'est pas le nôtre, un échec ne doit jamais le supprimer
        // (création concurrente dans la même seconde → sauvegarde d'un autre).
        var finalMoved = false;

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
            finalMoved = true;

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
                DeleteOwnFiles(tempPath, finalMoved ? finalPath : null);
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
                DeleteOwnFiles(tempPath, finalMoved ? finalPath : null);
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
            DeleteOwnFiles(tempPath, finalMoved ? finalPath : null);
            return new KoboBackupResult(false, null, false, $"Liseuse déconnectée pendant la sauvegarde : {ex.Message}");
        }
        catch (KoboDeviceAccessException ex)
        {
            DeleteOwnFiles(tempPath, finalMoved ? finalPath : null);
            return new KoboBackupResult(false, null, false,
                $"Aucun snapshot fiable possible — sauvegarde interrompue : {ex.Message}");
        }
        catch (IOException ex)
        {
            DeleteOwnFiles(tempPath, finalMoved ? finalPath : null);
            return new KoboBackupResult(false, null, false, $"Échec de sauvegarde (E/S) : {ex.Message}");
        }
        catch (SqliteException ex)
        {
            DeleteOwnFiles(tempPath, finalMoved ? finalPath : null);
            return new KoboBackupResult(false, null, false, $"Échec de sauvegarde (SQLite) : {ex.Message}");
        }
    }

    /// <summary>Inventaire des sauvegardes présentes dans <see cref="BackupFolder"/>
    /// (fichiers <c>KoboReader-*.sqlite</c>, hors temporaires <c>.part-*</c>),
    /// les plus récentes d'abord. Ne modifie rien et ne vérifie pas
    /// l'intégrité (utiliser <see cref="VerifyBackup"/> ou
    /// <see cref="VerifyBackupWithRestoreTest"/>).</summary>
    public IReadOnlyList<KoboBackupEntry> ListBackups()
    {
        var entries = new List<KoboBackupEntry>();
        if (!Directory.Exists(BackupFolder))
            return entries;

        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(BackupFolder, "KoboReader-*.sqlite", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return entries;
        }

        foreach (var path in files)
        {
            try
            {
                if (Path.GetFileName(path).Contains(".part-", StringComparison.OrdinalIgnoreCase))
                    continue;
                var info = new FileInfo(path);
                var manifest = ReadManifest(path);
                entries.Add(new KoboBackupEntry(
                    path,
                    info.Name,
                    info.Length,
                    info.LastWriteTimeUtc,
                    manifest is not null,
                    manifest?.DbVersion ?? 0,
                    manifest?.IntegrityResult ?? ""));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Fichier disparu entre l'énumération et la lecture : ignorer.
            }
        }

        return entries
            .OrderByDescending(e => e.FileName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Vérifie une sauvegarde existante SANS MODIFIER L'ORIGINAL :
    /// présence, manifeste, cohérence du nom et de la taille, empreinte
    /// SHA-256 comparée au manifeste, contrôle d'intégrité SQLite effectué sur
    /// une copie temporaire (les éventuels sidecars de la sauvegarde sont
    /// copiés tels quels et traités par SQLite lui-même, jamais assemblés à la
    /// main). Une sauvegarde SANS manifeste n'est pas considérée comme
    /// vérifiée (crash possible en cours de création).</summary>
    public (bool Exists, bool ManifestOk, bool IntegrityOk, string Message) VerifyBackup(string backupPath)
    {
        if (!File.Exists(backupPath))
            return (false, false, false, $"Fichier de sauvegarde introuvable : {backupPath}");

        var manifest = ReadManifest(backupPath);
        if (manifest is null)
            return (true, false, false,
                "Aucun manifeste : cette sauvegarde n'est pas considérée comme vérifiée " +
                "(création interrompue, ou fichier copié de l'extérieur).");

        if (string.IsNullOrWhiteSpace(manifest.Sha256))
            return (true, false, false, "Manifeste incomplet : empreinte SHA-256 absente.");

        var fileName = Path.GetFileName(backupPath);
        if (!string.IsNullOrWhiteSpace(manifest.FileName) &&
            !string.Equals(manifest.FileName, fileName, StringComparison.OrdinalIgnoreCase))
        {
            return (true, false, false,
                $"Manifeste incohérent : il désigne « {manifest.FileName} » alors que le fichier est « {fileName} ».");
        }

        var actualSize = new FileInfo(backupPath).Length;
        if (manifest.SizeBytes > 0 && manifest.SizeBytes != actualSize)
        {
            return (true, false, false,
                $"Taille divergente du manifeste (attendu {manifest.SizeBytes} octets, obtenu {actualSize}) — sauvegarde altérée.");
        }

        string actualSha;
        try
        {
            actualSha = ComputeSha256(backupPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (true, false, false, $"Lecture de la sauvegarde impossible : {ex.Message}");
        }

        if (!actualSha.Equals(manifest.Sha256, StringComparison.OrdinalIgnoreCase))
            return (true, false, false,
                $"Empreinte SHA-256 divergente du manifeste (attendu {Court(manifest.Sha256)}, obtenu {Court(actualSha)}) — sauvegarde altérée.");

        var (integrityOk, integrityMessage) = CheckIntegrityOnTemporaryCopy(backupPath);
        return integrityOk
            ? (true, true, true,
                $"Sauvegarde vérifiée : empreinte et intégrité ok (DbVersion {manifest.DbVersion}).")
            : (true, true, false, $"Contrôle d'intégrité en échec : {integrityMessage}");
    }

    /// <summary>Vérification complète d'une sauvegarde + test de restauration
    /// sur une copie temporaire (dossier système temporaire PC), sans jamais
    /// modifier la sauvegarde d'origine ni sa liseuse. Ne lève jamais.</summary>
    public KoboBackupVerification VerifyBackupWithRestoreTest(string backupPath)
    {
        var (exists, manifestOk, integrityOk, message) = VerifyBackup(backupPath);
        if (!exists || !manifestOk || !integrityOk)
        {
            return new KoboBackupVerification(exists, manifestOk, manifestOk && integrityOk, integrityOk,
                false, message, backupPath);
        }

        var manifest = ReadManifest(backupPath);
        var tempDirectory = Path.Combine(Path.GetTempPath(),
            "kobolibrary-restoretest-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDirectory);
            var destination = Path.Combine(tempDirectory, "KoboReader.sqlite");
            var restore = RestoreVerifiedBackup(backupPath, destination);
            if (!restore.Success)
            {
                return new KoboBackupVerification(true, true, true, true, false,
                    $"Sauvegarde vérifiée mais test de restauration en échec : {restore.Message}", backupPath);
            }

            int? restoredDbVersion;
            long contentCount;
            using (var connection = OpenLocalForDiagnostics(destination))
            {
                connection.Open();
                var (ok, integrityMessage) = KoboConnectionManager.CheckIntegrity(connection);
                if (!ok)
                {
                    return new KoboBackupVerification(true, true, true, true, false,
                        $"Copie restaurée non intègre : {integrityMessage}", backupPath);
                }
                using (var count = connection.CreateCommand())
                {
                    count.CommandText = "SELECT COUNT(*) FROM content;";
                    contentCount = Convert.ToInt64(count.ExecuteScalar() ?? 0L);
                }
                restoredDbVersion = ReadDbVersion(connection);
            }

            if (manifest is not null && manifest.DbVersion > 0 && restoredDbVersion != manifest.DbVersion)
            {
                return new KoboBackupVerification(true, true, true, true, false,
                    $"DbVersion restaurée ({restoredDbVersion?.ToString() ?? "absente"}) différente du manifeste ({manifest.DbVersion}).",
                    backupPath);
            }

            return new KoboBackupVerification(true, true, true, true, true,
                $"{message} Test de restauration sur copie réussi (intégrité ok, {contentCount} ligne(s) content, " +
                $"DbVersion {restoredDbVersion?.ToString() ?? "?"}) — sauvegarde d'origine inchangée.",
                backupPath);
        }
        catch (Exception ex)
        {
            return new KoboBackupVerification(true, true, true, true, false,
                $"Test de restauration impossible : {ex.Message}", backupPath);
        }
        finally
        {
            TryDeleteDirectory(tempDirectory);
        }
    }

    /// <summary>Restaure une sauvegarde vérifiée VERS UNE COPIE (chemin de
    /// destination distinct — jamais directement sur la liseuse sans
    /// validation explicite) : la sauvegarde est d'abord re-vérifiée (empreinte
    /// + intégrité), puis recopiée via sqlite3_backup depuis une copie
    /// temporaire (l'original reste intact, sidecars compris), et la
    /// destination est contrôlée après restauration. La destination existante
    /// est écrasée : n'utiliser que sur une copie jetable ou après confirmation
    /// utilisateur. Ne lève jamais : retourne un résultat détaillé.</summary>
    public KoboBackupResult RestoreVerifiedBackup(string backupPath, string destinationPath)
    {
        var (exists, manifestOk, integrityOk, message) = VerifyBackup(backupPath);
        if (!exists || !manifestOk || !integrityOk)
            return new KoboBackupResult(false, null, false,
                $"Restauration refusée — sauvegarde non vérifiée : {message}");

        string? tempDir = null;
        try
        {
            var directory = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // Source : copie temporaire de la sauvegarde (jamais l'original).
            var tempSource = CreateTemporarySnapshot(backupPath, out tempDir);
            using (var source = OpenLocalForDiagnostics(tempSource))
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
        catch (UnauthorizedAccessException ex)
        {
            return new KoboBackupResult(false, null, false, $"Restauration impossible (accès refusé) : {ex.Message}");
        }
        finally
        {
            if (tempDir is not null)
                TryDeleteDirectory(tempDir);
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

    /// <summary>Contrôle d'intégrité SQLite sur une copie temporaire de la
    /// sauvegarde : l'original (et ses éventuels sidecars) n'est jamais ouvert
    /// ni modifié. Les sidecars existants sont recopiés tels quels dans le
    /// dossier temporaire où SQLite les traite lui-même — jamais d'assemblage
    /// manuel.</summary>
    private static (bool Ok, string Message) CheckIntegrityOnTemporaryCopy(string backupPath)
    {
        string? tempDir = null;
        try
        {
            var tempMain = CreateTemporarySnapshot(backupPath, out tempDir);
            using var connection = OpenLocalForDiagnostics(tempMain);
            connection.Open();
            return KoboConnectionManager.CheckIntegrity(connection);
        }
        catch (SqliteException ex)
        {
            return (false, $"ouverture de la sauvegarde impossible : {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, $"lecture de la sauvegarde impossible : {ex.Message}");
        }
        finally
        {
            if (tempDir is not null)
                TryDeleteDirectory(tempDir);
        }
    }

    /// <summary>Copie une sauvegarde (fichier principal + sidecars présents
    /// recopiés tels quels) dans un dossier temporaire PC. Retourne le chemin
    /// du fichier principal temporaire ; <paramref name="tempDir"/> doit être
    /// supprimé par l'appelant.</summary>
    private static string CreateTemporarySnapshot(string backupPath, out string tempDir)
    {
        tempDir = Path.Combine(Path.GetTempPath(),
            "kobolibrary-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var tempMain = Path.Combine(tempDir, Path.GetFileName(backupPath));
        File.Copy(backupPath, tempMain, overwrite: false);
        foreach (var suffix in new[] { "-wal", "-shm", "-journal" })
        {
            var sidecar = backupPath + suffix;
            if (File.Exists(sidecar))
                File.Copy(sidecar, tempMain + suffix, overwrite: false);
        }
        return tempMain;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Dossier temporaire résiduel : sera nettoyé par l'OS.
        }
    }

    private static string Court(string value) => value.Length > 16 ? value[..16] : value;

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

    /// <summary>Nom daté unique — n'écrase jamais une sauvegarde existante.
    /// Millisecondes incluses pour limiter les collisions entre appels
    /// rapprochés ; la protection contre l'écrasement reste File.Move sans
    /// overwrite (finalMoved).</summary>
    private string UniqueBackupPath()
    {
        var candidate = Path.Combine(BackupFolder,
            $"KoboReader-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.sqlite");
        var suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(BackupFolder,
                $"KoboReader-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff} ({suffix}).sqlite");
            suffix++;
        }
        return candidate;
    }

    /// <summary>Supprime UNIQUEMENT les fichiers que cette méthode vient de
    /// créer (copie non vérifiée, temporaire, manifeste orphelin) — jamais une
    /// sauvegarde antérieure. <paramref name="finalPath"/> est null tant que le
    /// fichier définitif n'a pas été créé par cet appel.</summary>
    private static void DeleteOwnFiles(string tempPath, string? finalPath)
    {
        var paths = new List<string>
        {
            tempPath, tempPath + "-wal", tempPath + "-shm", tempPath + "-journal",
        };
        if (finalPath is not null)
        {
            paths.Add(finalPath);
            paths.Add(finalPath + "-wal");
            paths.Add(finalPath + "-shm");
            paths.Add(finalPath + "-journal");
            paths.Add(ManifestPathFor(finalPath));
        }
        foreach (var path in paths)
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
