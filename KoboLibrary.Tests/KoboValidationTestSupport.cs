using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Microsoft.Win32.SafeHandles;

namespace KoboLibrary.Tests;

/// <summary>
/// Support INTERNE de tests pour la validation locale de l'architecture de
/// remplacement contrôlé (docs/kobo-validation-remplacement.md). Rien de ce
/// fichier n'est utilisé par l'application : aucun writer n'est implémenté ici,
/// seules des briques de test (snapshots, sauvegarde, pipeline de test et
/// sondes Windows) reproduisent le harnais kobo-validation sur des bases
/// synthétiques dans des dossiers temporaires. Aucun accès à une Kobo réelle.
/// </summary>
internal sealed class KoboValidationSandbox : IDisposable
{
    public string Root { get; } = Path.Combine(
        Path.GetTempPath(), "kobolibrary-validation-tests-" + Guid.NewGuid().ToString("N"));

    public KoboValidationSandbox() => Directory.CreateDirectory(Root);

    public void Dispose()
    {
        if (!Directory.Exists(Root)) return;
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { /* verrou résiduel : nettoyage OS */ }
        catch (UnauthorizedAccessException) { /* idem */ }
    }
}

internal sealed record KoboSnapshot(
    bool Existe,
    long Taille,
    string Sha256,
    string Identite,
    DateTime MtimeUtc,
    bool WalPresent,
    long WalTaille,
    bool ShmPresent,
    long ShmTaille,
    string Integrite,
    bool SidecarsApresDiagnostic)
{
    public bool SidecarsPresents => WalPresent || ShmPresent || SidecarsApresDiagnostic;
}

internal sealed record KoboValidationResult(
    bool Succes,
    bool Refus,
    string Motif,
    string? SauvegardePath,
    string? ManifestePath,
    string? SauvegardeSha,
    string? TravailPath,
    string? EmpreinteTravail,
    string? IdentiteTravailAvant);

internal sealed class RefusValidationException(string message) : Exception(message);

