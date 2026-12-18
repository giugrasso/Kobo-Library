namespace KoboLibrary.Models;

/// <summary>
/// Groupe d'ouvrages affiché dans la grille : regroupement par auteur, par
/// série, ou groupe unique sans en-tête quand il n'y a pas de regroupement.
/// L'ordre des livres à l'intérieur du groupe est préservé (tri global ou,
/// pour les séries, ordre de lecture).
/// </summary>
public sealed class BookGroup
{
    public string Name { get; init; } = "";
    public IReadOnlyList<Book> Books { get; init; } = [];

    /// <summary>Faux pour le groupe unique « sans regroupement » : l'en-tête est masqué.</summary>
    public bool ShowHeader { get; init; } = true;

    public string CountLabel => Books.Count <= 1 ? "1 livre" : $"{Books.Count} livres";
}