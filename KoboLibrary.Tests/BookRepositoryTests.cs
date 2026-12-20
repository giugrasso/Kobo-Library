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
        Isbn = "9782075123456",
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
        Assert.Equal("9782075123456", loaded.Isbn);
        Assert.Equal("urn:uuid:test", loaded.Identifier);
        Assert.Equal("fr", loaded.Language);
        Assert.Equal("Éditeur Test", loaded.Publisher);
        Assert.Equal("2024-05-01", loaded.PublishedDate);
        Assert.Equal("Description de test", loaded.Description);
        Assert.Equal(book.FilePath, loaded.FilePath);
        Assert.Equal(book.CoverPath, loaded.CoverPath);
        Assert.Equal("", loaded.Notes); // colonne notes (migration v5) : vide par défaut
    }

    [Fact]
    public void NotesPersisteesEtMisesAJour()
    {
        var repository = CreateRepository();
        var book = CreateBook("notes.epub");
        book.Notes = "À relire — chapitre 12.";
        repository.Add(book);

        var loaded = Assert.Single(repository.GetAll());
        Assert.Equal("À relire — chapitre 12.", loaded.Notes);

        loaded.Notes = "Notes corrigées.";
        Assert.True(repository.Update(loaded));

        var reload = Assert.Single(repository.GetAll());
        Assert.Equal("Notes corrigées.", reload.Notes);
    }

    [Fact]
    public void MiseAJourPersisteLeCheminDeCouverture()
    {
        // Non-régression : la couverture téléchargée depuis un fournisseur est
        // écrite en mémoire (BookDetailWindow.ApplyMatchAsync) puis enregistrée
        // par Update — le chemin doit survivre au redémarrage de l'application.
        var repository = CreateRepository();
        var book = CreateBook("couverture.epub");
        book.CoverPath = "";
        repository.Add(book);

        var loaded = Assert.Single(repository.GetAll());
        Assert.Equal("", loaded.CoverPath);

        loaded.CoverPath = @"C:\Bibliothèque\Covers\nouvelle-couverture.jpg";
        Assert.True(repository.Update(loaded));

        var reload = Assert.Single(repository.GetAll());
        Assert.Equal(@"C:\Bibliothèque\Covers\nouvelle-couverture.jpg", reload.CoverPath);
    }

    [Fact]
    public void DrapeauxEnrichissementDefautFauxPuisPersistes()
    {
        var repository = CreateRepository();

        // Un import brut (EpubImportService) ne renseigne pas les drapeaux :
        // les badges « Métadonnées/Vignette importées » restent éteints.
        var livre = CreateBook("brut.epub");
        repository.Add(livre);
        var charge = Assert.Single(repository.GetAll());
        Assert.False(charge.MetadataEnriched);
        Assert.False(charge.CoverEnriched);

        // Enrichi depuis un fournisseur puis enregistré : les drapeaux persistent.
        charge.MetadataEnriched = true;
        charge.CoverEnriched = true;
        Assert.True(repository.Update(charge));

        var reload = Assert.Single(repository.GetAll());
        Assert.True(reload.MetadataEnriched);
        Assert.True(reload.CoverEnriched);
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
    public void UpdateEnregistreLesModificationsDeLaFiche()
    {
        var repository = CreateRepository();
        var book = repository.Add(CreateBook("fiche.epub"));

        book.Title = "Nouveau titre corrigé";
        book.Series = "Série corrigée";
        book.Isbn = "9782266123456";
        book.Publisher = null;

        var result = repository.Update(book);

        Assert.True(result);
        var loaded = Assert.Single(repository.GetAll());
        Assert.Equal("Nouveau titre corrigé", loaded.Title);
        Assert.Equal("Série corrigée", loaded.Series);
        Assert.Equal("9782266123456", loaded.Isbn);
        Assert.Null(loaded.Publisher);
        // Le chemin du fichier n'est pas modifiable via la fiche.
        Assert.Equal(book.FilePath, loaded.FilePath);
    }

    [Fact]
    public void UpdateIdentifiantInvalideLeveInvalidOperationException()
    {
        var repository = CreateRepository();
        var book = CreateBook("sans-id.epub");
        book.Id = 0;

        Assert.Throws<InvalidOperationException>(() => repository.Update(book));
    }

    [Fact]
    public void MigrationDuneBaseVersion1AjouteLaColonneIsbn()
    {
        // Simule une bibliothèque créée avant la migration v2.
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
                    date_modified TEXT NOT NULL
                );
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        var repository = CreateRepository(); // ouvre et migre la base

        using (var connection = new LibraryDatabase(DatabasePath).CreateConnection())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(10L, (long)command.ExecuteScalar()!);

            command.CommandText = "PRAGMA table_info(Books);";
            var colonnes = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                colonnes.Add(reader.GetString(1));
            Assert.Contains("isbn", colonnes);
            Assert.Contains("content_hash", colonnes);
            Assert.Contains("notes", colonnes);
            Assert.Contains("metadata_enriched", colonnes);
            Assert.Contains("cover_enriched", colonnes);
            Assert.Contains("kobo_content_id", colonnes);
            Assert.Contains("kobo_sync_state", colonnes);
            Assert.Contains("is_favorite", colonnes);
        }

        // La base migrée reste utilisable par le dépôt.
        repository.Add(CreateBook("apres-migration.epub"));
        Assert.Single(repository.GetAll());
    }

    [Fact]
    public void LaBaseEstCreeEtMigreeALaDerniereVersion()
    {
        var database = new LibraryDatabase(DatabasePath);
        using (var connection = database.CreateConnection())
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            Assert.Equal(10L, (long)command.ExecuteScalar()!);

            // Migration v7 : tables Kobo créées ; v8 : table des conflits +
            // colonnes de résolution (sync_status, conflict_reason, first_seen_at,
            // hidden, volume_id) ; v9 : journal des écritures lot A (lots et
            // entrées par colonne modifiée) ; v10 : colonne is_favorite.
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name IN " +
                "('KoboReadingState', 'KoboAnnotations', 'KoboWords', 'KoboSyncHistory', 'KoboSyncConflicts', " +
                "'KoboWriteBatches', 'KoboWriteJournal') ORDER BY name;";
            List<string> tables;
            using (var reader = command.ExecuteReader())
            {
                tables = [];
                while (reader.Read())
                    tables.Add(reader.GetString(0));
            }
            Assert.Equal(
                ["KoboAnnotations", "KoboReadingState", "KoboSyncConflicts", "KoboSyncHistory",
                 "KoboWords", "KoboWriteBatches", "KoboWriteJournal"],
                tables);

            command.CommandText = "PRAGMA table_info(KoboReadingState);";
            var etatColonnes = new List<string>();
            using (var colonnesReader = command.ExecuteReader())
                while (colonnesReader.Read())
                    etatColonnes.Add(colonnesReader.GetString(1));
            Assert.Contains("sync_status", etatColonnes);
            Assert.Contains("conflict_reason", etatColonnes);
            Assert.Contains("first_seen_at", etatColonnes);

            command.CommandText = "PRAGMA table_info(KoboAnnotations);";
            var annotationColonnes = new List<string>();
            using (var colonnesReader = command.ExecuteReader())
                while (colonnesReader.Read())
                    annotationColonnes.Add(colonnesReader.GetString(1));
            Assert.Contains("hidden", annotationColonnes);
            Assert.Contains("volume_id", annotationColonnes);
        }

        Assert.True(File.Exists(DatabasePath));
    }

    [Fact]
    public void ContentHashPersisteEtRelu()
    {
        var repository = CreateRepository();
        var book = CreateBook("empreinte.epub");
        book.ContentHash = "a1b2c3d4";

        repository.Add(book);

        var loaded = Assert.Single(repository.GetAll());
        Assert.Equal("a1b2c3d4", loaded.ContentHash);

        // Un livre sans empreinte (importé avant la migration v4) relit null.
        var sansEmpreinte = CreateBook("sans-empreinte.epub");
        repository.Add(sansEmpreinte);
        var reload = Assert.Single(repository.GetAll(), b => b.Id == sansEmpreinte.Id);
        Assert.Null(reload.ContentHash);
    }

    [Fact]
    public void SetContentHashRenseigneLempreinteDUnLivreExistant()
    {
        var repository = CreateRepository();
        var book = repository.Add(CreateBook("a-completer.epub"));

        Assert.True(repository.SetContentHash(book.Id, "ffee00"));

        var loaded = Assert.Single(repository.GetAll());
        Assert.Equal("ffee00", loaded.ContentHash);
        Assert.False(repository.SetContentHash(9999, "ffee00"));
    }

    [Fact]
    public void FavoriPersisteEtSeMetAJour()
    {
        var repository = CreateRepository();
        var book = CreateBook("favori.epub");
        book.IsFavorite = true;

        repository.Add(book);

        var loaded = Assert.Single(repository.GetAll());
        Assert.True(loaded.IsFavorite);
        Assert.True(repository.GetByFilePath(loaded.FilePath)!.IsFavorite);

        loaded.IsFavorite = false;
        Assert.True(repository.Update(loaded));
        Assert.False(Assert.Single(repository.GetAll()).IsFavorite);
    }
}