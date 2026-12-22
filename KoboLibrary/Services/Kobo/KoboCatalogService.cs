using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using KoboLibrary.Services.Epub;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Fichier EPUB/KEPUB réellement présent sur le volume de la liseuse
/// (énuméré depuis le système de fichiers, hors dossier système <c>.kobo</c>).
/// C'est la seule source du nombre de livres physiquement présents.</summary>
public sealed record KoboPhysicalBook(
    string FullPath,
    string RelativePath,
    string FileName,
    string Extension,
    long SizeBytes,
    string BinarySha256,
    EpubFingerprint? Fingerprint,
    bool Readable);

/// <summary>Correspondance entre une entrée de la base Kobo (file://) et un
/// fichier physique réellement présent.</summary>
public sealed record KoboMatchedCatalogBook(KoboCatalogBook DatabaseBook, KoboPhysicalBook PhysicalBook);

/// <summary>Entrée de catalogue Kobo (table content, ContentType = '6') telle
/// que lue en lecture seule. La présence physique n'est jamais déduite du seul
/// ContentID : elle porte le statut explicite calculé par
/// <see cref="KoboCatalogClassifier"/> (fichier local réellement sondé sur le
/// volume, ou référence sans fichier, ou fichier introuvable, ou indéterminé).
/// Les colonnes absentes du schéma réel sont lues comme valeurs vides — aucune
/// colonne n'est présumée.</summary>
public sealed record KoboCatalogBook(
    string ContentId,
    string Title,
    string Author,
    string? Isbn,
    string Series,
    string SeriesNumber,
    int PercentRead,
    int ReadStatus,
    string DateLastRead,
    int TimeSpentReading,
    int AnnotationCount,
    bool IsSideloaded,
    string ContentType = "6",
    string MimeType = "",
    string LocalRelativePath = "",
    string LocalFullPath = "",
    KoboCatalogItemStatus Status = KoboCatalogItemStatus.PresentOnDevice,
    KoboCatalogFormat Format = KoboCatalogFormat.Unknown,
    string StatusDetail = "",
    bool? IsDownloaded = null,
    string DateCreated = "")
{
    public string SeriesLabel =>
        string.IsNullOrWhiteSpace(Series)
            ? ""
            : string.IsNullOrWhiteSpace(SeriesNumber) ? Series : $"{Series} #{SeriesNumber}";

    public bool IsPhysicallyPresent => Status == KoboCatalogItemStatus.PresentOnDevice;

    public string StatusLabel => KoboCatalogStatusText.ToFrench(Status);
}

/// <summary>Entrée non-livre de la table content (chapitres ContentType=9,
/// ressources ContentType=899, autres types) — classée technique ou
/// indéterminée et exclue du catalogue utilisateur.</summary>
public sealed record KoboCatalogTechnicalEntry(
    string ContentId,
    string ContentType,
    string Title,
    string MimeType,
    string BookId,
    KoboCatalogItemStatus Status,
    string Detail)
{
    public string StatusLabel => KoboCatalogStatusText.ToFrench(Status);
}

