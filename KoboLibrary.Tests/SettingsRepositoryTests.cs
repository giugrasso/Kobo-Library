using KoboLibrary.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

public class SettingsRepositoryTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "kobolibrary-settings-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private string DatabasePath => Path.Combine(_tempDirectory, "library.db");

    private SettingsRepository CreateRepository() =>
        new(new LibraryDatabase(DatabasePath));

    [Fact]
    public void GetSurCleJamaisEnregistreeRetourneNull()
    {
        var repository = CreateRepository();

        Assert.Null(repository.Get(SettingsRepository.GoogleBooksApiKey));
    }

    [Fact]
    public void SetPuisGetRetourneLaValeur()
    {
        var repository = CreateRepository();

        repository.Set(SettingsRepository.GoogleBooksApiKey, "AIzaSyTest123");

        Assert.Equal("AIzaSyTest123", repository.Get(SettingsRepository.GoogleBooksApiKey));
    }

    [Fact]
    public void SetDeuxFoisRemplaceLaValeurExistante()
    {
        var repository = CreateRepository();
        repository.Set(SettingsRepository.GoogleBooksApiKey, "premiere-cle");

        repository.Set(SettingsRepository.GoogleBooksApiKey, "deuxieme-cle");

        Assert.Equal("deuxieme-cle", repository.Get(SettingsRepository.GoogleBooksApiKey));
    }

    [Fact]
    public void LesParametresPersistentEntreDeuxOuverturesDeBase()
    {
        CreateRepository().Set("mon-reglage", "valeur");

        // Nouvelle instance sur le même fichier : migrations idempotentes, valeur relue.
        var reopened = CreateRepository();

        Assert.Equal("valeur", reopened.Get("mon-reglage"));
    }

    [Fact]
    public void DeleteRetireLeParametreEtSignaleSonAbsence()
    {
        var repository = CreateRepository();
        repository.Set(SettingsRepository.GoogleBooksApiKey, "a-effacer");

        Assert.True(repository.Delete(SettingsRepository.GoogleBooksApiKey));
        Assert.Null(repository.Get(SettingsRepository.GoogleBooksApiKey));

        // Supprimer une clé absente ne lève pas et retourne false.
        Assert.False(repository.Delete(SettingsRepository.GoogleBooksApiKey));
    }

    [Fact]
    public void MigrationDuneBaseVersion2AjouteLaTableSettings()
    {
        // Simule une bibliothèque créée avant la migration v3 (Books + isbn, user_version = 2).
        Directory.CreateDirectory(_tempDirectory);
        using (var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE Books (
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
                    date_modified TEXT NOT NULL,
                    isbn TEXT
                );
                PRAGMA user_version = 2;
                """;
            command.ExecuteNonQuery();
        }

        var repository = CreateRepository(); // ouvre et migre la base
        repository.Set(SettingsRepository.GoogleBooksApiKey, "cle-apres-migration");

        using (var connection = new LibraryDatabase(DatabasePath).CreateConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(10L, (long)command.ExecuteScalar()!);
        }

        // La table Books existante est intacte après la migration.
        var books = new BookRepository(new LibraryDatabase(DatabasePath));
        Assert.Empty(books.GetAll());
        Assert.Equal("cle-apres-migration", repository.Get(SettingsRepository.GoogleBooksApiKey));
    }
}