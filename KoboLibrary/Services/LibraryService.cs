using System.IO;
using KoboLibrary.Data;

namespace KoboLibrary.Services;

public sealed class LibraryService
{
    public string LibraryRoot { get; }

    public string CoversRoot => Path.Combine(LibraryRoot, "Covers");

    /// <summary>Base SQLite de la bibliothèque, dans le dossier de la bibliothèque.</summary>
    public string DatabasePath => Path.Combine(LibraryRoot, "library.db");

    /// <summary>Dépôt des ouvrages persistés.</summary>
    public BookRepository Books { get; }

    /// <summary>Paramètres clé/valeur de l'application (clé API Google Books…).</summary>
    public SettingsRepository Settings { get; }

    /// <param name="libraryRoot">
    /// Racine de la bibliothèque. Par défaut <c>Documents\KoboLibrary</c>.
    /// Paramétrable pour les tests.
    /// </param>
    public LibraryService(string? libraryRoot = null)
    {
        LibraryRoot = libraryRoot
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "KoboLibrary");
        Directory.CreateDirectory(LibraryRoot);
        Directory.CreateDirectory(CoversRoot);
        var database = new LibraryDatabase(DatabasePath);
        Books = new BookRepository(database);
        Settings = new SettingsRepository(database);
    }

    /// <summary>Résultat d'une importation réussie : chemin du fichier copié et
    /// empreinte SHA-256 (hexadécimal) du contenu — à persister sur l'ouvrage
    /// pour détecter les futures ré-importations.</summary>
    public sealed record ImportedEpub(string Path, string ContentHash);

    /// <summary>
    /// Copie un EPUB dans la bibliothèque (jamais d'écrasement : renommage
    /// automatique «  (2) »). Refuse les doublons : si un ouvrage de la base
    /// a la même empreinte SHA-256 que le fichier source (même contenu, même
    /// nom ou non), <see cref="DuplicateBookException"/> est levée et rien
    /// n'est copié.
    /// </summary>
    public ImportedEpub ImportEpub(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Le fichier EPUB est introuvable.", sourcePath);

        var contentHash = ComputeSha256(sourcePath);

        // Les livres importés avant la migration v4 n'ont pas d'empreinte : on
        // la calcule une fois depuis leur fichier, pour que la détection de
        // doublon les couvre aussi (une seule passe, puis persistée en base).
        BackfillMissingContentHashes();

        var duplicate = Books.GetAll().FirstOrDefault(book => book.ContentHash == contentHash);
        if (duplicate is not null)
            throw new DuplicateBookException(duplicate.Title);

        var destination = Path.Combine(LibraryRoot, Path.GetFileName(sourcePath));
        var name = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        var index = 2;

        // Ne jamais écraser un ouvrage existant : renommage automatique.
        // File.Copy(overwrite:false) rend le choix atomique : si un autre
        // import a créé le fichier entre-temps, on passe au nom suivant au
        // lieu de l'écraser silencieusement.
        while (true)
        {
            try
            {
                File.Copy(sourcePath, destination, overwrite: false);
                break;
            }
            catch (IOException) when (File.Exists(destination))
            {
                destination = Path.Combine(LibraryRoot, $"{name} ({index++}){extension}");
            }
        }

        return new ImportedEpub(destination, contentHash);
    }

    /// <summary>Calcule l'empreinte SHA-256 (hexadécimal minuscule) d'un fichier.</summary>
    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var hash = System.Security.Cryptography.SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Complète les empreintes manquantes (livres pré-migration v4)
    /// depuis les fichiers EPUB encore présents sur le disque. Les fichiers introuvables
    /// sont laissés sans empreinte (ils seront recalculés si le fichier réapparaît).</summary>
    private void BackfillMissingContentHashes()
    {
        foreach (var book in Books.GetAll())
        {
            if (book.ContentHash is not null || !File.Exists(book.FilePath))
                continue;

            try
            {
                Books.SetContentHash(book.Id, ComputeSha256(book.FilePath));
            }
            catch (IOException)
            {
                // Fichier verrouillé ou illisible : on n'empêche pas l'import.
            }
        }
    }

    /// <summary>
    /// Enregistre la couverture extraite à côté de la bibliothèque (dossier Covers),
    /// nommée d'après le fichier EPUB. Retourne le chemin écrit, ou null si aucune donnée.
    /// </summary>
    public string? SaveCover(string epubFilePath, byte[]? coverData, string? coverMimeType)
    {
        if (coverData is null || coverData.Length == 0)
            return null;

        var baseName = Path.GetFileNameWithoutExtension(epubFilePath);
        var extension = ExtensionFromMimeType(coverMimeType);
        var destination = Path.Combine(CoversRoot, baseName + extension);
        // Ne jamais écraser une couverture existante (même renommage «  (2) »
        // que SaveDownloadedCover et l'import EPUB).
        var index = 2;
        while (File.Exists(destination))
            destination = Path.Combine(CoversRoot, $"{baseName} ({index++}){extension}");
        File.WriteAllBytes(destination, coverData);
        return destination;
    }

    /// <summary>
    /// Enregistre une couverture téléchargée depuis un fournisseur de
    /// métadonnées dans le dossier Covers, nommée d'après l'ouvrage. Comme
    /// pour l'import EPUB, un fichier existant n'est jamais écrasé :
    /// renommage automatique «  (2) », «  (3) »… Retourne le chemin écrit.
    /// </summary>
    public string SaveDownloadedCover(byte[] data, string? mimeType, string baseName)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Length == 0)
            throw new ArgumentException("Aucune donnée de couverture.", nameof(data));

        var name = SanitizeFileName(baseName);
        var extension = ExtensionFromMimeType(mimeType);
        var destination = Path.Combine(CoversRoot, name + extension);
        var index = 2;
        while (File.Exists(destination))
            destination = Path.Combine(CoversRoot, $"{name} ({index++}){extension}");

        File.WriteAllBytes(destination, data);
        return destination;
    }

    /// <summary>Remplace les caractères interdits dans un nom de fichier Windows.</summary>
    private static string SanitizeFileName(string? name)
    {
        var sanitized = string.IsNullOrWhiteSpace(name) ? "couverture" : name.Trim();
        foreach (var character in Path.GetInvalidFileNameChars())
            sanitized = sanitized.Replace(character, '-');
        return sanitized.Trim().TrimEnd('.', ' ');
    }

    private static string ExtensionFromMimeType(string? mimeType) => mimeType?.ToLowerInvariant() switch
    {
        "image/jpeg" or "image/jpg" => ".jpg",
        "image/png" => ".png",
        "image/gif" => ".gif",
        "image/webp" => ".webp",
        "image/svg+xml" => ".svg",
        _ => ".img"
    };

    // Le classement Auteur/Série/Ouvrage sera appliqué lorsque l'édition
    // des métadonnées et la base SQLite seront implémentées.
}