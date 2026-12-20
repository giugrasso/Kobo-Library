using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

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

    /// <summary>Seuls les livres dont le fichier local est confirmé.</summary>
    public int PresentCount => Books.Count(b => b.Status == KoboCatalogItemStatus.PresentOnDevice);

    /// <summary>Entrées sans fichier local (référence + non téléchargé établi).</summary>
    public int ReferenceWithoutLocalFileCount => Books.Count(b =>
        b.Status is KoboCatalogItemStatus.ReferenceWithoutLocalFile or KoboCatalogItemStatus.RemoteOrNotDownloaded);

    public int RemoteOrNotDownloadedCount =>
        Books.Count(b => b.Status == KoboCatalogItemStatus.RemoteOrNotDownloaded);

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
            warnings.Add("table content absente : aucun livre lisible sur la liseuse");
            return new KoboCatalogReadResult(books, warnings, technical);
        }

        using (var connection = _connections.OpenReadOnly(device))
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
        return new KoboCatalogReadResult(books, warnings, technical);
    }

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

    private static int Int(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? 0 : Convert.ToInt32(reader.GetValue(ordinal));
}
