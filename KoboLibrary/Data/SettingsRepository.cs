using Microsoft.Data.Sqlite;

namespace KoboLibrary.Data;

/// <summary>
/// Paramètres de l'application sous forme clé/valeur (table Settings,
/// migration v3 de la base SQLite). Comme <see cref="BookRepository"/>,
/// chaque opération ouvre sa propre connexion (court séjour).
/// </summary>
public sealed class SettingsRepository
{
    /// <summary>Clé du paramètre « clé API Google Books » (fenêtre Paramètres).</summary>
    public const string GoogleBooksApiKey = "google_books_api_key";

    /// <summary>Clé du paramètre « dossier surveillé » : tout nouveau fichier EPUB
    /// qui y apparaît est importé automatiquement (import de dossier).</summary>
    public const string WatchFolder = "watch_folder";

    /// <summary>Drapeau persistant : une synchronisation Kobo a modifié des
    /// fichiers/EPUB ; après l'import Nickel (débrancher, attendre, rebrancher),
    /// une seconde synchronisation « base uniquement » est nécessaire pour
    /// réappliquer les séries (SeriesID etc.) que Nickel réinitialise.</summary>
    public const string KoboSyncSecondPassPending = "kobo_sync_second_pass_pending";

    private readonly LibraryDatabase _database;

    public SettingsRepository(LibraryDatabase database)
    {
        _database = database;
    }

    /// <summary>Valeur du paramètre, ou null s'il n'est pas défini.</summary>
    public string? Get(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT value FROM Settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as string;
    }

    /// <summary>Enregistre un paramètre, en remplaçant la valeur existante.</summary>
    public void Set(string key, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(value);

        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO Settings (key, value) VALUES ($key, $value)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$key", key);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
    }

    /// <summary>Supprime un paramètre. Retourne true si une valeur était présente.</summary>
    public bool Delete(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Settings WHERE key = $key;";
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteNonQuery() > 0;
    }
}