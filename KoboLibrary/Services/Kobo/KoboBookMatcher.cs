using System.Globalization;
using System.IO;
using System.Text;

namespace KoboLibrary.Services.Kobo;

/// <summary>Candidat d'association entre un ouvrage local et un livre de la
/// liseuse, avec le score de confiance et la raison du match.</summary>
public sealed record KoboMatchSuggestion(
    long LocalBookId,
    string LocalTitle,
    string DeviceContentId,
    string DeviceTitle,
    int Score,
    string Reason);

/// <summary>
/// Identification stable local ↔ liseuse — fonctions PURES (testables sans
/// périphérique). Stratégie par ordre de confiance :
/// <list type="bullet">
///   <item><description>ISBN identique (les deux côtés) : 100.</description></item>
///   <item><description>Nom de fichier : le ContentID des livres sideloadés est
///   « file:///mnt/onboard/&lt;dossier&gt;/&lt;fichier&gt;.kepub.epub » ; comparer la
///   base de nom normalisée au fichier EPUB local : 90.</description></item>
///   <item><description>Titre + auteur normalisés identiques : 80.</description></item>
///   <item><description>Titre seul normalisé : 50 (suggestion, jamais auto-lié).</description></item>
/// </list>
/// L'auto-lien n'intervient que pour un meilleur candidat unique ≥
/// <see cref="AutoLinkThreshold"/> ; en dessous, c'est une suggestion
/// affichée à l'utilisateur — aucune modification automatique en cas de doute
/// (règle : les conflits sont présentés à l'utilisateur).
/// </summary>
public static class KoboBookMatcher
{
    public const int AutoLinkThreshold = 80;

    /// <summary>Association automatique : pour chaque livre local, le meilleur
    /// candidat de la liseuse s'il est unique et d'un score ≥
    /// <see cref="AutoLinkThreshold"/>. Retourne les paires (livre local,
    /// ContentID) + les suggestions incertaines pour affichage.</summary>
    public static (IReadOnlyDictionary<long, string> AutoLinks, IReadOnlyList<KoboMatchSuggestion> Suggestions)
        Match(IReadOnlyList<Models.Book> localBooks, IReadOnlyList<DeviceBook> deviceBooks)
    {
        var autoLinks = new Dictionary<long, string>();
        var suggestions = new List<KoboMatchSuggestion>();

        foreach (var local in localBooks)
        {
            var candidates = deviceBooks
                .Select(device => Score(local, device))
                .Where(c => c.Score > 0)
                .OrderByDescending(c => c.Score)
                .ToList();

            if (candidates.Count == 0)
                continue;

            var best = candidates[0];
            var tied = candidates.Count(c => c.Score == best.Score);

            if (best.Score >= AutoLinkThreshold && tied == 1)
                autoLinks[local.Id] = best.DeviceContentId;
            else
                suggestions.Add(best with { Reason = best.Reason + (tied > 1 ? " (plusieurs candidats à égalité)" : "") });
        }

        return (autoLinks, suggestions);
    }

    private static KoboMatchSuggestion Score(Models.Book local, DeviceBook device)
    {
        // ISBN : le plus fiable quand les deux côtés le renseignent.
        // Clé dédiée : chiffres et X uniquement (les tirets/espaces sont ignorés).
        if (!string.IsNullOrWhiteSpace(local.Isbn) && !string.IsNullOrWhiteSpace(device.Isbn) &&
            IsbnKey(local.Isbn).Length > 0 && IsbnKey(local.Isbn) == IsbnKey(device.Isbn))
            return new(local.Id, local.Title, device.ContentId, device.Title, 100, "ISBN identique");

        // Nom de fichier (livres sideloadés) : base du ContentID vs fichier local.
        var deviceFileName = FileNameStem(device.ContentId);
        if (deviceFileName.Length > 0)
        {
            var localFileName = Path.GetFileNameWithoutExtension(local.FilePath);
            if (Normalize(localFileName) == Normalize(deviceFileName))
                return new(local.Id, local.Title, device.ContentId, device.Title, 90, "nom de fichier identique");
        }

        var localTitle = Normalize(local.Title);
        var deviceTitle = Normalize(device.Title);
        var localAuthor = Normalize(local.Author);
        var deviceAuthor = Normalize(device.Author);

        if (localTitle.Length > 0 && localTitle == deviceTitle &&
            localAuthor.Length > 0 && localAuthor == deviceAuthor)
            return new(local.Id, local.Title, device.ContentId, device.Title, 80, "titre + auteur identiques");

        if (localTitle.Length > 0 && localTitle == deviceTitle)
            return new(local.Id, local.Title, device.ContentId, device.Title, 50, "titre identique (auteur différent ou absent)");

        return new(local.Id, local.Title, device.ContentId, device.Title, 0, "");
    }

    /// <summary>Extrait la base de nom d'un ContentID de livre sideloadé
    /// (« file:///mnt/onboard/Dossier/Mon livre.kepub.epub » → « Mon livre »).</summary>
    public static string FileNameStem(string contentId)
    {
        if (!contentId.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return "";

        var fileName = contentId.Split('/', '\\').LastOrDefault() ?? "";
        foreach (var suffix in new[] { ".kepub.epub", ".epub" })
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return fileName[..^suffix.Length];
        }
        return fileName;
    }

    /// <summary>Clé de comparaison ISBN : chiffres et X majuscules uniquement
    /// (« 978-2-290-35343-1 » → « 9782290353431 »). Vide si aucun caractère
    /// exploitable — un ISBN invalide ne doit jamais produire de lien.</summary>
    public static string IsbnKey(string? isbn)
    {
        if (string.IsNullOrWhiteSpace(isbn))
            return "";

        var builder = new StringBuilder(isbn.Length);
        foreach (var c in isbn)
        {
            if (char.IsDigit(c))
                builder.Append(c);
            else if ((c == 'X' || c == 'x') && builder.Length > 0)
                builder.Append('X');
        }
        return builder.ToString();
    }

    /// <summary>Normalisation pour comparaison : minuscules, accents retirés,
    /// ponctuation éliminée, espaces comprimés. « Noël » = « noel »,
    /// « L'Île… » = « ile ».</summary>
    public static string Normalize(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return "";

        var normalized = value.Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(value.Length);
        foreach (var c in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(c))
                builder.Append(char.ToLowerInvariant(c));
            else if (builder.Length > 0 && builder[^1] != ' ')
                builder.Append(' ');
        }
        return builder.ToString().Trim();
    }
}

/// <summary>Livre tel que lu dans content (ContentType = 6) : les seules
/// colonnes dont la synchronisation a besoin pour identifier et comparer.</summary>
public sealed record DeviceBook(
    string ContentId,
    string Title,
    string Author,
    string? Isbn);
