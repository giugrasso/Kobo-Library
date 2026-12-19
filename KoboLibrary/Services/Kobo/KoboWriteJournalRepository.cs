using KoboLibrary.Data;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Lot d'écriture sur la liseuse (table locale KoboWriteBatches) :
/// une ligne par opération, avec l'identifiant de synchronisation, l'appareil,
/// la version DbVersion observée, le statut et les résultats des contrôles
/// d'intégrité avant/après.</summary>
public sealed record KoboWriteBatch(
    string SyncId,
    string DeviceLabel,
    int DbVersion,
    string StartedAt,
    string FinishedAt,
    string Status,
    string Message,
    string IntegrityBefore,
    string IntegrityAfter);

/// <summary>Une entrée du journal d'écriture : une colonne modifiée dans
/// content, avec ses anciennes et nouvelles valeurs. C'est la base d'une
/// restauration CIBLÉE (jamais de restauration globale de la base).</summary>
public sealed record KoboWriteJournalEntry(
    long Id,
    string SyncId,
    string ContentId,
    string ColumnName,
    string OldValue,
    string NewValue,
    string WrittenAt,
    int DbVersion,
    string CheckResult);

/// <summary>Statuts de lot.</summary>
public static class KoboWriteBatchStatuses
{
    public const string Pending = "en-cours";
    public const string Success = "succes";
    public const string Failed = "echec";
    public const string RolledBack = "annule";
}

/// <summary>
/// Journalisation des écritures dans la base locale (tables KoboWriteBatches
/// et KoboWriteJournal, migration v9). Objectif : permettre une restauration
/// ciblée des champs modifiés par KoboLibrary (anciennes valeurs conservées
/// par colonne) et l'audit complet de chaque opération (contrôles, version
/// DbVersion, identifiant de synchronisation). Rien n'est jamais effacé :
/// le journal est consultable et conservé.
/// </summary>
public sealed class KoboWriteJournalRepository
{
    private readonly LibraryDatabase _database;

    public KoboWriteJournalRepository(LibraryDatabase database) => _database = database;

    /// <summary>Ouvre un lot (statut « en-cours »). L'identifiant de
    /// synchronisation est unique (GUID) et sert de clé au journal.
    /// Idempotent (<c>INSERT OR IGNORE</c> sur sync_id) : un échec survenu
    /// avant l'ouverture du lot (liseuse absente, base verrouillée) appelle
    /// cette méthode pour laisser une ligne d'audit, sans écraser un lot
    /// déjà ouvert.</summary>
    public void StartBatch(string syncId, string deviceLabel, int dbVersion)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO KoboWriteBatches
                (sync_id, device_label, db_version, started_at, finished_at, status,
                 message, integrity_before, integrity_after)
            VALUES ($syncId, $deviceLabel, $dbVersion, $startedAt, '', $status, '', '', '');
            """;
        command.Parameters.AddWithValue("$syncId", syncId);
        command.Parameters.AddWithValue("$deviceLabel", deviceLabel);
        command.Parameters.AddWithValue("$dbVersion", dbVersion);
        command.Parameters.AddWithValue("$startedAt", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$status", KoboWriteBatchStatuses.Pending);
        command.ExecuteNonQuery();
    }

    /// <summary>Clôture un lot : statut, message français, résultats des
    /// contrôles d'intégrité. Commande dédiée — jamais de réutilisation d'une
    /// commande précédemment exécutée (paramètres liés transportés).</summary>
    public void CompleteBatch(
        string syncId, string status, string message,
        string integrityBefore, string integrityAfter)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE KoboWriteBatches
            SET finished_at = $finishedAt, status = $status, message = $message,
                integrity_before = $integrityBefore, integrity_after = $integrityAfter
            WHERE sync_id = $syncId;
            """;
        command.Parameters.AddWithValue("$syncId", syncId);
        command.Parameters.AddWithValue("$finishedAt", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$status", status);
        command.Parameters.AddWithValue("$message", message);
        command.Parameters.AddWithValue("$integrityBefore", integrityBefore);
        command.Parameters.AddWithValue("$integrityAfter", integrityAfter);
        command.ExecuteNonQuery();
    }

    /// <summary>Enregistre une colonne modifiée (une entrée par colonne).
    /// Appelé APRÈS le COMMIT côté liseuse : le journal local garde la trace
    /// des écritures réellement effectuées (base d'une restauration ciblée).
    /// Commande dédiée — jamais de réutilisation d'une commande précédemment
    /// exécutée (paramètres liés transportés).</summary>
    public void AddEntry(
        string syncId, string contentId, string columnName,
        string oldValue, string newValue, int dbVersion, string checkResult)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO KoboWriteJournal
                (sync_id, content_id, column_name, old_value, new_value,
                 written_at, db_version, check_result)
            VALUES ($syncId, $contentId, $columnName, $oldValue, $newValue,
                    $writtenAt, $dbVersion, $checkResult);
            """;
        command.Parameters.AddWithValue("$syncId", syncId);
        command.Parameters.AddWithValue("$contentId", contentId);
        command.Parameters.AddWithValue("$columnName", columnName);
        command.Parameters.AddWithValue("$oldValue", oldValue);
        command.Parameters.AddWithValue("$newValue", newValue);
        command.Parameters.AddWithValue("$writtenAt", DateTime.UtcNow.ToString("O"));
        command.Parameters.AddWithValue("$dbVersion", dbVersion);
        command.Parameters.AddWithValue("$checkResult", checkResult);
        command.ExecuteNonQuery();
    }

    /// <summary>Entrées du journal pour un contenu, de la plus récente à la
    /// plus ancienne (base d'une restauration ciblée).</summary>
    public IReadOnlyList<KoboWriteJournalEntry> GetEntries(string contentId)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, sync_id, content_id, column_name, old_value, new_value,
                   written_at, db_version, check_result
            FROM KoboWriteJournal WHERE content_id = $contentId
            ORDER BY id DESC;
            """;
        command.Parameters.AddWithValue("$contentId", contentId);

        var entries = new List<KoboWriteJournalEntry>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new KoboWriteJournalEntry(
                reader.GetInt64(0), reader.GetString(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetInt32(7), reader.GetString(8)));
        }
        return entries;
    }

    /// <summary>Lots récents (audit), du plus récent au plus ancien.</summary>
    public IReadOnlyList<KoboWriteBatch> GetRecentBatches(int limit = 50)
    {
        using var connection = _database.CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sync_id, device_label, db_version, started_at, finished_at,
                   status, message, integrity_before, integrity_after
            FROM KoboWriteBatches ORDER BY started_at DESC LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$limit", limit);

        var batches = new List<KoboWriteBatch>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            batches.Add(new KoboWriteBatch(
                reader.GetString(0), reader.GetString(1), reader.GetInt32(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.GetString(6), reader.GetString(7), reader.GetString(8)));
        }
        return batches;
    }
}