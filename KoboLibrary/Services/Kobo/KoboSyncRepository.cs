using KoboLibrary.Data;
using KoboLibrary.Models;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>État de lecture d'un livre sur la liseuse (table content).
/// Les valeurs portent la provenance appareil ; la résolution locale/liseuse
/// est explicite (<see cref="SyncStatus"/>).</summary>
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
    string ImportedAt,
    /// <summary>« synced » (résolu), « conflict » (conflit certain : valeur
    /// appareil plus ancienne conservée), « uncertain » (résolution impossible :
    /// date absente/invalide ou identique avec valeurs différentes).</summary>
    string SyncStatus = KoboSyncStates.Synced,
    string ConflictReason = "",
    string FirstSeenAt = "");

/// <summary>Signet / surlignage / annotation importé de la table Bookmark.
/// Toutes les informations de position et d'identification de la liseuse sont
/// préservées telles quelles (BookmarkID, VolumeID, ContentID, Hidden…).</summary>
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
    string ImportedAt,
    /// <summary>Signet masqué sur la liseuse (colonne Bookmark.Hidden) —
    /// conservé tel quel, jamais interprété ni modifié en phase courante.</summary>
    int Hidden = 0,
    string VolumeId = "");

/// <summary>Mot enregistré dans le dictionnaire de la liseuse (WordList).</summary>
public sealed record KoboWord(string Word, string ContentId, string DictSuffix, string DateCreated, string ImportedAt);

/// <summary>Conflit détecté lors d'une synchronisation : jamais résolu
/// automatiquement, présenté à l'utilisateur (table KoboSyncConflicts).</summary>
public sealed record KoboSyncConflict(
    long Id,
    string ContentId,
    long BookId,
    string Kind,
    string Title,
    string LocalValue,
    string DeviceValue,
    string LocalDate,
    string DeviceDate,
    string Reason,
    string DetectedAt,
    bool Resolved);

/// <summary>Types de conflits enregistrés.</summary>
public static class KoboConflictKinds
{
    public const string Progression = "progression";
    public const string Annotation = "annotation";
    public const string Link = "lien";
    public const string Coherence = "coherence";
}

/// <summary>
/// Persistance LOCALE des données Kobo (migrations v7 + v8) : états de
/// lecture, annotations, mots du dictionnaire, conflits détectés, état de
/// synchronisation des ouvrages et historique. Ce dépôt n'écrit jamais sur
/// la liseuse.
/// Règles données utilisateur :
/// <list type="bullet">
///   <item><description>Aucune progression n'est écrasée sans règle de
///   résolution fiable (<see cref="KoboReadingPolicy"/>) : valeur appareil plus
///   ancienne ou date non fiable = rien n'est modifié, le conflit est
///   enregistré et présenté à l'utilisateur.</description></item>
///   <item><description>Les annotations/signets ne sont jamais supprimés, même
///   si le livre est déplacé, renommé ou réimporté (clé = BookmarkID de la
///   liseuse ; le BookId local n'est que raccourci d'affichage).</description></item>
/// </list>
/// </summary>
public sealed class KoboSyncRepository
{
    private readonly LibraryDatabase _database;

    public KoboSyncRepository(LibraryDatabase database) => _database = database;

    // ---- États de lecture -----------------------------------------------------

