using KoboLibrary.Models;

namespace KoboLibrary.Services.Metadata;

/// <summary>
/// Fournisseur de métadonnées (API officielle, lecture seule).
/// Règle projet : n'envoyer que titre/auteur/ISBN — jamais le fichier EPUB.
/// </summary>
public interface IMetadataProvider
{
    string Name { get; }

    /// <summary>
    /// Recherche en texte libre. Une requête qui ne contient que 10 ou 13
    /// chiffres est cherchée par ISBN ; sinon en texte libre (titre/auteur).
    /// </summary>
    Task<IReadOnlyList<MetadataMatch>> SearchAsync(string query, CancellationToken cancellationToken = default);
}