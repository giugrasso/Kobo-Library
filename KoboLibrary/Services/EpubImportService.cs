using System.IO;
using KoboLibrary.Models;
using KoboLibrary.Services.Epub;

namespace KoboLibrary.Services;

/// <summary>
/// Pipeline d'import des EPUB : copie dans la bibliothèque, lecture des
/// métadonnées, extraction de la couverture et persistance SQLite.
/// Réutilisé par la fenêtre principale (import de fichiers / de dossier) et
/// par <see cref="EpubFolderWatcher"/> (import automatique). Les importations
/// sont sérialisées par un sémaphore : la détection de doublons (empreinte
/// SHA-256) ne doit jamais être concurrencée.
/// </summary>
public sealed class EpubImportService
{
    private readonly LibraryService _library;
    private readonly EpubService _epub;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public EpubImportService(LibraryService library, EpubService? epubService = null)
    {
        ArgumentNullException.ThrowIfNull(library);
        _library = library;
        _epub = epubService ?? new EpubService();
    }

    /// <summary>Bilan d'une session d'import : ouvrages importés, fichiers en
    /// échec (message français nommant le fichier) et doublons ignorés.</summary>
    public sealed record ImportReport(List<Book> Books, List<string> Failures, List<string> Ignored);

    /// <summary>Les EPUB du dossier au premier niveau (sous-dossiers ignorés),
    /// triés par nom pour un import déterministe.</summary>
    public static IReadOnlyList<string> ListEpubFiles(string folderPath)
    {
        if (!Directory.Exists(folderPath))
            throw new DirectoryNotFoundException($"Dossier introuvable : {folderPath}");

        return Directory.EnumerateFiles(folderPath, "*.epub", SearchOption.TopDirectoryOnly)
            .OrderBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Importe une liste de fichiers hors thread UI (import de fichier
    /// ou de dossier). Sérialisé avec les imports automatiques du watcher.</summary>
    public async Task<ImportReport> ImportFilesAsync(IReadOnlyList<string> sourcePaths)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return ImportFiles(sourcePaths);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Importe une liste de fichiers. Chaque fichier est classé :
    /// importé, ignoré (doublon) ou en échec — un échec n'interrompt pas les
    /// suivants.</summary>
    public ImportReport ImportFiles(IReadOnlyList<string> sourcePaths)
    {
        var books = new List<Book>();
        var failures = new List<string>();
        var ignored = new List<string>();

        foreach (var file in sourcePaths)
        {
            try
            {
                books.Add(ImportOne(file));
            }
            catch (DuplicateBookException)
            {
                ignored.Add(Path.GetFileName(file));
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(file)} : {ex.Message}");
            }
        }

        return new ImportReport(books, failures, ignored);
    }

    /// <summary>Importe un EPUB : copie, métadonnées, couverture, persistance.
    /// Lève <see cref="DuplicateBookException"/> si le contenu est déjà dans la
    /// bibliothèque. Si la lecture des métadonnées échoue, la copie viennent
    /// d'être faite est retirée (pas de fichier orphelin dans la bibliothèque).</summary>
    public Book ImportOne(string sourcePath)
    {
        var imported = _library.ImportEpub(sourcePath);

        EpubMetadata metadata;
        try
        {
            metadata = _epub.ReadMetadata(imported.Path);
        }
        catch
        {
            TryDeleteCopiedFile(imported.Path);
            throw;
        }

        var coverPath = _library.SaveCover(imported.Path, metadata.CoverImage, metadata.CoverMimeType);

        var book = new Book
        {
            Title = string.IsNullOrWhiteSpace(metadata.Title)
                ? Path.GetFileNameWithoutExtension(imported.Path)
                : metadata.Title!,
            Author = metadata.Authors.Count > 0
                ? string.Join(", ", metadata.Authors)
                : Book.PlaceholderAuthor,
            Series = metadata.Series ?? "",
            VolumeNumber = metadata.VolumeNumber ?? "",
            Isbn = metadata.Isbn,
            Identifier = metadata.Identifier,
            Language = metadata.Language,
            Publisher = metadata.Publisher,
            PublishedDate = metadata.PublishedDate,
            Description = metadata.Description,
            FilePath = imported.Path,
            CoverPath = coverPath ?? "",
            ContentHash = imported.ContentHash // détection des ré-importations
        };

        _library.Books.Add(book); // persistance SQLite
        return book;
    }

    /// <summary>Retire une copie orpheline (fichier que l'import vient de créer
    /// mais dont la lecture des métadonnées a échoué). Jamais un fichier
    /// d'origine : seule la copie dans la bibliothèque est concernée.</summary>
    private static void TryDeleteCopiedFile(string copiedPath)
    {
        try
        {
            File.Delete(copiedPath);
        }
        catch (IOException)
        {
            // Fichier verrouillé : la copie reste sur le disque, sans gravité.
        }
    }
}