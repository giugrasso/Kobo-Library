namespace KoboLibrary.Services.Metadata;

/// <summary>
/// Aides de construction des requêtes fournisseur : détection « ISBN-like »
/// (10 ou 13 chiffres, ponctuation ignorée) et compactage d'un ISBN en
/// chiffres seuls. Heuristique de RECHERCHE uniquement — l'ISBN stocké en
/// base vient toujours d'un scheme explicite de l'OPF ou d'une saisie manuelle.
/// </summary>
public static class MetadataQuery
{
    public static bool IsIsbnLike(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return false;

        var digits = new string(query!.Where(char.IsDigit).ToArray());
        return digits.Length is 10 or 13;
    }

    /// <summary>Compacte en chiffres seuls (tirets/espaces des ISBN ignorés).</summary>
    public static string CompactIsbn(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return "";

        return new string(query!.Where(char.IsDigit).ToArray());
    }
}