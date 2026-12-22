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
/// périphérique). Version 2 après relecture technique (décembre 2026) :
/// <list type="bullet">
///   <item><description>Identifiant Kobo déjà connu sur l'ouvrage local :
///   JAMAIS relinké — le lien existant fait foi (score 100,
///   « identifiant Kobo connu conservé »).</description></item>
///   <item><description>ISBN identique (les deux côtés) : 100, auto-lien.</description></item>
///   <item><description>ISBN différents des deux côtés : 40 « édition
///   différente » — suggestion uniquement, jamais d'association automatique,
///   même si titre et auteur correspondent (deux ISBN distincts = deux
///   éditions distinctes).</description></item>
///   <item><description>Nom de fichier : le ContentID des livres sideloadés
///   est « file:///mnt/onboard/&lt;dossier&gt;/&lt;fichier&gt;.kepub.epub » ;
///   la base de nom normalisée est comparée au fichier local en gérant les
///   DEUX extensions (« .kepub.epub » puis « .epub », des deux côtés) : 90.
///   Collision de base de nom (plusieurs fichiers localisés ou sur la
///   liseuse portent le même nom) : 85 — suggestion uniquement.</description></item>
///   <item><description>Titre + auteur normalisés identiques : 80 — SUGGESTION
///   uniquement : sans garantie supplémentaire (ISBN, nom de fichier), deux
///   ouvrages distincts peuvent porter le même titre/auteur ; aucune
///   association définitive automatique.</description></item>
///   <item><description>Titre seul normalisé : 50 (suggestion).</description></item>
/// </list>
/// L'auto-lien n'intervient que pour un meilleur candidat unique ≥
/// <see cref="AutoLinkThreshold"/> ET sans collision croisée (deux ouvrages
/// locaux revendiquant le même livre de la liseuse = aucun lien automatique,
/// suggestions présentées). En cas de doute, rien n'est lié : les conflits
/// sont présentés à l'utilisateur.
/// </summary>
public static class KoboBookMatcher
{
    /// <summary>Seuil d'association automatique (v2 : 90 — le titre+auteur,
    /// 80, n'est plus qu'une suggestion).</summary>
    public const int AutoLinkThreshold = 90;

