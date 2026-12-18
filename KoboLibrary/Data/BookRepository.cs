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
            INSERT INTO Books (file_path, title, author, series, volume_number, identifier,
                               language, publisher, published_date, description, cover_path,
                               date_added, date_modified)
            VALUES ($filePath, $title, $author, $series, $volumeNumber, $identifier,
                    $language, $publisher, $publishedDate, $description, $coverPath,
                    $dateAdded, $dateModified);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$filePath", book.FilePath);
        command.Parameters.AddWithValue("$title", book.Title);
        command.Parameters.AddWithValue("$author", book.Author);
        command.Parameters.AddWithValue("$series", book.Series);
        command.Parameters.AddWithValue("$volumeNumber", book.VolumeNumber);
        command.Parameters.AddWithValue("$identifier", (object?)book.Identifier ?? DBNull.Value);
        command.Parameters.AddWithValue("$language", (object?)book.Language ?? DBNull.Value);
        command.Parameters.AddWithValue("$publisher", (object?)book.Publisher ?? DBNull.Value);
        command.Parameters.AddWithValue("$publishedDate", (object?)book.PublishedDate ?? DBNull.Value);
        command.Parameters.AddWithValue("$description", (object?)book.Description ?? DBNull.Value);
        command.Parameters.AddWithValue("$coverPath", (object?)book.CoverPath ?? DBNull.Value);
        command.Parameters.AddWithValue("$dateAdded", now);
        command.Parameters.AddWithValue("$dateModified", now);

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
            SELECT id, file_path, title, author, series, volume_number, identifier,
                   language, publisher, published_date, description, cover_path, date_added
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
            SELECT id, file_path, title, author, series, volume_number, identifier,
                   language, publisher, published_date, description, cover_path, date_added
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
        Identifier = reader.IsDBNull(6) ? null : reader.GetString(6),
        Language = reader.IsDBNull(7) ? null : reader.GetString(7),
        Publisher = reader.IsDBNull(8) ? null : reader.GetString(8),
        PublishedDate = reader.IsDBNull(9) ? null : reader.GetString(9),
        Description = reader.IsDBNull(10) ? null : reader.GetString(10),
        CoverPath = reader.IsDBNull(11) ? "" : reader.GetString(11),
        DateAdded = DateTime.Parse(reader.GetString(12), null, System.Globalization.DateTimeStyles.RoundtripKind)
    };
}