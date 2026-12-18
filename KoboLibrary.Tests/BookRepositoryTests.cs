using KoboLibrary.Data;
using KoboLibrary.Models;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

public class BookRepositoryTests : IDisposable
{
    private readonly string _tempDirectory =
        Path.Combine(Path.GetTempPath(), "kobolibrary-db-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempDirectory))
            Directory.Delete(_tempDirectory, recursive: true);
    }

    private string DatabasePath => Path.Combine(_tempDirectory, "library.db");

    private BookRepository CreateRepository() =>
        new(new LibraryDatabase(DatabasePath));

    private static Book CreateBook(string fileName, string title = "Titre") => new()
    {
        Title = title,
        Author = "Auteur Test",
        Series = "Série Test",
        VolumeNumber = "2",
        Identifier = "urn:uuid:test",
        Language = "fr",
        Publisher = "Éditeur Test",
        PublishedDate = "2024-05-01",
        Description = "Description de test",
        FilePath = Path.Combine("C:\\ biblio", fileName),
        CoverPath = "C:\\ biblio\\Covers\\livre.jpg"
    };

    [Fact]
    public void AddPuisGetAllRetourneLeLivreAvecTousLesChamps()
    {
        var repository = CreateRepository();
        var book = CreateBook("livre1.epub");

        var added = repository.Add(book);

        Assert.True(added.Id > 0);
        Assert.True(added.DateAdded != default);

        var loaded = Assert.Single(repository.GetAll());
        Assert.Equal(added.Id, loaded.Id);
        Assert.Equal("Titre", loaded.Title);
        Assert.Equal("Auteur Test", loaded.Author);
        Assert.Equal("Série Test", loaded.Series);
        Assert.Equal("2", loaded.VolumeNumber);
        Assert.Equal("urn:uuid:test", loaded.Identifier);
        Assert.Equal("fr", loaded.Language);
        Assert.Equal("Éditeur Test", loaded.Publisher);
        Assert.Equal("2024-05-01", loaded.PublishedDate);
        Assert.Equal("Description de test", loaded.Description);
        Assert.Equal(book.FilePath, loaded.FilePath);
        Assert.Equal(book.CoverPath, loaded.CoverPath);
    }

    [Fact]
    public void GetAllSurBaseFraicheRetourneUneListeVide()
    {
        var repository = CreateRepository();

        Assert.Empty(repository.GetAll());
    }

    [Fact]
    public void AddCheminDoublonLeveUneExceptionSqlite()
    {
        var repository = CreateRepository();
        repository.Add(CreateBook("doublon.epub"));

        Assert.Throws<SqliteException>(() => repository.Add(CreateBook("doublon.epub")));
    }

    [Fact]
    public void LesDonneesPersistentEntreDeuxOuverturesDeBase()
    {
        CreateRepository().Add(CreateBook("persiste.epub", "Livre persisté"));

        // Nouvelle instance sur le même fichier : les migrations sont idempotentes
        // et les données sont relues.
        var reopened = CreateRepository();
        var loaded = Assert.Single(reopened.GetAll());

        Assert.Equal("Livre persisté", loaded.Title);
    }

    [Fact]
    public void GetAllRetourneLesLivresDuPlusAncienAuPlusRecent()
    {
        var repository = CreateRepository();
        var premier = repository.Add(CreateBook("a.epub", "Premier"));
        var second = repository.Add(CreateBook("b.epub", "Second"));

        var ordre = repository.GetAll().Select(b => b.Id).ToList();

        Assert.Equal([premier.Id, second.Id], ordre);
    }

    [Fact]
    public void GetByFilePathRetourneLeLivreOuNull()
    {
        var repository = CreateRepository();
        var book = CreateBook("trouvable.epub");
        repository.Add(book);

        var found = repository.GetByFilePath(book.FilePath);
        Assert.NotNull(found);
        Assert.Equal(book.Id, found.Id);

        Assert.Null(repository.GetByFilePath(Path.Combine("C:\\ biblio", "absent.epub")));
    }

    [Fact]
    public void DeleteRetireLOuvrageDeLaBase()
    {
        var repository = CreateRepository();
        var garde = repository.Add(CreateBook("garde.epub", "Conservé"));
        var supprime = repository.Add(CreateBook("supprime.epub", "Supprimé"));

        var result = repository.Delete(supprime.Id);

        Assert.True(result);
        var restants = repository.GetAll();
        var livre = Assert.Single(restants);
        Assert.Equal(garde.Id, livre.Id);
        Assert.Null(repository.GetByFilePath(supprime.FilePath));
    }

    [Fact]
    public void DeleteIdentifiantInexistantRetourneFalse()
    {
        var repository = CreateRepository();

        Assert.False(repository.Delete(9999));
    }

    [Fact]
    public void LaBaseEstCreeEtMigreeALaVersion1()
    {
        var database = new LibraryDatabase(DatabasePath);
        using (var connection = database.CreateConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(1L, (long)command.ExecuteScalar()!);
        }

        Assert.True(File.Exists(DatabasePath));
    }
}