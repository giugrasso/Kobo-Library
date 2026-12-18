namespace KoboLibrary.Services;

/// <summary>
/// Levée quand un EPUB dont le contenu (empreinte SHA-256) est déjà présent
/// dans la bibliothèque est importé à nouveau — même sous un autre nom de
/// fichier. Le message est destiné à l'utilisateur (français, via la liste
/// d'échecs d'import de la fenêtre principale).
/// </summary>
public sealed class DuplicateBookException : Exception
{
    /// <summary>Titre de l'ouvrage déjà présent.</summary>
    public string ExistingBookTitle { get; }

    public DuplicateBookException(string existingBookTitle)
        : base($"Ce fichier est déjà dans la bibliothèque (« {existingBookTitle} »). Importation ignorée.")
    {
        ExistingBookTitle = existingBookTitle;
    }
}