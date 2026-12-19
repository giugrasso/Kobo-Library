using KoboLibrary.Data;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Entrée d'historique d'une opération de synchronisation.</summary>
public sealed record KoboSyncHistoryEntry(
    long Id,
    string DeviceLabel,
    string Mode,
    string Status,
    string StartedAt,
    string FinishedAt,
    string Details);

/// <summary>
/// Historique local des opérations de synchronisation (table KoboSyncHistory,
/// migration v7) : diagnostic, import, sauvegarde — succès, avertissement ou
/// erreur, avec détails en français. Conservé dans la base de la
/// bibliothèque, jamais sur la liseuse.
/// </summary>
public sealed class KoboSyncHistoryService
{
    private readonly LibraryDatabase _database;

    public KoboSyncHistoryService(LibraryDatabase database) => _database = database;

    public void AddEntry(string deviceLabel, string mode, string status, string startedAt, string finishedAt, string details)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO KoboSyncHistory (device_label, mode, status, started_at, finished_at, details)
            VALUES ($deviceLabel, $mode, $status, $startedAt, $finishedAt, $details);
            """;
        command.Parameters.AddWithValue("$deviceLabel", deviceLabel);
        command.Parameters.AddWithValue("$mode", mode);
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$startedAt", startedAt);
        command.Parameters.AddWithValue("$finishedAt", finishedAt);
        command.Parameters.AddWithValue("$details", details);
        command.ExecuteNonQuery();
    }

    /// <summary>Opérations les plus récentes d'abord.</summary>
    public IReadOnlyList<KoboSyncHistoryEntry> GetRecent(int limit = 50)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, device_label, mode, status, started_at, finished_at, details
            FROM KoboSyncHistory
            ORDER BY id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);
        using var reader = command.ExecuteReader();
        var entries = new List<KoboSyncHistoryEntry>();
        while (reader.Read())
        {
            entries.Add(new KoboSyncHistoryEntry(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3),
                reader.GetString(4), reader.GetString(5), reader.GetString(6)));
        }
        return entries;
    }
}
