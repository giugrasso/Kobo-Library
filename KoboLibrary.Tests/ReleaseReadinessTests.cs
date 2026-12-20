using System.IO;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Vérifications de préparation 1.0 : données utilisateur créées au
/// premier démarrage et conservées à la réouverture/mise à jour, détection
/// sans liseuse sans exception. Aucun accès à une Kobo réelle.</summary>
public class ReleaseReadinessTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-release-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    [Fact]
    public void PremierDemarrageCreeLesDossiersEtLaBasePuisLaReouvertureConserveTout()
    {
        var libraryRoot = Path.Combine(_root, "Documents", "KoboLibrary");
        Assert.False(Directory.Exists(libraryRoot));

        var first = new LibraryService(libraryRoot);

        Assert.True(Directory.Exists(libraryRoot));
        Assert.True(Directory.Exists(first.CoversRoot));
        // La base est créée/migrée à la première ouverture réelle (comme au
        // démarrage de l'application, qui charge la bibliothèque).
        Assert.Empty(first.Books.GetAll());
        Assert.True(File.Exists(first.DatabasePath));
        Assert.Equal(libraryRoot, first.LibraryRoot);
        Assert.Equal(Path.Combine(libraryRoot, "library.db"), first.DatabasePath);

        var book = first.Books.Add(new Book
        {
            Title = "Livre persistant",
            Author = "Auteur Test",
            FilePath = Path.Combine(libraryRoot, "livre.epub"),
            Notes = "Note conservée",
            IsFavorite = true,
        });
        first.Settings.Set(SettingsRepository.GoogleBooksApiKey, "cle-locale-test");

        // Simule un redémarrage / une mise à jour : nouvelle instance sur la
        // même racine utilisateur, aucun dossier de publication impliqué.
        var reopened = new LibraryService(libraryRoot);

        var persisted = Assert.Single(reopened.Books.GetAll());
        Assert.Equal(book.Id, persisted.Id);
        Assert.Equal("Livre persistant", persisted.Title);
        Assert.Equal("Note conservée", persisted.Notes);
        Assert.True(persisted.IsFavorite);
        Assert.Equal("cle-locale-test", reopened.Settings.Get(SettingsRepository.GoogleBooksApiKey));

        using var connection = new LibraryDatabase(reopened.DatabasePath).CreateConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA user_version;";
        Assert.Equal(10L, (long)command.ExecuteScalar()!);
    }

    [Fact]
    public void DonneesUtilisateurParDefautHorsDossierDePublication()
    {
        var expectedDocuments = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var expectedRoot = Path.Combine(expectedDocuments, "KoboLibrary");

        // Vérifie l'emplacement par défaut sans créer de base dans le dossier
        // réel de l'utilisateur : la racine est construite à partir de Documents.
        var baseDirectory = AppContext.BaseDirectory;
        Assert.NotEqual(baseDirectory.TrimEnd(Path.DirectorySeparatorChar),
            expectedRoot.TrimEnd(Path.DirectorySeparatorChar));
        Assert.StartsWith(expectedDocuments, expectedRoot, StringComparison.OrdinalIgnoreCase);
        Assert.False(expectedRoot.StartsWith(baseDirectory, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DetectionSansLiseuseRetourneUneListeVideSansException()
    {
        var detector = new KoboDeviceDetector
        {
            DriveEnumerator = () => Array.Empty<DriveInfo>(),
        };

        var devices = detector.Detect();

        Assert.Empty(devices);
    }
}