    /// <summary>Association automatique : pour chaque livre local, le meilleur
    /// candidat de la liseuse s'il est unique, d'un score ≥
    /// <see cref="AutoLinkThreshold"/> et sans collision croisée. Retourne
    /// les paires (livre local, ContentID) + les suggestions incertaines
    /// pour affichage.</summary>
    public static (IReadOnlyDictionary<long, string> AutoLinks, IReadOnlyList<KoboMatchSuggestion> Suggestions)
        Match(IReadOnlyList<Models.Book> localBooks, IReadOnlyList<DeviceBook> deviceBooks)
    {
        var autoLinks = new Dictionary<long, string>();
        var suggestions = new List<KoboMatchSuggestion>();

        // Bases de nom normalisées des deux côtés : détection des collisions
        // AVANT tout scoring (plusieurs fichiers portant le même nom =
        // identification incertaine, jamais d'auto-lien sur ce critère).
        var deviceStemCounts = CountStems(deviceBooks.Select(d => Normalize(FileNameStem(d.ContentId))));
        var localStemCounts = CountStems(localBooks.Select(b => Normalize(LocalFileNameStem(b.FilePath))));

        foreach (var local in localBooks)
        {
            var candidates = deviceBooks
                .Select(device => Score(local, device, deviceStemCounts, localStemCounts))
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

        // Collision croisée : deux ouvrages locaux revendiquent le même livre
        // de la liseuse (par exemple deux ISBN locaux identiques face à un
        // seul livre appareil) — aucun lien automatique dans ce cas.
        var duplicated = autoLinks
            .GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet(StringComparer.Ordinal);

        if (duplicated.Count > 0)
        {
            foreach (var (bookId, contentId) in autoLinks.Where(p => duplicated.Contains(p.Value)).ToList())
            {
                autoLinks.Remove(bookId);
                var local = localBooks.First(b => b.Id == bookId);
                var device = deviceBooks.First(d => d.ContentId == contentId);
                suggestions.Add(new KoboMatchSuggestion(
                    bookId, local.Title, contentId, device.Title, 80,
                    "collision : plusieurs ouvrages locaux correspondent au même livre de la liseuse — association manuelle requise"));
            }
        }

        return (autoLinks, suggestions);
    }

    private static Dictionary<string, int> CountStems(IEnumerable<string> stems)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var stem in stems)
        {
            if (!string.IsNullOrEmpty(stem))
                counts[stem] = counts.GetValueOrDefault(stem) + 1;
        }
        return counts;
    }

    private static KoboMatchSuggestion Score(
        Models.Book local, DeviceBook device,
        IReadOnlyDictionary<string, int> deviceStemCounts,
        IReadOnlyDictionary<string, int> localStemCounts)
    {
        // Identifiant Kobo déjà connu : le lien existant fait foi, jamais de
        // re-linkage vers un autre ContentID (même si un meilleur score
        // semblait disponible).
        if (!string.IsNullOrWhiteSpace(local.KoboContentId) &&
            string.Equals(device.ContentId, local.KoboContentId, StringComparison.Ordinal))
            return new(local.Id, local.Title, device.ContentId, device.Title, 100, "identifiant Kobo connu conservé");

        // ISBN : le plus fiable quand les deux côtés le renseignent.
        // Clé dédiée : chiffres et X uniquement (les tirets/espaces sont ignorés).
        // La colonne ISBN des livres sideloadés de la vraie liseuse contient
        // souvent un identifiant Calibre/UUID/ASIN : IsbnKey ne le prend pour
        // un ISBN que s'il en a réellement la forme (10 ou 13 chiffres).
        var localTitle = Normalize(local.Title);
        var deviceTitle = Normalize(device.Title);
        var localAuthor = Normalize(local.Author);
        var deviceAuthor = Normalize(device.Author);
        var localIsbn = IsbnKey(local.Isbn);
        var deviceIsbn = IsbnKey(device.Isbn);
        if (localIsbn.Length > 0 && deviceIsbn.Length > 0)
        {
            if (localIsbn == deviceIsbn)
                return new(local.Id, local.Title, device.ContentId, device.Title, 100, "ISBN identique");

            // Éditions différentes : jamais associé automatiquement, même si
            // le titre et l'auteur correspondent — deux ISBN distincts sont
            // deux éditions distinctes. La suggestion « édition différente »
            // n'a de sens que pour le même ouvrage (titre + auteur identiques) :
            // des livres sans rapport ne doivent pas être rapprochés au seul
            // motif que leurs ISBN diffèrent.
            if (localTitle.Length > 0 && localTitle == deviceTitle &&
                localAuthor.Length > 0 && localAuthor == deviceAuthor)
                return new(local.Id, local.Title, device.ContentId, device.Title, 40,
                    "ISBN différents — édition différente (association automatique refusée)");

            return new(local.Id, local.Title, device.ContentId, device.Title, 0, "");
        }

        // Nom de fichier (livres sideloadés) : base du ContentID vs fichier
        // local, en gérant « .kepub.epub » ET « .epub » des deux côtés.
        var deviceFileName = FileNameStem(device.ContentId);
        if (deviceFileName.Length > 0)
        {
            var localFileName = LocalFileNameStem(local.FilePath);
            var deviceStem = Normalize(deviceFileName);
            if (deviceStem.Length > 0 && deviceStem == Normalize(localFileName))
            {
                var collision = deviceStemCounts.GetValueOrDefault(deviceStem) > 1
                    || localStemCounts.GetValueOrDefault(deviceStem) > 1;
                return collision
                    ? new(local.Id, local.Title, device.ContentId, device.Title, 85,
                        "nom de fichier identique mais collision de noms — association manuelle requise")
                    : new(local.Id, local.Title, device.ContentId, device.Title, 90, "nom de fichier identique");
            }
        }

        if (localTitle.Length > 0 && localTitle == deviceTitle &&
            localAuthor.Length > 0 && localAuthor == deviceAuthor)
            return new(local.Id, local.Title, device.ContentId, device.Title, 80,
                "titre + auteur identiques (suggestion — à confirmer, aucune association automatique)");

        if (localTitle.Length > 0 && localTitle == deviceTitle)
            return new(local.Id, local.Title, device.ContentId, device.Title, 50, "titre identique (auteur différent ou absent)");

        return new(local.Id, local.Title, device.ContentId, device.Title, 0, "");
    }

    /// <summary>Extrait la base de nom d'un ContentID de livre sideloadé
    /// (« file:///mnt/onboard/Dossier/Mon%20livre.kepub.epub » → « Mon livre »).
    /// Les ContentID réels sont des URI : les espaces et accents y sont
    /// encodés en pourcent, il faut décoder avant comparaison avec le nom de
    /// fichier local. Les deux extensions observées sont gérées
    /// (« .kepub.epub » puis « .epub »).</summary>
    public static string FileNameStem(string contentId)
    {
        if (!contentId.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            return "";

        var rawName = contentId.Split('/', '\\').LastOrDefault() ?? "";
        string fileName;
        try
        {
            fileName = Uri.UnescapeDataString(rawName);
        }
        catch (UriFormatException)
        {
            fileName = rawName; // encodage invalide : nom brut, pas de crash
        }
        foreach (var suffix in new[] { ".kepub.epub", ".epub" })
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return fileName[..^suffix.Length];
        }
        return fileName;
    }

    /// <summary>Extrait la base de nom d'un fichier EPUB LOCAL, en gérant les
    /// deux extensions observées (« Mon livre.kepub.epub » → « Mon livre »,
    /// « Mon livre.epub » → « Mon livre ») — indispensable pour comparer un
    /// fichier importé tel quel au ContentID sideloadé de la liseuse.</summary>
    public static string LocalFileNameStem(string filePath)
    {
        var fileName = Path.GetFileName(filePath);
        foreach (var suffix in new[] { ".kepub.epub", ".epub" })
        {
            if (fileName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return fileName[..^suffix.Length];
        }
        return Path.GetFileNameWithoutExtension(filePath);
    }

    /// <summary>Clé de comparaison ISBN : chiffres et X majuscules uniquement
    /// (« 978-2-290-35343-1 » → « 9782290353431 »). Vide si aucun caractère
    /// exploitable — un ISBN invalide ne doit jamais produire de lien.</summary>
    public static string IsbnKey(string? isbn)
    {
        if (string.IsNullOrWhiteSpace(isbn))
            return "";

        var trimmed = isbn.Trim();
        if (trimmed.StartsWith("urn:isbn:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["urn:isbn:".Length..];
        else if (trimmed.StartsWith("isbn:", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed["isbn:".Length..];

        var builder = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            if (char.IsDigit(c))
                builder.Append(c);
            else if (c == 'X' || c == 'x')
                builder.Append('X');
            else if (c is '-' or ' ' or '\t')
                continue;
            else
                return ""; // lettre ou autre : pas un ISBN (calibre:…, urn:uuid:…, ASIN…)
        }

        var key = builder.ToString();
        // Un ISBN comporte 10 ou 13 caractères (X final admis pour ISBN-10).
        return key.Length is 10 or 13 ? key : "";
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