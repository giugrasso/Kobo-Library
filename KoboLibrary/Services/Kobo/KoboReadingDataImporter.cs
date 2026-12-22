using System.Globalization;
using System.IO;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Résultat d'un import des données de lecture de la liseuse.
/// <see cref="Conflicts"/> décrit en français les conflits détectés (aucune
/// valeur n'est écrasée sans règle de résolution fiable — ils sont présentés
/// à l'utilisateur).</summary>
public sealed record KoboImportReport(
    int ReadingStates,
    int Annotations,
    int Words,
    IReadOnlyDictionary<long, string> AutoLinks,
    IReadOnlyList<KoboMatchSuggestion> Suggestions,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Conflicts,
    /// <summary>Ouvrages associés par identité binaire (fichier identique
    /// octet pour octet, SHA-256 vérifié) — preuve forte, seule autorisée à
    /// remplacer un lien Kobo connu devenu obsolète (absent de la liseuse).</summary>
    IReadOnlySet<long>? BinaryIdentityBookIds = null);

/// <summary>
/// Importe DEpuis la liseuse (lecture seule) : état de lecture (progression,
/// statut, dernière lecture, temps passé, position), signets/surlignages/
/// annotations (table Bookmark) et mots du dictionnaire (WordList).
/// Les requêtes sont construites défensivement : seules les colonnes
/// réellement observées dans le schéma sont lues.
/// Interruption propre : tout est lu en mémoire AVANT toute écriture locale —
/// si la liseuse disparaît pendant la lecture, aucune écriture partielle.
/// </summary>
public sealed class KoboReadingDataImporter
{
    private readonly KoboConnectionManager _connections;
    private readonly KoboDatabaseInspector _inspector;

    public KoboReadingDataImporter(KoboConnectionManager connections, KoboDatabaseInspector inspector)
    {
        _connections = connections;
        _inspector = inspector;
    }