/// <summary>Sondes et helpers SQLite/fichiers partagés par les tests de validation.</summary>
internal static class KoboValidationSupport
{
    public static SqliteConnection Ouvrir(string chemin, SqliteOpenMode mode = SqliteOpenMode.ReadWrite)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = chemin,
            Mode = mode,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    public static void Executer(SqliteConnection connection, string sql,
        params (string Nom, string Valeur)[] parametres)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (nom, valeur) in parametres)
            command.Parameters.AddWithValue(nom, valeur);
        command.ExecuteNonQuery();
    }

    public static string? LireTitre(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT Title FROM content WHERE ContentID = 'x';";
        return command.ExecuteScalar()?.ToString();
    }

    public static string LireTitreRw(string chemin)
    {
        using var connection = Ouvrir(chemin, SqliteOpenMode.ReadWrite);
        return LireTitre(connection) ?? "(null)";
    }

    public static string IntegriteRw(string chemin)
    {
        try
        {
            using var connection = Ouvrir(chemin, SqliteOpenMode.ReadWrite);
            var (ok, message) = KoboConnectionManager.CheckIntegrity(connection);
            return ok ? "ok" : message;
        }
        catch (Exception ex)
        {
            return "erreur: " + PremiereLigne(ex.Message);
        }
    }

    public static string LireTextePartage(string chemin)
    {
        using var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var lecteur = new StreamReader(flux, Encoding.UTF8);
        return lecteur.ReadToEnd();
    }

    public static void SauvegarderDepuisRw(string source, string destination)
    {
        var dossier = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(dossier)) Directory.CreateDirectory(dossier);
        using var src = Ouvrir(source, SqliteOpenMode.ReadWrite);
        using var dst = new SqliteConnection($"Data Source={destination};Pooling=False");
        dst.Open();
        src.BackupDatabase(dst);
    }

    public static string Sha256(string chemin)
    {
        using var flux = new FileStream(chemin, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(flux)).ToLowerInvariant();
    }

    public static long Taille(string chemin) =>
        File.Exists(chemin) ? new FileInfo(chemin).Length : -1;

    public static string Identite(string chemin)
    {
        if (!File.Exists(chemin)) return "(absent)";
        using var handle = KoboValidationNative.CreateFileW(
            chemin, 0, 7, IntPtr.Zero, KoboValidationNative.OPEN_EXISTING,
            KoboValidationNative.FILE_ATTRIBUTE_NORMAL, IntPtr.Zero);
        return handle.IsInvalid
            ? $"(indisponible err {Marshal.GetLastWin32Error()})"
            : IdentiteHandle(handle);
    }

    public static string IdentiteHandle(SafeFileHandle handle)
    {
        if (!KoboValidationNative.GetFileInformationByHandle(handle, out var info))
            return $"(erreur {Marshal.GetLastWin32Error()})";
        return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }

    public static bool DossierMemeVolume(string cheminA, string cheminB)
    {
        var racineA = Path.GetPathRoot(Path.GetFullPath(cheminA)) ?? "";
        var racineB = Path.GetPathRoot(Path.GetFullPath(cheminB)) ?? "";
        return racineA.Length > 0 &&
               racineA.Equals(racineB, StringComparison.OrdinalIgnoreCase);
    }

    public static bool OuvertureExclusiveReussit(string chemin)
    {
        try
        {
            using var flux = new FileStream(chemin, FileMode.Open,
                FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static void CopierPartage(string source, string destination)
    {
        var dossier = Path.GetDirectoryName(destination);
        if (!string.IsNullOrEmpty(dossier)) Directory.CreateDirectory(dossier);
        using var src = new FileStream(source, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        using var dst = new FileStream(destination, FileMode.Create, FileAccess.Write,
            FileShare.None);
        src.CopyTo(dst);
    }

    /// <summary>Base synthétique WAL (schéma KoboDatabaseBuilder enrichi de
    /// Series/SeriesNumber, un signet et un mot). Aucune Kobo réelle.</summary>
    public static string CreerBase(string dossier, string nom = "KoboReader.sqlite")
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("x", "La psy", "Freida McFadden", isbn: "9782290353431");
        builder.AddBookmark("bm-1", "x", text: "citation de reference", annotation: "note de reference");
        builder.AddWord("mot", "x");
        var source = builder.Build().DatabasePath;

        Directory.CreateDirectory(dossier);
        var chemin = Path.Combine(dossier, nom);
        File.Copy(source, chemin);

        using (var connection = Ouvrir(chemin, SqliteOpenMode.ReadWrite))
        {
            Executer(connection, "PRAGMA journal_mode=WAL;");
            Executer(connection,
                "UPDATE content SET Series='Serie test', SeriesNumber='1', ReadStatus=0 WHERE ContentID='x';");
        }
        return chemin;
    }

    /// <summary>Construit, à partir d'une base propre, un état de « crash » :
    /// principal inchangé + WAL contenant une transaction committée, sans
    /// processus vivant ni -shm. L'état est fabriqué en copiant principal + WAL
    /// pendant qu'une connexion tenante empêche le checkpoint (équivalent de
    /// l'état laissé par un processus tué, sans tuer de processus).</summary>
    public static string CreerEtatWalNonCheckpointe(
        string basePropre, string dossierDestination, string nouveauTitre, string nom = "KoboReader.sqlite")
    {
        Directory.CreateDirectory(dossierDestination);
        var travailDir = Path.Combine(dossierDestination, "_travail_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(travailDir);
        var travail = Path.Combine(travailDir, nom);
        File.Copy(basePropre, travail);

        var destination = Path.Combine(dossierDestination, nom);
        using (var tenant = Ouvrir(travail, SqliteOpenMode.ReadWrite))
        {
            _ = LireTitre(tenant);
            using (var ecrivain = Ouvrir(travail, SqliteOpenMode.ReadWrite))
            using (var tx = ecrivain.BeginTransaction())
            {
                using var command = ecrivain.CreateCommand();
                command.Transaction = tx;
                command.CommandText = "UPDATE content SET Title=$t WHERE ContentID='x';";
                command.Parameters.AddWithValue("$t", nouveauTitre);
                command.ExecuteNonQuery();
                tx.Commit();
            }
            CopierPartage(travail, destination);
            if (File.Exists(travail + "-wal"))
                CopierPartage(travail + "-wal", destination + "-wal");
        }

        try { Directory.Delete(travailDir, recursive: true); }
        catch (IOException) { }
        return destination;
    }

    /// <summary>Capture un snapshot : taille, SHA-256, identité, mtime, sidecars.
    /// Le contrôle d'intégrité (si aucun sidecar) passe par une connexion
    /// ReadWrite SANS écriture (vérifié : ne laisse aucun sidecar sur base fermée).</summary>
    public static KoboSnapshot CapturerSnapshot(string chemin)
    {
        if (!File.Exists(chemin))
            return new KoboSnapshot(false, 0, "", "", default, false, 0, false, 0, "absent", false);

        var walPath = chemin + "-wal";
        var shmPath = chemin + "-shm";
        var walPresent = File.Exists(walPath);
        var shmPresent = File.Exists(shmPath);
        var walTaille = walPresent ? Taille(walPath) : 0;
        var shmTaille = shmPresent ? Taille(shmPath) : 0;
        var taille = Taille(chemin);
        var sha = Sha256(chemin);
        var identite = Identite(chemin);
        var mtime = File.GetLastWriteTimeUtc(chemin);

        var integrite = "(non evaluee : sidecar present)";
        var sidecarsApres = false;
        if (!walPresent && !shmPresent)
        {
            try
            {
                using var connection = Ouvrir(chemin, SqliteOpenMode.ReadWrite);
                var (ok, message) = KoboConnectionManager.CheckIntegrity(connection);
                integrite = ok ? "ok" : message;
            }
            catch (Exception ex)
            {
                integrite = "erreur: " + PremiereLigne(ex.Message);
            }
            sidecarsApres = File.Exists(walPath) || File.Exists(shmPath);
        }

        return new KoboSnapshot(
            true, taille, sha, identite, mtime,
            walPresent, walTaille, shmPresent, shmTaille,
            integrite, sidecarsApres);
    }

    public static bool SnapshotsEgaux(KoboSnapshot a, KoboSnapshot b) =>
        a.Existe == b.Existe &&
        a.Taille == b.Taille &&
        a.Sha256 == b.Sha256 &&
        a.Identite == b.Identite &&
        a.MtimeUtc == b.MtimeUtc &&
        a.WalPresent == b.WalPresent &&
        a.WalTaille == b.WalTaille &&
        a.ShmPresent == b.ShmPresent &&
        a.ShmTaille == b.ShmTaille &&
        a.Integrite == b.Integrite &&
        a.SidecarsApresDiagnostic == b.SidecarsApresDiagnostic;

    public static Dictionary<string, string> LireLigneContentRw(string chemin, string contentId = "x")
    {
        using var connection = Ouvrir(chemin, SqliteOpenMode.ReadWrite);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM content WHERE ContentID = $id;";
        command.Parameters.AddWithValue("$id", contentId);
        var valeurs = new Dictionary<string, string>(StringComparer.Ordinal);
        using var lecteur = command.ExecuteReader();
        if (lecteur.Read())
        {
            for (var i = 0; i < lecteur.FieldCount; i++)
                valeurs[lecteur.GetName(i)] = lecteur.IsDBNull(i) ? "" : lecteur.GetValue(i).ToString() ?? "";
        }
        return valeurs;
    }

    public static string DumpTablesRw(string chemin, params string[] tables)
    {
        using var connection = Ouvrir(chemin, SqliteOpenMode.ReadWrite);
        var sortie = new StringBuilder();
        foreach (var table in tables)
        {
            sortie.Append('[').Append(table).Append("]\n");
            using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\";";
            using var lecteur = command.ExecuteReader();
            while (lecteur.Read())
            {
                var cellules = new string[lecteur.FieldCount];
                for (var i = 0; i < lecteur.FieldCount; i++)
                    cellules[i] = lecteur.IsDBNull(i) ? "<null>" : lecteur.GetValue(i).ToString() ?? "";
                sortie.Append(string.Join("\u0001", cellules)).Append('\n');
            }
        }
        return sortie.ToString();
    }

    public static string PremiereLigne(string? s) =>
        (s ?? "").Replace("\r", "").Replace("\n", " ").Trim();
}

/// <summary>P/Invoke minimaux pour l'identité de fichier et le Restart Manager.</summary>
internal static class KoboValidationNative
{
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_ATTRIBUTE_NORMAL = 0x80;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetFileInformationByHandle(SafeFileHandle hFile, out BY_HANDLE_FILE_INFORMATION info);

    [StructLayout(LayoutKind.Sequential)]
    public struct BY_HANDLE_FILE_INFORMATION
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RM_UNIQUE_PROCESS
    {
        public uint dwProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType;
        public uint AppStatus;
        public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RmStartSession(out uint pSessionHandle, int dwSessionFlags, StringBuilder strSessionKey);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int RmRegisterResources(uint pSessionHandle, uint nFiles, string[] rgsFilenames,
        uint nApplications, RM_UNIQUE_PROCESS[]? rgApplications, uint nServices, string[]? rgsServiceNames);

    [DllImport("rstrtmgr.dll", SetLastError = true)]
    private static extern int RmGetList(uint dwSessionHandle, out uint pnProcInfoNeeded, ref uint pnProcInfo,
        [Out] RM_PROCESS_INFO[]? rgAffectedApps, out uint lpdwRebootReasons);

    [DllImport("rstrtmgr.dll", SetLastError = true)]
    private static extern int RmEndSession(uint pSessionHandle);

    /// <summary>Interroge le Restart Manager Windows pour un chemin. Retourne
    /// les PIDs des processus Windows détenteurs, ou une erreur explicite
    /// (utilisée par le pipeline pour refuser si le diagnostic est impossible).</summary>
    public static (bool Ok, string Error, IReadOnlyList<uint> Pids) ProcessusUtilisant(string chemin)
    {
        if (!File.Exists(chemin))
            return (false, "chemin inexistant", []);
        try
        {
            var cle = new StringBuilder(64);
            var r0 = RmStartSession(out uint session, 0, cle);
            if (r0 != 0) return (false, $"RmStartSession {r0}", []);
            try
            {
                var r1 = RmRegisterResources(session, 1, [chemin], 0, null, 0, null);
                if (r1 != 0) return (false, $"RmRegisterResources {r1}", []);
                uint needed = 0, n = 0, reasons = 0;
                var r2 = RmGetList(session, out needed, ref n, null, out reasons);
                if (r2 == 234) // ERROR_MORE_DATA
                {
                    var infos = new RM_PROCESS_INFO[needed];
                    n = needed;
                    r2 = RmGetList(session, out needed, ref n, infos, out reasons);
                    if (r2 != 0) return (false, $"RmGetList {r2}", []);
                    var pids = new List<uint>();
                    for (var i = 0; i < n && i < infos.Length; i++)
                        pids.Add(infos[i].Process.dwProcessId);
                    return (true, "", pids);
                }
                return r2 == 0
                    ? (true, "", [])
                    : (false, $"RmGetList {r2}", []);
            }
            finally
            {
                RmEndSession(session);
            }
        }
        catch (Exception ex)
        {
            return (false, KoboValidationSupport.PremiereLigne(ex.Message), []);
        }
    }
}

/// <summary>
/// Pipeline de TEST du remplacement contrôlé (12 étapes du rapport, avec les
/// corrections architecturales de docs/kobo-validation-remplacement.md).
/// Ce n'est PAS un writer applicatif : il vit dans KoboLibrary.Tests, sur un
/// fichier temporaire synthétique, et sert uniquement à vérifier les garde-fous.
/// </summary>
internal sealed class KoboValidationPipeline
{
    private readonly string _cible;
    private readonly string _dossierSauvegardes;
    private readonly string _dossierTravail;
    private readonly Func<string, string, bool> _memeVolume;

    public KoboValidationPipeline(string cible, string dossierSauvegardes,
        string dossierTravail, Func<string, string, bool>? memeVolume = null)
    {
        _cible = cible;
        _dossierSauvegardes = dossierSauvegardes;
        _dossierTravail = dossierTravail;
        _memeVolume = memeVolume ?? KoboValidationSupport.DossierMemeVolume;
    }

    public KoboValidationResult Executer(string variante = "nominal")
    {
        IDisposable? detenteur = null;
        string? sauvegarde = null;
        string? manifeste = null;
        string? sauvegardeSha = null;
        string? travail = null;
        string? empreinteTravail = null;
        string? identiteTravailAvant = null;
        var s1 = default(KoboSnapshot);
        try
        {
            // 0 — même volume exigé entre travail et cible
            if (!_memeVolume(_dossierTravail, _cible))
                throw new RefusValidationException("volume de travail différent du volume cible");

            // 1 — préconditions + deux snapshots stables (ReadWrite sans écriture)
            if (!File.Exists(_cible))
                throw new RefusValidationException("précondition : fichier cible absent");
            s1 = KoboValidationSupport.CapturerSnapshot(_cible);
            if (s1.SidecarsPresents)
                throw new RefusValidationException("sidecar -wal/-shm présent");
            if (s1.Integrite != "ok")
                throw new RefusValidationException("intégrité initiale en échec : " + s1.Integrite);

            if (variante == "snapshot-instable")
                ModifierTitrePartieTierce("snapshot-instable");

            var s2 = KoboValidationSupport.CapturerSnapshot(_cible);
            if (!KoboValidationSupport.SnapshotsEgaux(s1, s2))
                throw new RefusValidationException("snapshots instables (cible modifiée entre les deux prélèvements)");
            if (s2.SidecarsPresents)
                throw new RefusValidationException("sidecar -wal/-shm apparu au diagnostic");

            // 2 — sauvegarde vérifiée (source ReadWrite sans écriture ; jamais de comparaison SHA backup/source)
            Directory.CreateDirectory(_dossierSauvegardes);
            sauvegarde = Path.Combine(_dossierSauvegardes,
                "KoboReader-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..6] + ".sqlite");
            SauvegarderDepuisRw(_cible, sauvegarde);
            manifeste = sauvegarde + ".manifest.json";
            sauvegardeSha = KoboValidationSupport.Sha256(sauvegarde);
            if (variante != "backup-manifeste")
            {
                File.WriteAllText(manifeste,
                    $"{{\"sha256\":\"{sauvegardeSha}\",\"taille\":{KoboValidationSupport.Taille(sauvegarde)},\"date_utc\":\"{DateTime.UtcNow:O}\"}}");
            }
            if (!File.Exists(manifeste))
                throw new RefusValidationException("sauvegarde non vérifiée (manifeste absent)");
            if (KoboValidationSupport.CapturerSnapshot(sauvegarde).Integrite != "ok")
                throw new RefusValidationException("intégrité de la sauvegarde en échec");
            if (KoboValidationSupport.LireTitreRw(sauvegarde) != "La psy")
                throw new RefusValidationException("contenu de la sauvegarde inattendu");
            var s3 = KoboValidationSupport.CapturerSnapshot(_cible);
            if (!KoboValidationSupport.SnapshotsEgaux(s2, s3))
                throw new RefusValidationException("cible modifiée pendant la sauvegarde");

            // 3 — copie de travail indépendante (même volume que la cible)
            Directory.CreateDirectory(_dossierTravail);
            travail = Path.Combine(_dossierTravail, "KoboReader.sqlite.nouveau");
            if (!_memeVolume(travail, _cible))
                throw new RefusValidationException("volume de travail différent du volume cible");
            SauvegarderDepuisRw(_cible, travail);
            var etatTravailInitial = KoboValidationSupport.CapturerSnapshot(travail);
            if (etatTravailInitial.Integrite != "ok" || etatTravailInitial.SidecarsPresents)
                throw new RefusValidationException("copie de travail invalide après création");
            if (KoboValidationSupport.Identite(travail) == s1.Identite)
                throw new RefusValidationException("la copie de travail partage l'identité de la cible");

            // 4 — application des changements sur la copie de travail (liste blanche : Title)
            var colonnesAvant = KoboValidationSupport.LireLigneContentRw(travail);
            using (var ct = KoboValidationSupport.Ouvrir(travail, SqliteOpenMode.ReadWrite))
            {
                using (var tx = ct.BeginTransaction())
                {
                    int changed;
                    using (var command = ct.CreateCommand())
                    {
                        command.Transaction = tx;
                        command.CommandText =
                            "UPDATE content SET Title=$t WHERE ContentID=$id AND ContentType='6';";
                        command.Parameters.AddWithValue("$t", "La psy [TEST]");
                        command.Parameters.AddWithValue("$id", "x");
                        changed = command.ExecuteNonQuery();
                    }
                    if (changed != 1)
                    {
                        tx.Rollback();
                        throw new RefusValidationException($"nombre de lignes modifiées inattendu ({changed})");
                    }
                    tx.Commit();
                }
                var (integOk, integMsg) = KoboConnectionManager.CheckIntegrity(ct);
                if (!integOk)
                    throw new RefusValidationException("intégrité de la copie en échec après UPDATE : " + integMsg);
            }
            var colonnesApres = KoboValidationSupport.LireLigneContentRw(travail);
            if (!colonnesAvant.Keys.SequenceEqual(colonnesApres.Keys, StringComparer.Ordinal))
                throw new RefusValidationException("structure des colonnes modifiée");
            foreach (var cle in colonnesAvant.Keys)
            {
                if (cle == "Title")
                {
                    if (colonnesApres[cle] != "La psy [TEST]")
                        throw new RefusValidationException("Title non appliqué sur la copie de travail");
                }
                else if (!string.Equals(colonnesAvant[cle], colonnesApres[cle], StringComparison.Ordinal))
                {
                    throw new RefusValidationException($"colonne non modifiée altérée : {cle}");
                }
            }

            // 5 — consolidation en fichier unique (aucun sidecar résiduel)
            using (var cc = KoboValidationSupport.Ouvrir(travail, SqliteOpenMode.ReadWrite))
                KoboValidationSupport.Executer(cc, "PRAGMA wal_checkpoint(TRUNCATE);");
            if (File.Exists(travail + "-wal") || File.Exists(travail + "-shm"))
                throw new RefusValidationException("sidecar résiduel sur la copie de travail");
            empreinteTravail = KoboValidationSupport.Sha256(travail);
            identiteTravailAvant = KoboValidationSupport.Identite(travail);

            // 6 — altérations injectées par les variantes de refus
            if (variante == "travail-modifie")
                File.AppendAllText(travail, "X");
            if (variante == "sha-divergent")
                ModifierTitrePartieTierce("evolution-nickel");
            if (variante == "detenu-sqlite")
                detenteur = KoboValidationSupport.Ouvrir(_cible, SqliteOpenMode.ReadWrite);
            else if (variante == "detenu-raw-rw")
                detenteur = new FileStream(_cible, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            else if (variante == "detenu-raw-rwd")
                detenteur = new FileStream(_cible, FileMode.Open, FileAccess.ReadWrite,
                    FileShare.ReadWrite | FileShare.Delete);

            // 7 — dernière vérification juste avant remplacement
            if (File.Exists(_cible + "-wal") || File.Exists(_cible + "-shm"))
                throw new RefusValidationException("sidecar -wal/-shm présent avant remplacement");
            var rm = KoboValidationNative.ProcessusUtilisant(_cible);
            if (!rm.Ok)
                throw new RefusValidationException("diagnostic détenteur Windows impossible : " + rm.Error);
            if (rm.Pids.Count > 0)
                throw new RefusValidationException(
                    "détenteur Windows détecté (Restart Manager) : pid=" + string.Join(",", rm.Pids));
            if (!KoboValidationSupport.OuvertureExclusiveReussit(_cible))
                throw new RefusValidationException("détenteur Windows détecté (ouverture exclusive refusée)");

            var sFinal = KoboValidationSupport.CapturerSnapshot(_cible);
            if (!KoboValidationSupport.SnapshotsEgaux(s1, sFinal))
                throw new RefusValidationException("snapshot final divergent (cible modifiée depuis le snapshot)");

            if (KoboValidationSupport.Sha256(travail) != empreinteTravail)
                throw new RefusValidationException("SHA de la copie de travail modifié");
            if (File.Exists(travail + "-wal") || File.Exists(travail + "-shm"))
                throw new RefusValidationException("sidecar apparu sur la copie de travail");

            // 8 — remplacement atomique UNIQUE (jamais de renommage/suppression préalables)
            try
            {
                File.Move(travail, _cible, overwrite: true);
            }
            catch (Exception ex)
            {
                throw new RefusValidationException(
                    $"remplacement refusé ({ex.GetType().Name} 0x{ex.HResult:X8}) : {KoboValidationSupport.PremiereLigne(ex.Message)}");
            }

            // 9 — vérification systématique après remplacement
            if (KoboValidationSupport.Identite(_cible) != identiteTravailAvant)
                throw new RefusValidationException("identité de la cible différente de la copie de travail après remplacement");
            if (KoboValidationSupport.Sha256(_cible) != empreinteTravail)
                throw new RefusValidationException("SHA de la cible différent de la copie de travail après remplacement");
            var etatApres = KoboValidationSupport.CapturerSnapshot(_cible);
            if (etatApres.Integrite != "ok" || etatApres.SidecarsPresents)
                throw new RefusValidationException("état invalide après remplacement (intégrité/sidecars)");
            var colApres = KoboValidationSupport.LireLigneContentRw(_cible);
            if (colApres["Title"] != "La psy [TEST]")
                throw new RefusValidationException("Title inattendu après remplacement");
            foreach (var cle in colonnesAvant.Keys)
            {
                if (cle != "Title" && colApres[cle] != colonnesAvant[cle])
                    throw new RefusValidationException($"colonne altérée après remplacement : {cle}");
            }

            return new KoboValidationResult(true, false, "succès", sauvegarde, manifeste,
                sauvegardeSha, travail, empreinteTravail, identiteTravailAvant);
        }
        catch (RefusValidationException ex)
        {
            return new KoboValidationResult(false, true, ex.Message, sauvegarde, manifeste,
                sauvegardeSha, travail, empreinteTravail, identiteTravailAvant);
        }
        catch (Exception ex)
        {
            return new KoboValidationResult(false, true,
                "échec inattendu : " + KoboValidationSupport.PremiereLigne(ex.Message),
                sauvegarde, manifeste, sauvegardeSha, travail, empreinteTravail, identiteTravailAvant);
        }
        finally
        {
            detenteur?.Dispose();
        }
    }

    private void ModifierTitrePartieTierce(string titre)
    {
        using var connection = KoboValidationSupport.Ouvrir(_cible, SqliteOpenMode.ReadWrite);
        using var tx = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE content SET Title=$t WHERE ContentID='x';";
        command.Parameters.AddWithValue("$t", titre);
        command.ExecuteNonQuery();
        tx.Commit();
    }

    private static void SauvegarderDepuisRw(string source, string destination)
    {
        using var src = KoboValidationSupport.Ouvrir(source, SqliteOpenMode.ReadWrite);
        using var dst = new SqliteConnection($"Data Source={destination};Pooling=False");
        dst.Open();
        src.BackupDatabase(dst);
    }
}
