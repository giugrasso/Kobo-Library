using KoboLibrary.Models;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Data;

/// <summary>
/// Dépôt des ouvrages dans la base SQLite de la bibliothèque.
/// Chaque opération ouvre sa propre connexion (court séjour), le fichier
/// étant partagé entre l'UI et les imports en arrière-plan.
/// </summary>
public sealed class BookRepository
{
    private readonly LibraryDatabase _database;

    public BookRepository(LibraryDatabase database)
    {
        _database = database;
    }

    /// <summary>Ajoute un ouvrage et horodate sa création. Retourne le livre avec son identifiant.</summary>
    public Book Add(Book book)
    {
        ArgumentNullException.ThrowIfNull(book);

        var now = DateTime.UtcNow.ToString("O");
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Books (file_path, title, author, series, volume_number, isbn, identifier,
                               language, publisher, published_date, description, cover_path,
                               content_hash, date_added, date_modified, notes,
                               metadata_enriched, cover_enriched,
                               kobo_content_id, kobo_sync_state, kobo_device_label, kobo_last_sync,
                               is_favorite)
            VALUES ($filePath, $title, $author, $series, $volumeNumber, $isbn, $identifier,
                    $language, $publisher, $publishedDate, $description, $coverPath,
                    $contentHash, $dateAdded, $dateModified, $notes,
                    $metadataEnriched, $coverEnriched,
                    $koboContentId, $koboSyncState, $koboDeviceLabel, $koboLastSync,
                    $isFavorite);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$filePath", book.FilePath);
        command.Parameters.AddWithValue("$title", book.Title);
        command.Parameters.AddWithValue("$author", book.Author);
        command.Parameters.AddWithValue("$series", book.Series);
        command.Parameters.AddWithValue("$volumeNumber", book.VolumeNumber);
        command.Parameters.AddWithValue("$isbn", (object?)book.Isbn ?? DBNull.Value);
        command.Parameters.AddWithValue("$identifier", (object?)book.Identifier ?? DBNull.Value);
        command.Parameters.AddWithValue("$language", (object?)book.Language ?? DBNull.Value);
        command.Parameters.AddWithValue("$publisher", (object?)book.Publisher ?? DBNull.Value);
        command.Parameters.AddWithValue("$publishedDate", (object?)book.PublishedDate ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", (object?)book.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$coverPath", (object?)book.CoverPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$contentHash", (object?)book.ContentHash ?? DBNull.Value);
        command.Parameters.AddWithValue("$dateAdded", now);
        command.Parameters.AddWithValue("$dateModified", now);
        command.Parameters.AddWithValue("$notes", book.Notes);
        command.Parameters.AddWithValue("$metadataEnriched", book.MetadataEnriched ? 1 : 0);
        command.Parameters.AddWithValue("$coverEnriched", book.CoverEnriched ? 1 : 0);
        command.Parameters.AddWithValue("$koboContentId", book.KoboContentId);
        command.Parameters.AddWithValue("$koboSyncState", book.KoboSyncState);
        command.Parameters.AddWithValue("$koboDeviceLabel", book.KoboDeviceLabel);
        command.Parameters.AddWithValue("$koboLastSync", book.KoboLastSync);
        command.Parameters.AddWithValue("$isFavorite", book.IsFavorite ? 1 : 0);

        book.Id = (long)command.ExecuteScalar()!;
        book.DateAdded = DateTime.Parse(now, null, System.Globalization.DateTimeStyles.RoundtripKind);
        return book;
    }

    /// <summary>Tous les ouvrages, du plus ancien au plus récent (ordre d'import).</summary>
    public IReadOnlyList<Book> GetAll()
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, file_path, title, author, series, volume_number, isbn, identifier,
                   language, publisher, published_date, description, cover_path, content_hash, date_added, notes,
                   metadata_enriched, cover_enriched,
                   kobo_content_id, kobo_sync_state, kobo_device_label, kobo_last_sync,
                   is_favorite
            FROM Books
            ORDER BY date_added, id;
            """;

        var books = new List<Book>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
            books.Add(ReadBook(reader));
        return books;
    }

    public Book? GetByFilePath(string filePath)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, file_path, title, author, series, volume_number, isbn, identifier,
                   language, publisher, published_date, description, cover_path, content_hash, date_added, notes,
                   metadata_enriched, cover_enriched,
                   kobo_content_id, kobo_sync_state, kobo_device_label, kobo_last_sync,
                   is_favorite
            FROM Books
            WHERE file_path = $filePath;
            """;
        command.Parameters.AddWithValue("$filePath", filePath);

        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadBook(reader) : null;
    }