/// <summary>Résultat de la lecture du catalogue de la liseuse : entrées de
/// livres classées + éventuels avertissements non bloquants + entrées
/// techniques/internes (exclues du comptage « livres sur la liseuse »).</summary>
public sealed record KoboCatalogReadResult(
    IReadOnlyList<KoboCatalogBook> Books,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<KoboCatalogTechnicalEntry>? TechnicalEntries = null)
{
    public IReadOnlyList<KoboCatalogTechnicalEntry> Technical => TechnicalEntries ?? [];

    /// <summary>Livres référencés dans la base Kobo (table content,
    /// ContentType=6) — source documentaire, jamais source du comptage
    /// physique.</summary>
    public IReadOnlyList<KoboCatalogBook> KoboDatabaseBooks => Books;

    /// <summary>Fichiers réellement présents sur le volume (hors .kobo) —
    /// source unique du comptage physique.</summary>
    public IReadOnlyList<KoboPhysicalBook> PhysicalBooks { get; init; } = [];

    /// <summary>Entrées de la base reliées à un fichier physique existant.</summary>
    public IReadOnlyList<KoboMatchedCatalogBook> MatchedBooks { get; init; } = [];

    /// <summary>Entrées de la base avec chemin fichier mais sans fichier
    /// physique correspondant (références obsolètes/orphelines).</summary>
    public IReadOnlyList<KoboCatalogBook> OrphanedEntries { get; init; } = [];

    /// <summary>Fichiers physiques NON référencés dans la base Kobo (pas
    /// encore intégrés par Nickel).</summary>
    public IReadOnlyList<KoboPhysicalBook> UnindexedFiles { get; init; } = [];

    /// <summary>Références sans chemin fichier (UUID distantes/non téléchargées).</summary>
    public IReadOnlyList<KoboCatalogBook> RemoteBooks { get; init; } = [];

    /// <summary>Nombre de livres physiquement présents = fichiers sur le volume.</summary>
    public int PresentCount => PhysicalBooks.Count;

    public int PhysicalCount => PhysicalBooks.Count;
    public int MatchedCount => MatchedBooks.Count;
    public int OrphanedCount => OrphanedEntries.Count;
    public int UnindexedCount => UnindexedFiles.Count;
    public int RemoteCount => RemoteBooks.Count;

    /// <summary>Entrées sans fichier local (références distantes).</summary>
    public int ReferenceWithoutLocalFileCount => RemoteBooks.Count;

    public int RemoteOrNotDownloadedCount =>
        RemoteBooks.Count(b => b.Status == KoboCatalogItemStatus.RemoteOrNotDownloaded);

    public int MissingFileCount => Books.Count(b => b.Status == KoboCatalogItemStatus.FileMissing);

    public int UnknownBookCount => Books.Count(b => b.Status == KoboCatalogItemStatus.Unknown);

    public int TechnicalCount => Technical.Count(e => e.Status == KoboCatalogItemStatus.Technical);

    public int UnknownNonBookCount => Technical.Count(e => e.Status == KoboCatalogItemStatus.Unknown);
}

/// <summary>
/// Lecture EN LECTURE SEULE du catalogue de livres de la liseuse : titres,
/// auteurs, ISBN, série/tome, progression et dates de lecture, nombre
/// d'annotations. Aucune écriture, aucune connexion conservée ; les colonnes
/// sont sélectionnées défensivement d'après le schéma réellement inspecté.
/// </summary>
public sealed class KoboCatalogService
{
    private readonly KoboConnectionManager _connections;

    public KoboCatalogService(KoboConnectionManager connections) => _connections = connections;

