using System.IO;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Data;

/// <summary>
/// Base SQLite de la bibliothèque locale : ouverture, création et migrations
/// de schéma via <c>PRAGMA user_version</c>. Le fichier de base vit dans le
/// dossier de la bibliothèque (comme metadata.db dans Calibre).
/// </summary>
public sealed class LibraryDatabase
{
    public string DatabasePath { get; }

    public LibraryDatabase(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = databasePath;

        var directory = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
    }

    /// <summary>Ouvre une connexion et applique les migrations en attente.</summary>
    public SqliteConnection CreateConnection()
    {
        // Pooling=False : sans cela, Microsoft.Data.Sqlite conserve la connexion
        // ouverte après Dispose, ce qui verrouille library.db sur Windows
        // (fichier déplaçable/supprimmable uniquement quand l'application est fermée).
        var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        Migrate(connection);
        return connection;
    }

    private static void Migrate(SqliteConnection connection)
    {
        var version = ReadUserVersion(connection);

        if (version < 1)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = """
                        CREATE TABLE IF NOT EXISTS Books (
                            id INTEGER PRIMARY KEY AUTOINCREMENT,
                            file_path TEXT NOT NULL UNIQUE,
                            title TEXT NOT NULL DEFAULT '',
                            author TEXT NOT NULL DEFAULT '',
                            series TEXT NOT NULL DEFAULT '',
                            volume_number TEXT NOT NULL DEFAULT '',
                            identifier TEXT,
                            language TEXT,
                            publisher TEXT,
                            published_date TEXT,
                            description TEXT,
                            cover_path TEXT,
                            date_added TEXT NOT NULL,
                            date_modified TEXT NOT NULL
                        );
                        CREATE INDEX IF NOT EXISTS IX_Books_Title ON Books(title);
                        """;
                    command.ExecuteNonQuery();
                }

                SetUserVersion(connection, transaction, 1);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 2)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = "ALTER TABLE Books ADD COLUMN isbn TEXT;";
                    command.ExecuteNonQuery();
                }

                SetUserVersion(connection, transaction, 2);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 3)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using (var command = connection.CreateCommand())
                {
                    command.Transaction = transaction;
                    command.CommandText = """
                        CREATE TABLE IF NOT EXISTS Settings (
                            key TEXT PRIMARY KEY,
                            value TEXT NOT NULL
                        );
                        """;
                    command.ExecuteNonQuery();
                }

                SetUserVersion(connection, transaction, 3);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 4)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Empreinte SHA-256 du fichier EPUB : détecte les ré-importations
                // du même contenu (même nom de fichier ou non). Null pour les
                // livres importés avant cette migration (rempli paresseusement
                // au prochain import — voir LibraryService.ImportEpub).
                command.CommandText = "ALTER TABLE Books ADD COLUMN content_hash TEXT;";
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 4);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 5)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Notes personnelles de l'ouvrage (aperçu + fiche ouvrage).
                // NOT NULL DEFAULT '' : les ouvrages existants gardent une chaîne vide.
                command.CommandText = "ALTER TABLE Books ADD COLUMN notes TEXT NOT NULL DEFAULT '';";
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 5);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 6)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Badges d'enrichissement : vrai uniquement quand les métadonnées
                // ont été appliquées depuis un fournisseur (Google Books / Open
                // Library) ou que la couverture a été téléchargée depuis un
                // fournisseur. L'import brut d'un EPUB (métadonnées et
                // couverture lues dans le fichier) ne les active pas.
                command.CommandText = """
                    ALTER TABLE Books ADD COLUMN metadata_enriched INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE Books ADD COLUMN cover_enriched INTEGER NOT NULL DEFAULT 0;
                    """;
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 6);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        // Étapes futures : if (version < 7) { ... } avec incrémentation de user_version.
    }

    private static int ReadUserVersion(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        return (int)(long)command.ExecuteScalar()!;
    }

    private static void SetUserVersion(SqliteConnection connection, SqliteTransaction transaction, int version)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"PRAGMA user_version = {version};";
        command.ExecuteNonQuery();
    }
}