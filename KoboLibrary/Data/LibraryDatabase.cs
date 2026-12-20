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

        if (version < 7)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Synchronisation Kobo (phase lecture seule) :
                // - état de synchronisation par ouvrage (colonnes Books) ;
                // - données de lecture importées de la liseuse (progression,
                //   signets/surlignages, mots du dictionnaire) — données
                //   utilisateur : jamais supprimées ni écrasées par une valeur
                //   plus ancienne ;
                // - historique des opérations de synchronisation.
                command.CommandText = """
                    ALTER TABLE Books ADD COLUMN kobo_content_id TEXT NOT NULL DEFAULT '';
                    ALTER TABLE Books ADD COLUMN kobo_sync_state TEXT NOT NULL DEFAULT 'none';
                    ALTER TABLE Books ADD COLUMN kobo_device_label TEXT NOT NULL DEFAULT '';
                    ALTER TABLE Books ADD COLUMN kobo_last_sync TEXT NOT NULL DEFAULT '';

                    CREATE TABLE IF NOT EXISTS KoboReadingState (
                        content_id TEXT PRIMARY KEY,
                        book_id INTEGER NOT NULL DEFAULT 0,
                        title TEXT NOT NULL DEFAULT '',
                        author TEXT NOT NULL DEFAULT '',
                        percent_read INTEGER NOT NULL DEFAULT 0,
                        read_status INTEGER NOT NULL DEFAULT 0,
                        date_last_read TEXT NOT NULL DEFAULT '',
                        time_spent_reading INTEGER NOT NULL DEFAULT 0,
                        last_time_started_reading TEXT NOT NULL DEFAULT '',
                        chapter_id TEXT NOT NULL DEFAULT '',
                        paragraph_offset INTEGER NOT NULL DEFAULT 0,
                        word_offset INTEGER NOT NULL DEFAULT 0,
                        device_updated_at TEXT NOT NULL DEFAULT '',
                        imported_at TEXT NOT NULL DEFAULT ''
                    );

                    CREATE TABLE IF NOT EXISTS KoboAnnotations (
                        bookmark_id TEXT PRIMARY KEY,
                        content_id TEXT NOT NULL DEFAULT '',
                        book_id INTEGER NOT NULL DEFAULT 0,
                        kind TEXT NOT NULL DEFAULT '',
                        quoted_text TEXT NOT NULL DEFAULT '',
                        annotation TEXT NOT NULL DEFAULT '',
                        color INTEGER NOT NULL DEFAULT 0,
                        chapter_progress REAL NOT NULL DEFAULT 0,
                        start_container_path TEXT NOT NULL DEFAULT '',
                        start_offset INTEGER NOT NULL DEFAULT 0,
                        date_created TEXT NOT NULL DEFAULT '',
                        date_modified TEXT NOT NULL DEFAULT '',
                        imported_at TEXT NOT NULL DEFAULT ''
                    );

                    CREATE TABLE IF NOT EXISTS KoboWords (
                        word TEXT NOT NULL,
                        content_id TEXT NOT NULL DEFAULT '',
                        dict_suffix TEXT NOT NULL DEFAULT '',
                        date_created TEXT NOT NULL DEFAULT '',
                        imported_at TEXT NOT NULL DEFAULT '',
                        PRIMARY KEY (word, content_id)
                    );

                    CREATE TABLE IF NOT EXISTS KoboSyncHistory (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        device_label TEXT NOT NULL DEFAULT '',
                        mode TEXT NOT NULL DEFAULT '',
                        status TEXT NOT NULL DEFAULT '',
                        started_at TEXT NOT NULL DEFAULT '',
                        finished_at TEXT NOT NULL DEFAULT '',
                        details TEXT NOT NULL DEFAULT ''
                    );
                    """;
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 7);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 8)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Renforcement après relecture technique de la phase d'écriture
                // (décembre 2026) :
                // - état de lecture : résolution locale/liseuse explicite
                //   (un conflit n'est jamais résolu silencieusement), provenance
                //   et première détection ;
                // - annotations : préservation de Hidden et VolumeID (table
                //   Bookmark de la liseuse) ;
                // - table des conflits détectés : présentés à l'utilisateur,
                //   jamais résolus automatiquement.
                command.CommandText = """
                    ALTER TABLE KoboReadingState ADD COLUMN sync_status TEXT NOT NULL DEFAULT 'synced';
                    ALTER TABLE KoboReadingState ADD COLUMN conflict_reason TEXT NOT NULL DEFAULT '';
                    ALTER TABLE KoboReadingState ADD COLUMN first_seen_at TEXT NOT NULL DEFAULT '';

                    ALTER TABLE KoboAnnotations ADD COLUMN hidden INTEGER NOT NULL DEFAULT 0;
                    ALTER TABLE KoboAnnotations ADD COLUMN volume_id TEXT NOT NULL DEFAULT '';

                    CREATE TABLE IF NOT EXISTS KoboSyncConflicts (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        content_id TEXT NOT NULL DEFAULT '',
                        book_id INTEGER NOT NULL DEFAULT 0,
                        kind TEXT NOT NULL DEFAULT '',
                        title TEXT NOT NULL DEFAULT '',
                        local_value TEXT NOT NULL DEFAULT '',
                        device_value TEXT NOT NULL DEFAULT '',
                        local_date TEXT NOT NULL DEFAULT '',
                        device_date TEXT NOT NULL DEFAULT '',
                        reason TEXT NOT NULL DEFAULT '',
                        detected_at TEXT NOT NULL DEFAULT '',
                        resolved INTEGER NOT NULL DEFAULT 0
                    );
                    """;
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 8);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 9)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Préparation de la phase d'écriture (lot A, décembre 2026) :
                // - journal des écritures dans content (une ligne par colonne
                //   modifiée : anciennes/nouvelles valeurs, date, version
                //   DbVersion, identifiant de synchronisation, résultat des
                //   contrôles) — permet une restauration CIBLÉE des champs
                //   modifiés par KoboLibrary, sans restaurer toute la base ;
                // - lots d'écriture (une ligne par opération : identifiant,
                //   appareil, contrôles d'intégrité avant/après, statut).
                command.CommandText = """
                    CREATE TABLE IF NOT EXISTS KoboWriteBatches (
                        sync_id TEXT PRIMARY KEY,
                        device_label TEXT NOT NULL DEFAULT '',
                        db_version INTEGER NOT NULL DEFAULT 0,
                        started_at TEXT NOT NULL DEFAULT '',
                        finished_at TEXT NOT NULL DEFAULT '',
                        status TEXT NOT NULL DEFAULT '',
                        message TEXT NOT NULL DEFAULT '',
                        integrity_before TEXT NOT NULL DEFAULT '',
                        integrity_after TEXT NOT NULL DEFAULT ''
                    );

                    CREATE TABLE IF NOT EXISTS KoboWriteJournal (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        sync_id TEXT NOT NULL DEFAULT '',
                        content_id TEXT NOT NULL DEFAULT '',
                        column_name TEXT NOT NULL DEFAULT '',
                        old_value TEXT NOT NULL DEFAULT '',
                        new_value TEXT NOT NULL DEFAULT '',
                        written_at TEXT NOT NULL DEFAULT '',
                        db_version INTEGER NOT NULL DEFAULT 0,
                        check_result TEXT NOT NULL DEFAULT ''
                    );

                    CREATE INDEX IF NOT EXISTS IX_KoboWriteJournal_Content
                        ON KoboWriteJournal(content_id);
                    """;
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 9);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        if (version < 10)
        {
            using var transaction = connection.BeginTransaction();
            try
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                // Favori utilisateur (marquage local, indépendant de la liseuse).
                command.CommandText = "ALTER TABLE Books ADD COLUMN is_favorite INTEGER NOT NULL DEFAULT 0;";
                command.ExecuteNonQuery();

                SetUserVersion(connection, transaction, 10);
                transaction.Commit();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }

        // Étapes futures : if (version < 11) { ... } avec incrémentation de user_version.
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