    public KoboCatalogReadResult ReadCatalog(KoboDeviceInfo device, KoboSchemaReport schema)
    {
        _connections.EnsureDevicePresent(device);
        var warnings = new List<string>();
        var books = new List<KoboCatalogBook>();

        var technical = new List<KoboCatalogTechnicalEntry>();
        if (!schema.HasTable("content"))
        {
            warnings.Add("table content absente : aucun livre lisible dans la base de la liseuse");
            var physicalOnly = ReadPhysicalBooks(device, warnings);
            return new KoboCatalogReadResult(books, warnings, technical)
            {
                PhysicalBooks = physicalOnly,
                UnindexedFiles = physicalOnly,
            };
        }

        // OpenForDiagnostics (ReadWrite sans écriture) plutôt qu'OpenReadOnly :
        // sur une base WAL fermée propre, ReadOnly laisse -wal/-shm après
        // fermeture, ce qui modifie le volume de la liseuse. Aucune écriture
        // n'est exécutée ici (SELECT uniquement).
        using (var connection = _connections.OpenForDiagnostics(device))
        {
            var annotationCounts = ReadAnnotationCounts(connection, schema, warnings);

            string Col(string name, string fallback) =>
                schema.HasColumn("content", name) ? name : $"NULL AS {fallback}";

            var sql = $"""
                SELECT ContentID,
                       {Col("Title", "TitleDummy")},
                       {Col("Attribution", "AuthorDummy")},
                       {Col("ISBN", "IsbnDummy")},
                       {Col("Series", "SeriesDummy")},
                       {Col("SeriesNumber", "SeriesNumberDummy")},
                       {Col("___PercentRead", "PercentDummy")},
                       {Col("ReadStatus", "StatusDummy")},
                       {Col("DateLastRead", "LastReadDummy")},
                       {Col("TimeSpentReading", "TimeDummy")},
                       {Col("ContentType", "ContentTypeDummy")},
                       {Col("MimeType", "MimeDummy")},
                       {Col("IsDownloaded", "DownloadedDummy")},
                       {Col("DateCreated", "CreatedDummy")}
                FROM content
                WHERE TRIM(COALESCE(ContentType, '')) = '6'
                ORDER BY Title, ContentID;
                """;

            using (var command = connection.CreateCommand())
            {
                command.CommandText = sql;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var contentId = Str(reader, 0);
                    var contentType = Str(reader, 10);
                    if (contentType.Length == 0)
                        contentType = "6";
                    var mimeType = Str(reader, 11);
                    var isDownloaded = ReadNullableBool(reader, 12);
                    var classification = KoboCatalogClassifier.ClassifyBook(
                        contentId, mimeType, isDownloaded, device.DrivePath);
                    books.Add(new KoboCatalogBook(
                        contentId,
                        Str(reader, 1),
                        Str(reader, 2),
                        reader.IsDBNull(3) ? null : reader.GetString(3),
                        Str(reader, 4),
                        Str(reader, 5),
                        Int(reader, 6),
                        Int(reader, 7),
                        Str(reader, 8),
                        Int(reader, 9),
                        annotationCounts.GetValueOrDefault(contentId),
                        contentId.StartsWith("file://", StringComparison.OrdinalIgnoreCase),
                        contentType,
                        mimeType,
                        classification.LocalRelativePath,
                        classification.LocalFullPath,
                        classification.Status,
                        classification.Format,
                        classification.Detail,
                        isDownloaded,
                        Str(reader, 13)));
                }
            }

            // Entrées non-livres (chapitres, ressources, autres types) :
            // classées séparément, jamais comptées comme livres sur la liseuse.
            var nonBookSql = $"""
                SELECT ContentID,
                       {Col("ContentType", "ContentTypeDummy2")},
                       {Col("Title", "TitleDummy2")},
                       {Col("MimeType", "MimeDummy2")},
                       {Col("BookID", "BookIdDummy")}
                FROM content
                WHERE ContentType IS NULL OR TRIM(ContentType) <> '6'
                ORDER BY ContentType, ContentID;
                """;
            using (var command = connection.CreateCommand())
            {
                command.CommandText = nonBookSql;
                using var reader = command.ExecuteReader();
                while (reader.Read())
                {
                    var contentType = Str(reader, 1);
                    var mimeType = Str(reader, 3);
                    var (status, detail) = KoboCatalogClassifier.ClassifyNonBookContentType(contentType, mimeType);
                    technical.Add(new KoboCatalogTechnicalEntry(
                        Str(reader, 0), contentType, Str(reader, 2), mimeType, Str(reader, 4),
                        status, detail));
                }
            }
        }

        _connections.EnsureDevicePresent(device);