    public KoboImportReport Import(
        KoboDeviceInfo device,
        KoboSchemaReport schema,
        KoboSyncRepository local,
        IReadOnlyList<Book> localBooks,
        KoboCatalogReadResult? catalog = null)
    {
        _connections.EnsureDevicePresent(device);

        var warnings = new List<string>();
        List<DeviceReading> deviceReadings;
        List<DeviceBookmarkRow> deviceBookmarks;
        List<DeviceWordRow> deviceWords;

        // ReadWrite sans écriture (SELECT uniquement) : ne laisse aucun sidecar
        // -wal/-shm sur la liseuse, contrairement à OpenReadOnly sur base WAL.
        using (var connection = _connections.OpenForDiagnostics(device))
        {
            deviceReadings = ReadReadings(connection, schema, warnings);
            deviceBookmarks = ReadBookmarks(connection, schema, warnings);
            deviceWords = ReadWords(connection, schema, warnings);
        }

        // La liseuse a-t-elle tenu jusqu'au bout de la lecture ?
        _connections.EnsureDevicePresent(device);

        // Identification stable local ↔ liseuse (pur, testable). Lorsqu'un
        // catalogue classifié est fourni, seuls les livres dont le fichier
        // PHYSIQUE est confirmé peuvent être associés automatiquement : une
        // référence sans fichier local, un fichier introuvable ou une entrée
        // indéterminée n'est JAMAIS associée automatiquement à un EPUB local.
        // Les états de lecture/annotations de toutes les entrées restent
        // importés (métadonnées et progression conservées).
        HashSet<string>? presentContentIds = catalog?
            .Books
            .Where(b => b.Status == KoboCatalogItemStatus.PresentOnDevice)
            .Select(b => b.ContentId)
            .ToHashSet(StringComparer.Ordinal);
        var deviceBooks = deviceReadings
            .Where(r => presentContentIds is null || presentContentIds.Contains(r.ContentId))
            .Select(r => new DeviceBook(r.ContentId, r.Title, r.Author, r.Isbn))
            .ToList();
        // Association à preuve forte : fichier local et fichier physique de la
        // liseuse strictement identiques (même SHA-256 binaire), même quand
        // les métadonnées ont changé (ISBN liseuse = UUID/calibre, titre
        // suffixé, dossier réorganisé). Ce sont les copies déposées par
        // KoboLibrary : l'identité du contenu est une preuve, pas une
        // ressemblance de titre.
        var strongLinks = FindBinaryIdentityLinks(localBooks, catalog);
        var matcherLocalBooks = strongLinks.Count == 0
            ? localBooks
            : localBooks.Where(b => !strongLinks.ContainsKey(b.Id)).ToList();
        var (matcherAutoLinks, suggestions) = KoboBookMatcher.Match(matcherLocalBooks, deviceBooks);
        var autoLinks = new Dictionary<long, string>(matcherAutoLinks);
        foreach (var (bookId, contentId) in strongLinks)
            autoLinks[bookId] = contentId;
        if (strongLinks.Count > 0)
            suggestions = suggestions.Where(s => !autoLinks.ContainsKey(s.LocalBookId)).ToList();

        var now = DateTime.UtcNow.ToString("O");
        var stateCount = 0;
        var annotationCount = 0;
        var wordCount = 0;
        var conflicts = new List<string>();

        foreach (var reading in deviceReadings)
        {
            var bookId = MatchBookId(autoLinks, reading.ContentId);
            var (decision, reason) = local.ImportReadingState(new KoboReadingState(
                reading.ContentId,
                bookId,
                reading.Title,
                reading.Author,
                reading.PercentRead,
                reading.ReadStatus,
                reading.DateLastRead,
                reading.TimeSpentReading,
                reading.LastTimeStartedReading,
                reading.ChapterId,
                reading.ParagraphOffset,
                reading.WordOffset,
                DeviceUpdatedAt(reading),
                now), device.DisplayLabel);

            if (decision != KoboImportDecision.Applied && !string.IsNullOrEmpty(reason))
                conflicts.Add($"« {reading.Title} » : {reason}.");

            // Cohérence ReadStatus ↔ ___PercentRead : signalée, jamais corrigée.
            var coherence = KoboReadingPolicy.CheckCoherence(reading.PercentRead, reading.ReadStatus);
            if (coherence is not null)
            {
                warnings.Add($"« {reading.Title} » : {coherence}");
                local.RecordConflict(new KoboSyncConflict(
                    0, reading.ContentId, bookId, KoboConflictKinds.Coherence, reading.Title,
                    $"ReadStatus {reading.ReadStatus}", $"___PercentRead {reading.PercentRead}",
                    reading.DateLastRead, reading.DateLastRead, coherence, now, Resolved: false));
            }

            stateCount++;
        }

        foreach (var bookmark in deviceBookmarks)
        {
            var (decision, reason) = local.ImportAnnotation(new KoboAnnotation(
                bookmark.BookmarkId,
                bookmark.ContentId,
                MatchBookId(autoLinks, bookmark.ContentId),
                bookmark.Kind,
                bookmark.Text,
                bookmark.Annotation,
                bookmark.Color,
                bookmark.ChapterProgress,
                bookmark.StartContainerPath,
                bookmark.StartOffset,
                bookmark.DateCreated,
                bookmark.DateModified,
                now,
                bookmark.Hidden,
                bookmark.VolumeId));

            if (decision != KoboImportDecision.Applied && !string.IsNullOrEmpty(reason))
                conflicts.Add($"Signet {bookmark.BookmarkId} (« {Truncate(bookmark.Text, 60)} ») : {reason}.");

            annotationCount++;
        }

        foreach (var word in deviceWords)
        {
            local.InsertWordIfMissing(new KoboWord(word.Text, word.VolumeId, word.DictSuffix, word.DateCreated, now));
            wordCount++;
        }

        return new KoboImportReport(stateCount, annotationCount, wordCount, autoLinks, suggestions, warnings, conflicts,
            strongLinks.Keys.ToHashSet());
    }

    private static string Truncate(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum] + "…";

    /// <summary>Associations fortes livre local ↔ entrée Kobo physiquement
    /// présente : même SHA-256 binaire que le fichier de la liseuse (copie
    /// exacte). Un contenu en double d'un côté ou de l'autre (plusieurs
    /// fichiers identiques) est ambigu et n'est jamais associé.</summary>
    private static Dictionary<long, string> FindBinaryIdentityLinks(
        IReadOnlyList<Book> localBooks, KoboCatalogReadResult? catalog)
    {
        var result = new Dictionary<long, string>();
        if (catalog is null || catalog.MatchedBooks.Count == 0)
            return result;

        var deviceByHash = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in catalog.MatchedBooks)
        {
            if (match.DatabaseBook.Status != KoboCatalogItemStatus.PresentOnDevice)
                continue;
            var hash = match.PhysicalBook.BinarySha256;
            if (string.IsNullOrWhiteSpace(hash))
                continue;
            if (deviceByHash.ContainsKey(hash))
                deviceByHash[hash] = null; // plusieurs fichiers liseuse identiques : ambigu
            else
                deviceByHash[hash] = match.DatabaseBook.ContentId;
        }
        if (deviceByHash.Count == 0)
            return result;

