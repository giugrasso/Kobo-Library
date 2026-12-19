using KoboLibrary.Data;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>État de lecture d'un livre sur la liseuse (table content).</summary>
public sealed record KoboReadingState(
    string ContentId,
    long BookId,
    string Title,
    string Author,
    int PercentRead,
    int ReadStatus,
    string DateLastRead,
    int TimeSpentReading,
    string LastTimeStartedReading,
    string ChapterId,
    int ParagraphOffset,
    int WordOffset,
    string DeviceUpdatedAt,
    string ImportedAt);

/// <summary>Signet / surlignage / annotation importé de la table Bookmark.</summary>
public sealed record KoboAnnotation(
    string BookmarkId,
    string ContentId,
    long BookId,
    string Kind,
    string QuotedText,
    string Annotation,
    int Color,
    double ChapterProgress,
    string StartContainerPath,
    long StartOffset,
    string DateCreated,
    string DateModified,
    string ImportedAt);

/// <summary>Mot enregistré dans le dictionnaire de la liseuse (WordList).</summary>
public sealed record KoboWord(string Word, string ContentId, string DictSuffix, string DateCreated, string ImportedAt);

/// <summary>
/// Persistance LOCALE des données Kobo (migration v7) : états de lecture,
/// annotations, mots du dictionnaire, état de synchronisation des ouvrages et
/// historique. Ce dépôt n'écrit jamais sur la liseuse.
/// Règles données utilisateur :
/// <list type="bullet">
///   <item><description>Une progression plus récente n'est jamais écrasée par
///   une valeur plus ancienne (comparaison horodatée côté appareil).</description></item>
///   <item><description>Les annotations/signets ne sont jamais supprimés, même
///   si le livre est déplacé, renommé ou réimporté (clé = BookmarkID de la
///   liseuse ; le BookId local n'est que raccourci d'affichage).</description></item>
/// </list>
/// </summary>
public sealed class KoboSyncRepository
{
    private readonly LibraryDatabase _database;

    public KoboSyncRepository(LibraryDatabase database) => _database = database;

