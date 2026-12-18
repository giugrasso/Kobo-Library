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

    public string ImportEpub(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Le fichier EPUB est introuvable.", sourcePath);

        var destination = Path.Combine(LibraryRoot, Path.GetFileName(sourcePath));
        var name = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        var index = 2;

        // Ne jamais écraser un ouvrage existant : renommage automatique.
        while (File.Exists(destination))
        {
            destination = Path.Combine(LibraryRoot, $"{name} ({index++}){extension}");
        }

        File.Copy(sourcePath, destination);
        return destination;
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