        var localByHash = new Dictionary<string, List<long>>(StringComparer.OrdinalIgnoreCase);
        var hashByBook = new Dictionary<long, string>();
        foreach (var book in localBooks)
        {
            if (string.IsNullOrWhiteSpace(book.FilePath) || !File.Exists(book.FilePath))
                continue;
            string hash;
            try
            {
                hash = LibraryService.ComputeSha256(book.FilePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (!localByHash.TryGetValue(hash, out var ids))
                localByHash[hash] = ids = [];
            ids.Add(book.Id);
            hashByBook[book.Id] = hash;
        }

        foreach (var (bookId, hash) in hashByBook)
        {
            if (localByHash[hash].Count != 1)
                continue; // plusieurs livres locaux identiques : ambigu
            if (deviceByHash.TryGetValue(hash, out var contentId) && contentId is not null)
                result[bookId] = contentId;
        }
        return result;
    }

    private static long MatchBookId(IReadOnlyDictionary<long, string> autoLinks, string contentId)
    {
        foreach (var (bookId, linkedContentId) in autoLinks)
        {
            if (string.Equals(linkedContentId, contentId, StringComparison.Ordinal))
                return bookId;
        }
        return 0; //pas de lien certain : les données restent importées, rattachées plus tard
    }

    private static string DeviceUpdatedAt(DeviceReading reading) =>
        !string.IsNullOrEmpty(reading.DateLastRead) ? reading.DateLastRead
        : !string.IsNullOrEmpty(reading.LastTimeStartedReading) ? reading.LastTimeStartedReading
        : "";

    // ---- Lectures défensives (colonnes observées uniquement) ----------------

    private sealed record DeviceReading(
        string ContentId, string Title, string Author, string? Isbn,
        int PercentRead, int ReadStatus, string DateLastRead, int TimeSpentReading,
        string LastTimeStartedReading, string ChapterId, int ParagraphOffset, int WordOffset);

    private sealed record DeviceBookmarkRow(
        string BookmarkId, string ContentId, string Kind, string Text, string Annotation,
        int Color, double ChapterProgress, string StartContainerPath, long StartOffset,
        string DateCreated, string DateModified, int Hidden, string VolumeId);

    private sealed record DeviceWordRow(string Text, string VolumeId, string DictSuffix, string DateCreated);

    private static List<DeviceReading> ReadReadings(Microsoft.Data.Sqlite.SqliteConnection connection, KoboSchemaReport schema, List<string> warnings)
    {
        var readings = new List<DeviceReading>();
        if (!schema.HasTable("content"))
        {
            warnings.Add("table content absente : aucun état de lecture importé");
            return readings;
        }

        // Sélection défensive : chaque colonne n'est lue que si observée.
        string Col(string name, string fallback) => schema.HasColumn("content", name) ? name : $"NULL AS {fallback}";
        var sql = $"""
            SELECT ContentID,
                   {Col("Title", "TitleDummy")},
                   {Col("Attribution", "AuthorDummy")},
                   {Col("ISBN", "IsbnDummy")},
                   {Col("___PercentRead", "PercentDummy")},
                   {Col("ReadStatus", "StatusDummy")},
                   {Col("DateLastRead", "LastReadDummy")},
                   {Col("TimeSpentReading", "TimeDummy")},
                   {Col("LastTimeStartedReading", "StartedDummy")},
                   {Col("ChapterIDBookmarked", "ChapterDummy")},
                   {Col("ParagraphBookmarked", "ParagraphDummy")},
                   {Col("BookmarkWordOffset", "WordDummy")}
            FROM content
            WHERE TRIM(COALESCE(ContentType, '')) = '6';
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            readings.Add(new DeviceReading(
                reader.GetString(0),
                Str(reader, 1), Str(reader, 2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                Int(reader, 4), Int(reader, 5), Str(reader, 6), Int(reader, 7),
                Str(reader, 8), Str(reader, 9), Int(reader, 10), Int(reader, 11)));
        }
        return readings;
    }

    private static List<DeviceBookmarkRow> ReadBookmarks(Microsoft.Data.Sqlite.SqliteConnection connection, KoboSchemaReport schema, List<string> warnings)
    {
        var bookmarks = new List<DeviceBookmarkRow>();
        if (!schema.HasTable("Bookmark") || !schema.HasColumn("Bookmark", "BookmarkID"))
        {
            warnings.Add("table Bookmark absente ou sans BookmarkID : aucun signet importé");
            return bookmarks;
        }

        string Col(string name, string fallback) => schema.HasColumn("Bookmark", name) ? name : $"NULL AS {fallback}";
        var sql = $"""
            SELECT BookmarkID,
                   {Col("ContentID", "ContentDummy")},
                   {Col("Type", "TypeDummy")},
                   {Col("Text", "TextDummy")},
                   {Col("Annotation", "AnnotationDummy")},
                   {Col("Color", "ColorDummy")},
                   {Col("ChapterProgress", "ProgressDummy")},
                   {Col("StartContainerPath", "PathDummy")},
                   {Col("StartOffset", "OffsetDummy")},
                   {Col("DateCreated", "CreatedDummy")},
                   {Col("DateModified", "ModifiedDummy")},
                   {Col("Hidden", "HiddenDummy")},
                   {Col("VolumeID", "BookmarkVolumeDummy")}
            FROM Bookmark;
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            bookmarks.Add(new DeviceBookmarkRow(
                reader.GetString(0), Str(reader, 1), Str(reader, 2), Str(reader, 3), Str(reader, 4),
                Int(reader, 5), Double(reader, 6), Str(reader, 7),
                Long(reader, 8), Str(reader, 9), Str(reader, 10),
                Int(reader, 11), Str(reader, 12)));
        }
        return bookmarks;
    }