    /// <summary>Importe (ou met à jour si plus récent) un état de lecture.
    /// INSERT ... ON CONFLICT : la ligne existante n'est remplacée que si
    /// l'horodatage appareil entrant est ≥ au stocké.</summary>
    public void UpsertReadingState(KoboReadingState state)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO KoboReadingState
                (content_id, book_id, title, author, percent_read, read_status, date_last_read,
                 time_spent_reading, last_time_started_reading, chapter_id, paragraph_offset,
                 word_offset, device_updated_at, imported_at)
            VALUES ($contentId, $bookId, $title, $author, $percentRead, $readStatus, $dateLastRead,
                    $timeSpentReading, $lastTimeStartedReading, $chapterId, $paragraphOffset,
                    $wordOffset, $deviceUpdatedAt, $importedAt)
            ON CONFLICT(content_id) DO UPDATE SET
                book_id = excluded.book_id,
                title = excluded.title,
                author = excluded.author,
                percent_read = excluded.percent_read,
                read_status = excluded.read_status,
                date_last_read = excluded.date_last_read,
                time_spent_reading = excluded.time_spent_reading,
                last_time_started_reading = excluded.last_time_started_reading,
                chapter_id = excluded.chapter_id,
                paragraph_offset = excluded.paragraph_offset,
                word_offset = excluded.word_offset,
                device_updated_at = excluded.device_updated_at,
                imported_at = excluded.imported_at
            WHERE excluded.device_updated_at >= KoboReadingState.device_updated_at;
            """;
        AddReadingStateParameters(command, state);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<KoboReadingState> GetReadingStates()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT content_id, book_id, title, author, percent_read, read_status, date_last_read,
                   time_spent_reading, last_time_started_reading, chapter_id, paragraph_offset,
                   word_offset, device_updated_at, imported_at
            FROM KoboReadingState
            ORDER BY date_last_read DESC, content_id;
            """;
        using var reader = command.ExecuteReader();
        var states = new List<KoboReadingState>();
        while (reader.Read())
        {
            states.Add(new KoboReadingState(
                reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
                reader.GetInt32(4), reader.GetInt32(5), reader.GetString(6), reader.GetInt32(7),
                reader.GetString(8), reader.GetString(9), reader.GetInt32(10), reader.GetInt32(11),
                reader.GetString(12), reader.GetString(13)));
        }
        return states;
    }

    /// <summary>Importe une annotation sans jamais écraser ni supprimer
    /// l'existante : INSERT OR IGNORE (la clé BookmarkID appartient à la
    /// liseuse). Mise à jour seulement si la version appareil est plus récente.</summary>
    public void UpsertAnnotation(KoboAnnotation annotation)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO KoboAnnotations
                (bookmark_id, content_id, book_id, kind, quoted_text, annotation, color,
                 chapter_progress, start_container_path, start_offset, date_created, date_modified, imported_at)
            VALUES ($bookmarkId, $contentId, $bookId, $kind, $quotedText, $annotation, $color,
                    $chapterProgress, $startContainerPath, $startOffset, $dateCreated, $dateModified, $importedAt)
            ON CONFLICT(bookmark_id) DO UPDATE SET
                content_id = excluded.content_id,
                book_id = excluded.book_id,
                kind = excluded.kind,
                quoted_text = excluded.quoted_text,
                annotation = excluded.annotation,
                color = excluded.color,
                chapter_progress = excluded.chapter_progress,
                start_container_path = excluded.start_container_path,
                start_offset = excluded.start_offset,
                date_created = excluded.date_created,
                date_modified = excluded.date_modified,
                imported_at = excluded.imported_at
            WHERE excluded.date_modified >= KoboAnnotations.date_modified;
            """;
        command.Parameters.AddWithValue("$bookmarkId", annotation.BookmarkId);
        command.Parameters.AddWithValue("$contentId", annotation.ContentId);
        command.Parameters.AddWithValue("$bookId", annotation.BookId);
        command.Parameters.AddWithValue("$kind", annotation.Kind);
        command.Parameters.AddWithValue("$quotedText", annotation.QuotedText);
        command.Parameters.AddWithValue("$annotation", annotation.Annotation);
        command.Parameters.AddWithValue("$color", annotation.Color);
        command.Parameters.AddWithValue("$chapterProgress", annotation.ChapterProgress);
        command.Parameters.AddWithValue("$startContainerPath", annotation.StartContainerPath);
        command.Parameters.AddWithValue("$startOffset", annotation.StartOffset);
        command.Parameters.AddWithValue("$dateCreated", annotation.DateCreated);
        command.Parameters.AddWithValue("$dateModified", annotation.DateModified);
        command.Parameters.AddWithValue("$importedAt", annotation.ImportedAt);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<KoboAnnotation> GetAnnotations()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bookmark_id, content_id, book_id, kind, quoted_text, annotation, color,
                   chapter_progress, start_container_path, start_offset, date_created, date_modified, imported_at
            FROM KoboAnnotations
            ORDER BY date_created DESC, bookmark_id;
            """;
        using var reader = command.ExecuteReader();
        var annotations = new List<KoboAnnotation>();
        while (reader.Read())
        {
            annotations.Add(new KoboAnnotation(
                reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetDouble(7),
                reader.GetString(8), reader.GetInt64(9), reader.GetString(10), reader.GetString(11),
                reader.GetString(12)));
        }
        return annotations;
    }

    /// <summary>Insère un mot du dictionnaire sans doublon (INSERT OR IGNORE —
    /// clé (mot, content_id)).</summary>
    public void InsertWordIfMissing(KoboWord word)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO KoboWords (word, content_id, dict_suffix, date_created, imported_at)
            VALUES ($word, $contentId, $dictSuffix, $dateCreated, $importedAt);
            """;
        command.Parameters.AddWithValue("$word", word.Word);
        command.Parameters.AddWithValue("$contentId", word.ContentId);
        command.Parameters.AddWithValue("$dictSuffix", word.DictSuffix);
        command.Parameters.AddWithValue("$dateCreated", word.DateCreated);
        command.Parameters.AddWithValue("$importedAt", word.ImportedAt);
        command.ExecuteNonQuery();
    }

    public IReadOnlyList<KoboWord> GetWords()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT word, content_id, dict_suffix, date_created, imported_at FROM KoboWords ORDER BY word;";
        using var reader = command.ExecuteReader();
        var words = new List<KoboWord>();
        while (reader.Read())
            words.Add(new KoboWord(reader.GetString(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4)));
        return words;
    }

    /// <summary>Met à jour le lien liseuse + état de synchronisation d'un
    /// ouvrage (colonnes Books, migration v7).</summary>
    public void SetBookKoboInfo(long bookId, string contentId, string syncState, string deviceLabel, string lastSync)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Books
            SET kobo_content_id = $contentId, kobo_sync_state = $syncState,
                kobo_device_label = $deviceLabel, kobo_last_sync = $lastSync
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", bookId);
        command.Parameters.AddWithValue("$contentId", contentId);
        command.Parameters.AddWithValue("$syncState", syncState);
        command.Parameters.AddWithValue("$deviceLabel", deviceLabel);
        command.Parameters.AddWithValue("$lastSync", lastSync);
        command.ExecuteNonQuery();
    }

    private static void AddReadingStateParameters(SqliteCommand command, KoboReadingState state)
    {
        command.Parameters.AddWithValue("$contentId", state.ContentId);
        command.Parameters.AddWithValue("$bookId", state.BookId);
        command.Parameters.AddWithValue("$title", state.Title);
        command.Parameters.AddWithValue("$author", state.Author);
        command.Parameters.AddWithValue("$percentRead", state.PercentRead);
        command.Parameters.AddWithValue("$readStatus", state.ReadStatus);
        command.Parameters.AddWithValue("$dateLastRead", state.DateLastRead);
        command.Parameters.AddWithValue("$timeSpentReading", state.TimeSpentReading);
        command.Parameters.AddWithValue("$lastTimeStartedReading", state.LastTimeStartedReading);
        command.Parameters.AddWithValue("$chapterId", state.ChapterId);
        command.Parameters.AddWithValue("$paragraphOffset", state.ParagraphOffset);
        command.Parameters.AddWithValue("$wordOffset", state.WordOffset);
        command.Parameters.AddWithValue("$deviceUpdatedAt", state.DeviceUpdatedAt);
        command.Parameters.AddWithValue("$importedAt", state.ImportedAt);
    }
}
