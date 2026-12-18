namespace KoboLibrary.Models;

/// <summary>
/// Résultat de recherche chez un fournisseur de métadonnées (Google Books,
/// Open Library). Ces API ne renvoient que du texte : la série et le tome ne
/// sont pas fournis — ils restent à saisir/corriger à la main dans la fiche.
/// </summary>
public sealed class MetadataMatch
{
    /// <summary>Nom du fournisseur (« Google Books », « Open Library »).</summary>
    public required string Provider { get; init; }

    public string? Title { get; init; }
    public IReadOnlyList<string> Authors { get; init; } = [];
    public string? Publisher { get; init; }
    public string? PublishedDate { get; init; }
    public string? Description { get; init; }
    public string? Language { get; init; }
    public string? Isbn { get; init; }

    /// <summary>
    /// URL de la couverture renvoyée par le fournisseur (Google Books
    /// « imageLinks », Open Library « cover_i »). Null si le fournisseur
    /// n'annonce pas de couverture : le bouton de téléchargement est alors
    /// désactivé. L'URL est téléchargée telle quelle (jamais devinée).
    /// </summary>
    public string? CoverImageUrl { get; init; }

    /// <summary>Auteurs joints par « , » (affichage + champ Auteur de la fiche).</summary>
    public string AuthorsLabel => Authors.Count > 0 ? string.Join(", ", Authors) : "Auteur inconnu";

    /// <summary>Ligne « année · éditeur · fournisseur » affichée sous chaque résultat.</summary>
    public string DetailsLabel
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(PublishedDate))
            {
                var date = PublishedDate!;
                parts.Add(date.Length >= 4 ? date[..4] : date); // « 1990-08-01 » → « 1990 »
            }
            if (!string.IsNullOrWhiteSpace(Publisher))
                parts.Add(Publisher!);
            parts.Add(Provider);
            return string.Join(" · ", parts);
        }
    }
}