        // Catalogue physique : énumération réelle du système de fichiers (hors
        // .kobo), croisée avec les entrées ContentType=6 de la base.
        var physical = ReadPhysicalBooks(device, warnings);
        var matched = new List<KoboMatchedCatalogBook>();
        var orphaned = new List<KoboCatalogBook>();
        var remote = new List<KoboCatalogBook>();
        var physicalByPath = new Dictionary<string, KoboPhysicalBook>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in physical)
            physicalByPath.TryAdd(Path.GetFullPath(p.FullPath), p);

        var matchedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dbBook in books)
        {
            if (!dbBook.ContentId.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            {
                remote.Add(dbBook);
                continue;
            }
            if (!string.IsNullOrWhiteSpace(dbBook.LocalFullPath) &&
                physicalByPath.TryGetValue(Path.GetFullPath(dbBook.LocalFullPath), out var phys))
            {
                matched.Add(new KoboMatchedCatalogBook(dbBook, phys));
                matchedPaths.Add(Path.GetFullPath(phys.FullPath));
            }
            else
            {
                orphaned.Add(dbBook);
            }
        }
        var unindexed = physical
            .Where(p => !matchedPaths.Contains(Path.GetFullPath(p.FullPath)))
            .ToList();

        return new KoboCatalogReadResult(books, warnings, technical)
        {
            PhysicalBooks = physical,
            MatchedBooks = matched,
            OrphanedEntries = orphaned,
            UnindexedFiles = unindexed,
            RemoteBooks = remote,
        };
    }

    /// <summary>Énumère les fichiers EPUB/KEPUB réellement présents sur le
    /// volume Kobo, hors dossier système <c>.kobo</c> (et dossiers système
    /// cachés). Lecture seule : aucune modification.</summary>
    public static List<KoboPhysicalBook> ReadPhysicalBooks(KoboDeviceInfo device, List<string>? warnings = null)
    {
        var result = new List<KoboPhysicalBook>();
        var root = KoboPlacement.DeviceRoot(device);
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
        {
            warnings?.Add("volume Kobo introuvable : impossible d'énumérer les fichiers physiques");
            return result;
        }

        var pending = new Stack<string>();
        pending.Push(root);
        var fingerprints = new EpubFingerprintService();
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            IEnumerable<string> subdirs;
            IEnumerable<string> files;
            try
            {
                // Matérialiser dans le try : l'exception peut survenir pendant
                // l'itération paresseuse de Directory.Enumerate*.
                subdirs = Directory.EnumerateDirectories(directory).ToList();
                files = Directory.EnumerateFiles(directory).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings?.Add($"dossier illisible ignoré : {directory} ({ex.Message})");
                continue;
            }

            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (name.Equals(".kobo", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("System Volume Information", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("$RECYCLE.BIN", StringComparison.OrdinalIgnoreCase))
                    continue;
                pending.Push(sub);
            }

            foreach (var file in files)
            {
                if (!IsBookFile(file))
                    continue;
                try
                {
                    var info = new FileInfo(file);
                    string sha;
                    using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read,
                               FileShare.ReadWrite | FileShare.Delete))
                    {
                        sha = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
                    }
                    EpubFingerprint? fp;
                    try { fp = fingerprints.Compute(file); }
                    catch (EpubFormatException) { fp = null; }
                    var relative = Path.GetRelativePath(root, file);
                    result.Add(new KoboPhysicalBook(
                        file,
                        relative,
                        Path.GetFileName(file),
                        Path.GetExtension(file),
                        info.Length,
                        sha,
                        fp,
                        true));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warnings?.Add($"fichier illisible ignoré : {file} ({ex.Message})");
                }
            }
        }

        result.Sort((a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    private static bool IsBookFile(string path) =>
        path.EndsWith(".epub", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".kepub", StringComparison.OrdinalIgnoreCase);

    /// <summary>Lecture tolérante d'une colonne booléenne SQLite (BIT stocké
    /// en texte « true »/« false » ou en entier 0/1 selon les bases). Null si
    /// la colonne est absente ou la valeur inexploitable — jamais devinée.</summary>
    private static bool? ReadNullableBool(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;
        var value = reader.GetValue(ordinal);
        return value switch
        {
            bool b => b,
            long l => l != 0,
            int i => i != 0,
            double d => Math.Abs(d) > 0.5,
            string s => s.Trim().ToLowerInvariant() switch
            {
                "true" or "1" or "yes" => true,
                "false" or "0" or "no" => false,
                _ => null,
            },
            _ => null,
        };
    }

    private static Dictionary<string, int> ReadAnnotationCounts(
        SqliteConnection connection, KoboSchemaReport schema, List<string> warnings)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!schema.HasTable("Bookmark") || !schema.HasColumn("Bookmark", "ContentID"))
        {
            warnings.Add("table Bookmark ou colonne ContentID absente : annotations par livre non comptées");
            return counts;
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ContentID, COUNT(*) FROM Bookmark GROUP BY ContentID;";
            using var reader = command.ExecuteReader();
            while (reader.Read())
                counts[Str(reader, 0)] = Convert.ToInt32(reader.GetValue(1));
        }
        catch (SqliteException ex)
        {
            warnings.Add("comptage des annotations impossible : " + ex.Message);
        }
        return counts;
    }

    private static string Str(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetValue(ordinal)?.ToString() ?? "";

    /// <summary>Lecture entière défensive (SQLite typé dynamiquement : texte
    /// booléen possible dans une colonne numérique) — jamais d'exception de
    /// conversion, valeur non numérique → 0.</summary>
    private static int Int(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return 0;
        var value = reader.GetValue(ordinal);
        return value switch
        {
            long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
            int i => i,
            short s => s,
            byte b => b,
            bool boolean => boolean ? 1 : 0,
            double d => (int)Math.Round(d),
            string text => ParseIntText(text),
            _ => int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture),
                NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0,
        };
    }

    private static int ParseIntText(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase))
            return 1;
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase))
            return 0;
        return int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;
    }
}
