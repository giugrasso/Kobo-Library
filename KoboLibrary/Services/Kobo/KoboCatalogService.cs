using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Livre présent sur la liseuse (table content, ContentType = '6'),
/// tel que lu en lecture seule pour le catalogue et la comparaison. Les
/// colonnes absentes du schéma réel sont lues comme valeurs vides — aucune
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
    bool IsSideloaded)
{
    public string SeriesLabel =>
        string.IsNullOrWhiteSpace(Series)
            ? ""
            : string.IsNullOrWhiteSpace(SeriesNumber) ? Series : $"{Series} #{SeriesNumber}";
}

/// <summary>Résultat de la lecture du catalogue de la liseuse : livres + éventuels
/// avertissements non bloquants (colonnes ou tables annexes absentes).</summary>
public sealed record KoboCatalogReadResult(
    IReadOnlyList<KoboCatalogBook> Books,
    IReadOnlyList<string> Warnings);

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

        if (!schema.HasTable("content"))
        {
            warnings.Add("table content absente : aucun livre lisible sur la liseuse");
            return new KoboCatalogReadResult(books, warnings);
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
                       {Col("TimeSpentReading", "TimeDummy")}
                FROM content
                WHERE ContentType = '6'
                ORDER BY Title, ContentID;
                """;

            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var contentId = Str(reader, 0);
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
                    contentId.StartsWith("file://", StringComparison.OrdinalIgnoreCase)));
            }
        }

        _connections.EnsureDevicePresent(device);
        return new KoboCatalogReadResult(books, warnings);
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