    /// <summary>Importe un état de lecture appareil en appliquant la politique
    /// de résolution (<see cref="KoboReadingPolicy.Decide"/>) :
    /// première importation ou date appareil strictement plus récente =
    /// appliqué ; sinon rien n'est écrasé et le conflit est enregistré.
    /// Renvoie la décision + la raison (français).</summary>
    public (KoboImportDecision Decision, string Reason) ImportReadingState(KoboReadingState state, string deviceLabel)
    {
        var stored = GetReadingState(state.ContentId);
        var decision = KoboReadingPolicy.Decide(stored, state, out var reason);

        using var connection = _database.CreateConnection();
        using var transaction = connection.BeginTransaction();
        var committed = false;
        try
        {
            using (var command = connection.CreateCommand())
            {
                command.Transaction = transaction;
                if (stored is null)
                {
                    command.CommandText = """
                        INSERT INTO KoboReadingState
                            (content_id, book_id, title, author, percent_read, read_status, date_last_read,
                             time_spent_reading, last_time_started_reading, chapter_id, paragraph_offset,
                             word_offset, device_updated_at, imported_at, sync_status, conflict_reason, first_seen_at)
                        VALUES ($contentId, $bookId, $title, $author, $percentRead, $readStatus, $dateLastRead,
                                $timeSpentReading, $lastTimeStartedReading, $chapterId, $paragraphOffset,
                                $wordOffset, $deviceUpdatedAt, $importedAt, $syncStatus, $conflictReason, $importedAt);
                        """;
                    AddReadingStateParameters(command, state);
                    command.Parameters.AddWithValue("$syncStatus",
                        decision == KoboImportDecision.Uncertain ? "uncertain" : "synced");
                    command.Parameters.AddWithValue("$conflictReason",
                        decision == KoboImportDecision.Uncertain ? reason : "");
                    command.ExecuteNonQuery();
                }
                else if (decision == KoboImportDecision.Applied)
                {
                    command.CommandText = """
                        UPDATE KoboReadingState SET
                            book_id = $bookId, title = $title, author = $author,
                            percent_read = $percentRead, read_status = $readStatus,
                            date_last_read = $dateLastRead, time_spent_reading = $timeSpentReading,
                            last_time_started_reading = $lastTimeStartedReading, chapter_id = $chapterId,
                            paragraph_offset = $paragraphOffset, word_offset = $wordOffset,
                            device_updated_at = $deviceUpdatedAt, imported_at = $importedAt,
                            sync_status = 'synced', conflict_reason = ''
                        WHERE content_id = $contentId;
                        """;
                    AddReadingStateParameters(command, state);
                    command.ExecuteNonQuery();

                    // Un conflit de progression non résolu sur ce contenu est
                    // levé : la valeur appareil plus récente fait foi.
                    // Commande dédiée : réutiliser la commande précédente
                    // transporterait ses paramètres déjà liés (doublons).
                    using (var resolve = connection.CreateCommand())
                    {
                        resolve.Transaction = transaction;
                        ResolveConflicts(resolve, state.ContentId, KoboConflictKinds.Progression);
                    }
                }
                else
                {
                    // Conflit ou incertitude : aucune valeur n'est écrasée ;
                    // seul l'état de résolution est mis à jour.
                    command.CommandText = """
                        UPDATE KoboReadingState SET sync_status = $syncStatus, conflict_reason = $conflictReason
                        WHERE content_id = $contentId;
                        """;
                    command.Parameters.AddWithValue("$contentId", state.ContentId);
                    command.Parameters.AddWithValue("$syncStatus",
                        decision == KoboImportDecision.Conflict ? "conflict" : "uncertain");
                    command.Parameters.AddWithValue("$conflictReason", reason);
                    command.ExecuteNonQuery();
                }
                transaction.Commit();
                committed = true;
            }

            if (decision != KoboImportDecision.Applied)
            {
                RecordConflict(new KoboSyncConflict(
                    0, state.ContentId, state.BookId, KoboConflictKinds.Progression, state.Title,
                    DescribeState(stored), DescribeState(state),
                    stored?.DeviceUpdatedAt ?? "", state.DeviceUpdatedAt, reason,
                    DateTime.UtcNow.ToString("O"), Resolved: false));
            }

            return (decision, reason);
        }
        catch
        {
            // Ne jamais tenter un rollback sur une transaction déjà committée :
            // l'exception secondaire masquerait la vraie erreur.
            if (!committed)
                transaction.Rollback();
            throw;
        }
    }