    /// <summary>
    /// Supprime l'enregistrement d'un ouvrage de la base. Ne touche pas aux
    /// fichiers EPUB/couvertures sur le disque (règle « pas de perte de données »).
    /// Retourne false si aucun ouvrage ne portait cet identifiant.
    /// </summary>
    public bool Delete(long id)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Books WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
    }

    private static Book ReadBook(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        FilePath = reader.GetString(1),
        Title = reader.GetString(2),
        Author = reader.GetString(3),
        Series = reader.GetString(4),
        VolumeNumber = reader.GetString(5),
        Isbn = reader.IsDBNull(6) ? null : reader.GetString(6),
        Identifier = reader.IsDBNull(7) ? null : reader.GetString(7),
        Language = reader.IsDBNull(8) ? null : reader.GetString(8),
        Publisher = reader.IsDBNull(9) ? null : reader.GetString(9),
        PublishedDate = reader.IsDBNull(10) ? null : reader.GetString(10),
        Description = reader.IsDBNull(11) ? null : reader.GetString(11),
        CoverPath = reader.IsDBNull(12) ? "" : reader.GetString(12),
        ContentHash = reader.IsDBNull(13) ? null : reader.GetString(13),
        DateAdded = DateTime.Parse(reader.GetString(14), null, System.Globalization.DateTimeStyles.RoundtripKind),
        Notes = reader.GetString(15),
        MetadataEnriched = reader.GetInt64(16) != 0,
        CoverEnriched = reader.GetInt64(17) != 0,
        KoboContentId = reader.GetString(18),
        KoboSyncState = reader.GetString(19),
        KoboDeviceLabel = reader.GetString(20),
        KoboLastSync = reader.GetString(21),
        IsFavorite = reader.GetInt64(22) != 0
    };

    /// <summary>
    /// Renseigne l'empreinte SHA-256 d'un ouvrage (migration paresseuse des
    /// livres importés avant la v4, qui n'avaient pas d'empreinte). Retourne
    /// false si l'ouvrage n'existe plus en base.
    /// </summary>
    public bool SetContentHash(long id, string contentHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);

        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE Books SET content_hash = $contentHash WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$contentHash", contentHash);
        return command.ExecuteNonQuery() > 0;
    }

    /// <summary>
    /// Met à jour les champs éditables de la fiche ouvrage, y compris le chemin
    /// de la couverture (une couverture fournisseur téléchargée depuis la fiche
    /// doit survivre au redémarrage). Le chemin du fichier EPUB, lui, ne change
    /// jamais ici. Retourne false si l'ouvrage n'existe plus en base.
    /// </summary>
    public bool Update(Book book)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (book.Id <= 0)
            throw new InvalidOperationException("Identifiant de livre invalide pour la mise à jour.");

        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE Books
            SET title = $title, author = $author, series = $series, volume_number = $volumeNumber,
                isbn = $isbn, identifier = $identifier, language = $language, publisher = $publisher,
                published_date = $publishedDate, description = $description, cover_path = $coverPath,
                notes = $notes, metadata_enriched = $metadataEnriched, cover_enriched = $coverEnriched,
                kobo_content_id = $koboContentId, kobo_sync_state = $koboSyncState,
                kobo_device_label = $koboDeviceLabel, kobo_last_sync = $koboLastSync,
                is_favorite = $isFavorite,
                date_modified = $dateModified
            WHERE id = $id;
            """;
        command.Parameters.AddWithValue("$id", book.Id);
        command.Parameters.AddWithValue("$title", book.Title);
        command.Parameters.AddWithValue("$author", book.Author);
        command.Parameters.AddWithValue("$series", book.Series);
        command.Parameters.AddWithValue("$volumeNumber", book.VolumeNumber);
        command.Parameters.AddWithValue("$isbn", (object?)book.Isbn ?? DBNull.Value);
        command.Parameters.AddWithValue("$identifier", (object?)book.Identifier ?? DBNull.Value);
        command.Parameters.AddWithValue("$language", (object?)book.Language ?? DBNull.Value);
        command.Parameters.AddWithValue("$publisher", (object?)book.Publisher ?? DBNull.Value);
        command.Parameters.AddWithValue("$publishedDate", (object?)book.PublishedDate ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", (object?)book.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$coverPath", (object?)book.CoverPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$notes", book.Notes);
        command.Parameters.AddWithValue("$metadataEnriched", book.MetadataEnriched ? 1 : 0);
        command.Parameters.AddWithValue("$coverEnriched", book.CoverEnriched ? 1 : 0);
        command.Parameters.AddWithValue("$koboContentId", book.KoboContentId);
        command.Parameters.AddWithValue("$koboSyncState", book.KoboSyncState);
        command.Parameters.AddWithValue("$koboDeviceLabel", book.KoboDeviceLabel);
        command.Parameters.AddWithValue("$koboLastSync", book.KoboLastSync);
        command.Parameters.AddWithValue("$isFavorite", book.IsFavorite ? 1 : 0);
        command.Parameters.AddWithValue("$dateModified", DateTime.UtcNow.ToString("O"));

        return command.ExecuteNonQuery() > 0;
    }
}