using System.IO;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Schéma d'une table Kobo : nom et colonnes telles qu'observées
/// (<c>PRAGMA table_info</c>) — jamais présumées.</summary>
public sealed record KoboTableSchema(string Name, IReadOnlyList<string> Columns);

/// <summary>Résultat d'inspection d'une KoboReader.sqlite réelle : versions,
/// mode journal, intégrité, tables et colonnes observées, fichiers WAL.</summary>
public sealed record KoboSchemaReport(
    int UserVersion,
    int? DbVersion,
    string JournalMode,
    bool IntegrityOk,
    string IntegrityMessage,
    IReadOnlyList<KoboTableSchema> Tables,
    IReadOnlyList<string> WalSidecarFiles)
{
    public bool HasTable(string table) =>
        Tables.Any(t => t.Name.Equals(table, StringComparison.OrdinalIgnoreCase));

    public bool HasColumn(string table, string column) =>
        ColumnsOf(table).Any(c => c.Equals(column, StringComparison.OrdinalIgnoreCase));

    public IReadOnlyList<string> ColumnsOf(string table) =>
        Tables.FirstOrDefault(t => t.Name.Equals(table, StringComparison.OrdinalIgnoreCase))?.Columns
        ?? [];
}

/// <summary>
/// Inspecte la base de la liseuse EN LECTURE SEULE : versions (PRAGMA
/// user_version + table DbVersion), mode journal, intégrité, tables via
/// sqlite_master et colonnes via PRAGMA table_info des tables connues.
/// N'écrit rien et ne crée rien.
/// </summary>
public sealed class KoboDatabaseInspector
{
    /// <summary>Tables dont le schéma est relevé (candidats connus du firmware
    /// Kobo ; leur absence est un fait à signaler, pas une erreur).</summary>
    private static readonly string[] TablesOfInterest =
    [
        "content", "content_keys", "content_settings", "Bookmark", "WordList",
        "DbVersion", "Shelf", "ShelfContent", "Activity", "user", "ratings",
    ];

    private readonly KoboConnectionManager _connections;

    public KoboDatabaseInspector(KoboConnectionManager connections) => _connections = connections;

    /// <summary>Ouvre, inspecte et referme (la connexion ne survit pas à
    /// l'appel). Lève <see cref="KoboDeviceDisconnectedException"/> si la
    /// liseuse a disparu.</summary>
    public KoboSchemaReport Inspect(KoboDeviceInfo device)
    {
        _connections.EnsureDevicePresent(device);
        // Sidecars réellement présents AVANT ouverture (une connexion SQLite
        // sur base WAL en crée tant qu'elle est ouverte, même sans écriture).
        var existingSidecars = ExistingSidecarFiles(device);
        // ReadWrite sans écriture : une connexion ReadOnly laisserait des
        // sidecars -wal/-shm sur une base WAL après fermeture. Aucune écriture
        // ici (PRAGMA et SELECT uniquement).
        using var connection = _connections.OpenForDiagnostics(device);
        return Inspect(connection, device, existingSidecars);
    }

    /// <summary>Inspection sur une connexion déjà ouverte (tests, réutilisation
    /// dans une même opération).</summary>
    public KoboSchemaReport Inspect(SqliteConnection connection, KoboDeviceInfo? device) =>
        Inspect(connection, device, device is null ? [] : ExistingSidecarFiles(device));

    private static IReadOnlyList<string> ExistingSidecarFiles(KoboDeviceInfo device) =>
        new[] { "-wal", "-shm" }
            .Select(s => device.DatabasePath + s)
            .Where(File.Exists)
            .ToList();

    private static KoboSchemaReport Inspect(
        SqliteConnection connection, KoboDeviceInfo? device, IReadOnlyList<string> walFiles)
    {
        var userVersion = ReadInt(connection, "PRAGMA user_version;") ?? 0;
        var journalMode = ReadString(connection, "PRAGMA journal_mode;") ?? "";
        var (integrityOk, integrityMessage) = KoboConnectionManager.CheckIntegrity(connection);

        var tables = new List<KoboTableSchema>();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' ORDER BY name;";
            using var reader = command.ExecuteReader();
            var names = new List<string>();
            while (reader.Read())
                names.Add(reader.GetString(0));

            foreach (var name in names.Where(n => TablesOfInterest
                         .Any(t => t.Equals(n, StringComparison.OrdinalIgnoreCase))))
            {
                tables.Add(new KoboTableSchema(name, ReadColumns(connection, name)));
            }
        }

        int? dbVersion = null;
        if (tables.Any(t => t.Name.Equals("DbVersion", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                dbVersion = ReadInt(connection, "SELECT version FROM DbVersion LIMIT 1;");
            }
            catch (SqliteException)
            {
                // Colonne « version » absente : la table existe mais pas dans
                // une forme connue — à signaler, pas à supposer.
            }
        }

        var walFilesList = device is null ? [] : walFiles;

        return new KoboSchemaReport(userVersion, dbVersion, journalMode, integrityOk,
            integrityMessage, tables, walFilesList);
    }

    private static IReadOnlyList<string> ReadColumns(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        // Nom de table entre guillemets doubles échappés : les noms Kobo mélangent
        // casse et underscores, jamais de guillemets dans les noms observés.
        command.CommandText = $"PRAGMA table_info(\"{table.Replace("\"", "")}\");";
        using var reader = command.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read())
            columns.Add(reader.GetString(1));
        return columns;
    }

    private static int? ReadInt(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var result = command.ExecuteScalar();
        return result is null or DBNull ? null : Convert.ToInt32(result);
    }

    private static string? ReadString(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar()?.ToString();
    }
}
