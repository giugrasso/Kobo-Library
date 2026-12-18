using System.IO;
using KoboLibrary.Models;

namespace KoboLibrary.Services;

public sealed class LibraryService
{
    public string LibraryRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "KoboLibrary");

    public LibraryService()
    {
        Directory.CreateDirectory(LibraryRoot);
    }

    public string ImportEpub(string sourcePath)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Le fichier EPUB est introuvable.", sourcePath);

        var destination = Path.Combine(LibraryRoot, Path.GetFileName(sourcePath));
        var name = Path.GetFileNameWithoutExtension(destination);
        var extension = Path.GetExtension(destination);
        var index = 2;

        while (File.Exists(destination))
        {
            destination = Path.Combine(LibraryRoot, $"{name} ({index++}){extension}");
        }

        File.Copy(sourcePath, destination);
        return destination;
    }

    // Le classement Auteur/Série/Ouvrage sera appliqué lorsque l'édition
    // des métadonnées et la base SQLite seront implémentées.
}