    public KoboReadingState? GetReadingState(string contentId)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = ReadingStateSelect + " WHERE content_id = $contentId;";
        command.Parameters.AddWithValue("$contentId", contentId);
        return ReadReadingState(command);
    }

    public IReadOnlyList<KoboReadingState> GetReadingStates()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = ReadingStateSelect + " ORDER BY date_last_read DESC, content_id;";
        return ReadReadingStates(command);
    }

    private const string ReadingStateSelect = """
        SELECT content_id, book_id, title, author, percent_read, read_status, date_last_read,
               time_spent_reading, last_time_started_reading, chapter_id, paragraph_offset,
               word_offset, device_updated_at, imported_at, sync_status, conflict_reason, first_seen_at
        FROM KoboReadingState
        """;

    private static KoboReadingState? ReadReadingState(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadReadingState(reader) : null;
    }

    private static IReadOnlyList<KoboReadingState> ReadReadingStates(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var states = new List<KoboReadingState>();
        while (reader.Read())
            states.Add(ReadReadingState(reader));
        return states;
    }

    private static KoboReadingState ReadReadingState(SqliteDataReader reader) => new(
        reader.GetString(0), reader.GetInt64(1), reader.GetString(2), reader.GetString(3),
        reader.GetInt32(4), reader.GetInt32(5), reader.GetString(6), reader.GetInt32(7),
        reader.GetString(8), reader.GetString(9), reader.GetInt32(10), reader.GetInt32(11),
        reader.GetString(12), reader.GetString(13), reader.GetString(14), reader.GetString(15),
        reader.GetString(16));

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

    private static string DescribeState(KoboReadingState? state) =>
        state is null ? "(aucune)" : $"{state.PercentRead} %, lu le {state.DateLastRead}";

    // ---- Annotations -----------------------------------------------------------

    /// <summary>Importe une annotation. La clé BookmarkID appartient à la
    /// liseuse : la ligne existante n'est remplacée que si la version appareil
    /// est strictement plus récente (DateModified) ; sinon rien n'est écrasé
    /// et le conflit est enregistré. Aucune suppression n'est jamais émise.</summary>
    public (KoboImportDecision Decision, string Reason) ImportAnnotation(KoboAnnotation annotation)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bookmark_id, content_id, book_id, kind, quoted_text, annotation, color,
                   chapter_progress, start_container_path, start_offset, date_created, date_modified,
                   imported_at, hidden, volume_id
            FROM KoboAnnotations WHERE bookmark_id = $bookmarkId;
            """;
        command.Parameters.AddWithValue("$bookmarkId", annotation.BookmarkId);

        KoboAnnotation? stored = null;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
                stored = new KoboAnnotation(
                    reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                    reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetDouble(7),
                    reader.GetString(8), reader.GetInt64(9), reader.GetString(10), reader.GetString(11),
                    reader.GetString(12), reader.GetInt32(13), reader.GetString(14));
        }

        var decision = KoboImportDecision.Applied;
        var reason = stored is null ? "première importation" : "";

        if (stored is not null)
        {
            var incomingValid = KoboReadingPolicy.TryParseKoboDate(annotation.DateModified, out var incomingDate);
            var storedValid = KoboReadingPolicy.TryParseKoboDate(stored.DateModified, out var storedDate);

            if (!ValuesIdentiques(stored, annotation))
            {
                if (!incomingValid)
                {
                    decision = KoboImportDecision.Uncertain;
                    reason = "date de modification appareil absente ou invalide — annotation conservée";
                }
                else if (!storedValid)
                {
                    decision = KoboImportDecision.Uncertain;
                    reason = "date de modification stockée absente ou invalide — annotation conservée";
                }
                else if (incomingDate > storedDate)
                    reason = "annotation appareil plus récente — appliquée";
                else if (incomingDate < storedDate)
                {
                    decision = KoboImportDecision.Conflict;
                    reason = "annotation appareil plus ancienne que la version stockée — conservée";
                }
                else
                {
                    decision = KoboImportDecision.Uncertain;
                    reason = "dates identiques mais contenus différents — annotation conservée";
                }
            }
        }

        if (decision == KoboImportDecision.Applied)
        {
            using var write = connection.CreateCommand();
            write.CommandText = """
                INSERT INTO KoboAnnotations
                    (bookmark_id, content_id, book_id, kind, quoted_text, annotation, color,
                     chapter_progress, start_container_path, start_offset, date_created, date_modified,
                     imported_at, hidden, volume_id)
                VALUES ($bookmarkId, $contentId, $bookId, $kind, $quotedText, $annotation, $color,
                        $chapterProgress, $startContainerPath, $startOffset, $dateCreated, $dateModified,
                        $importedAt, $hidden, $volumeId)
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
                    imported_at = excluded.imported_at,
                    hidden = excluded.hidden,
                    volume_id = excluded.volume_id;
                """;
            write.Parameters.AddWithValue("$bookmarkId", annotation.BookmarkId);
            write.Parameters.AddWithValue("$contentId", annotation.ContentId);
            write.Parameters.AddWithValue("$bookId", annotation.BookId);
            write.Parameters.AddWithValue("$kind", annotation.Kind);
            write.Parameters.AddWithValue("$quotedText", annotation.QuotedText);
            write.Parameters.AddWithValue("$annotation", annotation.Annotation);
            write.Parameters.AddWithValue("$color", annotation.Color);
            write.Parameters.AddWithValue("$chapterProgress", annotation.ChapterProgress);
            write.Parameters.AddWithValue("$startContainerPath", annotation.StartContainerPath);
            write.Parameters.AddWithValue("$startOffset", annotation.StartOffset);
            write.Parameters.AddWithValue("$dateCreated", annotation.DateCreated);
            write.Parameters.AddWithValue("$dateModified", annotation.DateModified);
            write.Parameters.AddWithValue("$importedAt", annotation.ImportedAt);
            write.Parameters.AddWithValue("$hidden", annotation.Hidden);
            write.Parameters.AddWithValue("$volumeId", annotation.VolumeId);
            write.ExecuteNonQuery();
        }
        else
        {
            RecordConflict(new KoboSyncConflict(
                0, annotation.ContentId, annotation.BookId, KoboConflictKinds.Annotation,
                Truncate(annotation.QuotedText, 80),
                DescribeAnnotation(stored), DescribeAnnotation(annotation),
                stored?.DateModified ?? "", annotation.DateModified, reason,
                DateTime.UtcNow.ToString("O"), Resolved: false));
        }

        return (decision, reason);
    }

    private static bool ValuesIdentiques(KoboAnnotation stored, KoboAnnotation incoming) =>
        stored.ContentId == incoming.ContentId
        && stored.Kind == incoming.Kind
        && stored.QuotedText == incoming.QuotedText
        && stored.Annotation == incoming.Annotation
        && stored.Color == incoming.Color
        && Math.Abs(stored.ChapterProgress - incoming.ChapterProgress) < 1e-9
        && stored.StartContainerPath == incoming.StartContainerPath
        && stored.StartOffset == incoming.StartOffset
        && stored.Hidden == incoming.Hidden;

    private static string DescribeAnnotation(KoboAnnotation? annotation) =>
        annotation is null ? "(aucune)" : $"« {Truncate(annotation.QuotedText, 60)} » (modifiée le {annotation.DateModified})";

    private static string Truncate(string value, int maximum) =>
        value.Length <= maximum ? value : value[..maximum] + "…";

    public IReadOnlyList<KoboAnnotation> GetAnnotations()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT bookmark_id, content_id, book_id, kind, quoted_text, annotation, color,
                   chapter_progress, start_container_path, start_offset, date_created, date_modified,
                   imported_at, hidden, volume_id
            FROM KoboAnnotations
            ORDER BY date_created DESC, bookmark_id;
            """;
        using var reader = command.ExecuteReader();
        var annotations = new List<KoboAnnotation>();
        while (reader.Read())
            annotations.Add(new KoboAnnotation(
                reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetInt32(6), reader.GetDouble(7),
                reader.GetString(8), reader.GetInt64(9), reader.GetString(10), reader.GetString(11),
                reader.GetString(12), reader.GetInt32(13), reader.GetString(14)));
        return annotations;
    }

    // ---- Mots du dictionnaire ----------------------------------------------------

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

    // ---- Conflits -----------------------------------------------------------------

    /// <summary>Enregistre un conflit détecté. Un conflit non résolu du même
    /// type sur le même contenu est mis à jour (plutôt que dupliqué) : une
    /// synchronisation répétée ne crée pas de bruit.</summary>
    public void RecordConflict(KoboSyncConflict conflict)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE KoboSyncConflicts
            SET book_id = $bookId, title = $title, local_value = $localValue, device_value = $deviceValue,
                local_date = $localDate, device_date = $deviceDate, reason = $reason, detected_at = $detectedAt
            WHERE content_id = $contentId AND kind = $kind AND resolved = 0;
            """;
        AddConflictParameters(command, conflict);
        if (command.ExecuteNonQuery() == 0)
        {
            command.CommandText = """
                INSERT INTO KoboSyncConflicts
                    (content_id, book_id, kind, title, local_value, device_value,
                     local_date, device_date, reason, detected_at, resolved)
                VALUES ($contentId, $bookId, $kind, $title, $localValue, $deviceValue,
                        $localDate, $deviceDate, $reason, $detectedAt, 0);
                """;
            command.Parameters.AddWithValue("$resolved", 0);
            command.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<KoboSyncConflict> GetUnresolvedConflicts()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, content_id, book_id, kind, title, local_value, device_value,
                   local_date, device_date, reason, detected_at, resolved
            FROM KoboSyncConflicts WHERE resolved = 0
            ORDER BY detected_at DESC, id;
            """;
        return ReadConflicts(command);
    }

    /// <summary>Marque comme résolus les conflits non résolus du type donné
    /// pour un contenu (appelé quand la valeur appareil plus récente fait
    /// foi). Rien n'est effacé : le conflit reste consultable (resolved = 1).
    /// La commande doit être neuve (aucun paramètre lié) : la réutilisation
    /// d'une commande précédemment exécutée transporterait ses paramètres.</summary>
    private static void ResolveConflicts(SqliteCommand command, string contentId, string kind)
    {
        command.CommandText = """
            UPDATE KoboSyncConflicts SET resolved = 1
            WHERE content_id = $contentId AND kind = $kind AND resolved = 0;
            """;
        command.Parameters.AddWithValue("$contentId", contentId);
        command.Parameters.AddWithValue("$kind", kind);
        command.ExecuteNonQuery();
    }

    private static void AddConflictParameters(SqliteCommand command, KoboSyncConflict conflict)
    {
        command.Parameters.AddWithValue("$contentId", conflict.ContentId);
        command.Parameters.AddWithValue("$bookId", conflict.BookId);
        command.Parameters.AddWithValue("$kind", conflict.Kind);
        command.Parameters.AddWithValue("$title", conflict.Title);
        command.Parameters.AddWithValue("$localValue", conflict.LocalValue);
        command.Parameters.AddWithValue("$deviceValue", conflict.DeviceValue);
        command.Parameters.AddWithValue("$localDate", conflict.LocalDate);
        command.Parameters.AddWithValue("$deviceDate", conflict.DeviceDate);
        command.Parameters.AddWithValue("$reason", conflict.Reason);
        command.Parameters.AddWithValue("$detectedAt", conflict.DetectedAt);
    }

    private static IReadOnlyList<KoboSyncConflict> ReadConflicts(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var conflicts = new List<KoboSyncConflict>();
        while (reader.Read())
            conflicts.Add(new KoboSyncConflict(
                reader.GetInt64(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                reader.GetString(8), reader.GetString(9), reader.GetString(10),
                reader.GetInt32(11) != 0));
        return conflicts;
    }

    // ---- Lien livre ↔ liseuse -------------------------------------------------------

    /// <summary>Met à jour le lien liseuse + état de synchronisation d'un
    /// ouvrage (colonnes Books, migration v7). L'appelant doit au préalable
    /// avoir vérifié qu'aucun identifiant Kobo différent n'est déjà connu
    /// (règle : l'identifiant Kobo connu est conservé).</summary>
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
}