    private static List<DeviceWordRow> ReadWords(Microsoft.Data.Sqlite.SqliteConnection connection, KoboSchemaReport schema, List<string> warnings)
    {
        var words = new List<DeviceWordRow>();
        if (!schema.HasTable("WordList") || !schema.HasColumn("WordList", "Text"))
        {
            warnings.Add("table WordList absente ou sans colonne Text : aucun mot importé");
            return words;
        }

        string Col(string name, string fallback) => schema.HasColumn("WordList", name) ? name : $"NULL AS {fallback}";
        var sql = $"""
            SELECT Text,
                   {Col("VolumeId", "VolumeDummy")},
                   {Col("DictSuffix", "SuffixDummy")},
                   {Col("DateCreated", "CreatedDummy")}
            FROM WordList;
            """;

        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        while (reader.Read())
            words.Add(new DeviceWordRow(Str(reader, 0), Str(reader, 1), Str(reader, 2), Str(reader, 3)));
        return words;
    }

    private static string Str(Microsoft.Data.Sqlite.SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? "" : reader.GetValue(ordinal)?.ToString() ?? "";

    /// <summary>Lecture entière défensive : SQLite est typé dynamiquement et
    /// une même colonne peut contenir un entier ou du texte booléen observé
    /// sur la vraie liseuse (ex. Bookmark.Hidden = 'false'). Jamais
    /// d'exception de conversion : valeur non numérique → 0.</summary>
    private static int Int(Microsoft.Data.Sqlite.SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return 0;
        return reader.GetValue(ordinal) switch
        {
            long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
            int i => i,
            short s => s,
            byte b => b,
            bool boolean => boolean ? 1 : 0,
            double d => (int)Math.Round(d),
            string text => ParseIntText(text),
            _ => int.TryParse(Convert.ToString(reader.GetValue(ordinal), CultureInfo.InvariantCulture),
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

    private static long Long(Microsoft.Data.Sqlite.SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return 0;
        return reader.GetValue(ordinal) switch
        {
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            bool boolean => boolean ? 1L : 0L,
            double d => (long)Math.Round(d),
            string text => long.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : ParseIntText(text),
            _ => 0,
        };
    }

    private static double Double(Microsoft.Data.Sqlite.SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return 0;
        return reader.GetValue(ordinal) switch
        {
            double d => d,
            long l => l,
            int i => i,
            short s => s,
            byte b => b,
            bool boolean => boolean ? 1 : 0,
            string text when double.TryParse(text.Trim(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var parsed) => parsed,
            string text when double.TryParse(text.Trim(), NumberStyles.Float,
                CultureInfo.CurrentCulture, out var parsed) => parsed,
            _ => 0,
        };
    }
}
