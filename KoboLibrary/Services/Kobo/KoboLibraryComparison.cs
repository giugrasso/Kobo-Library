using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Livre local associé à une entrée identifiée sur la liseuse
/// (physiquement présente pour <see cref="KoboLibraryComparison.Matched"/>, ou
/// non physique pour <see cref="KoboLibraryComparison.MatchedNonPhysical"/>).</summary>
public sealed record KoboMatchedBook(Book Local, KoboCatalogBook Device);

/// <summary>Livre local sans correspondance physique sur la liseuse.
/// <see cref="KnownLinkMissingOnDevice"/> signale un ContentID Kobo déjà connu
/// mais absent du catalogue actuel (le lien n'est jamais relinké
/// automatiquement).</summary>
public sealed record KoboLocalOnlyBook(Book Local, bool KnownLinkMissingOnDevice);

/// <summary>Comparaison bibliothèque locale ↔ catalogue de la liseuse :
/// <list type="bullet">
///   <item><description><see cref="Matched"/> : liens connus vers un livre
///   PHYSIQUEMENT présent (fichier local confirmé).</description></item>
///   <item><description><see cref="MatchedNonPhysical"/> : liens connus vers
///   une entrée non physique (référence sans fichier local, fichier
///   introuvable, indéterminé) — jamais comptée comme un EPUB installé.</description></item>
///   <item><description><see cref="LocalOnly"/> : ouvrages locaux sans entrée
///   liée dans le catalogue actuel.</description></item>
///   <item><description><see cref="DeviceOnly"/> : livres physiquement
///   présents non associés à un ouvrage local.</description></item>
///   <item><description><see cref="ReferenceOnly"/> : références de catalogue
///   sans fichier local (y compris non téléchargées) non liées.</description></item>
///   <item><description><see cref="UncertainDevice"/> : références fichier
///   introuvables ou indéterminées non liées.</description></item>
///   <item><description><see cref="Suggestions"/> : suggestions d'association
///   incertaines issues des SEULS livres physiquement présents — jamais des
///   entrées sans fichier local, et jamais appliquées automatiquement.</description></item>
/// </list></summary>
public sealed record KoboLibraryComparison(
    IReadOnlyList<KoboMatchedBook> Matched,
    IReadOnlyList<KoboLocalOnlyBook> LocalOnly,
    IReadOnlyList<KoboCatalogBook> DeviceOnly,
    IReadOnlyList<KoboMatchSuggestion> Suggestions,
    IReadOnlyList<KoboMatchedBook>? MatchedNonPhysical = null,
    IReadOnlyList<KoboCatalogBook>? ReferenceOnly = null,
    IReadOnlyList<KoboCatalogBook>? UncertainDevice = null)
{
    public IReadOnlyList<KoboMatchedBook> MatchedNonPhysicalList => MatchedNonPhysical ?? [];
    public IReadOnlyList<KoboCatalogBook> ReferenceOnlyList => ReferenceOnly ?? [];
    public IReadOnlyList<KoboCatalogBook> UncertainDeviceList => UncertainDevice ?? [];
}

/// <summary>Rapprochement prudent complémentaire (PUR, sans E/S) : détecte un
/// titre proche (préfixe ou inclusion au mot près) et un auteur compatible
/// quand <see cref="KoboBookMatcher"/> ne renvoie rien d'exploitable. Ne crée
/// JAMAIS d'association : produit uniquement une suggestion à confirmer
/// (score 70) pour présenter l'incertitude et éviter un transfert en double.
/// Le score 40 de <see cref="KoboBookMatcher"/> (« ISBN différents — édition
/// différente ») est explicitement écarté : deux ISBN distincts ne sont pas
/// une correspondance.</summary>
public static class KoboSimilarity
{
    public const int FuzzyScore = 70;
    public const int FuzzySubstringScore = 60;

    /// <summary>Vrai pour une suggestion « édition différente » (score 40) qui
    /// ne doit jamais servir de preuve de correspondance ni bloquer un
    /// transfert.</summary>
    public static bool IsDifferentEditionSuggestion(KoboMatchSuggestion suggestion) =>
        suggestion.Score <= 40 ||
        suggestion.Reason.Contains("édition différente", StringComparison.OrdinalIgnoreCase);

    public static KoboMatchSuggestion? FindFuzzyCandidate(
        Book local, IReadOnlyList<KoboCatalogBook> entries)
    {
        var localTitle = KoboBookMatcher.Normalize(local.Title);
        var localAuthor = KoboBookMatcher.Normalize(local.Author);
        if (localTitle.Length < 8 || localAuthor.Length < 3)
            return null;

        KoboMatchSuggestion? best = null;
        foreach (var entry in entries)
        {
            if (entry.Status == KoboCatalogItemStatus.Technical)
                continue;
            var title = KoboBookMatcher.Normalize(entry.Title);
            var author = KoboBookMatcher.Normalize(entry.Author);
            if (title.Length < 8 || author.Length < 3)
                continue;
            var titleScore = TitleCloseness(localTitle, title);
            if (titleScore == 0 || !AuthorCompatible(localAuthor, author))
                continue;

            var relation = titleScore >= FuzzyScore ? "préfixe" : "inclusion";
            var suggestion = new KoboMatchSuggestion(
                local.Id, local.Title, entry.ContentId, entry.Title, titleScore,
                $"titre proche ({relation}) + auteur compatible — suggestion à confirmer, aucune association automatique");
            if (best is null || suggestion.Score > best.Score ||
                (suggestion.Score == best.Score && title.Length < best.DeviceTitle.Length))
                best = suggestion;
        }
        return best;
    }

    /// <summary>Compare deux titres normalisés : égalité ou préfixe au mot
    /// près = score fort (70) ; inclusion au mot près = score plus faible
    /// (60) pour ne pas confondre un titre avec un autre titre plus long qui
    /// le contient seulement (ex. « Le Pumpkin Spice Café » ne doit pas être
    /// rapproché de « La boulangerie… avec le Pumpkin Spice Café »).</summary>
    private static int TitleCloseness(string a, string b)
    {
        if (a == b)
            return FuzzyScore;
        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length <= b.Length ? b : a;
        if (shorter.Length < 8)
            return 0;
        if (longer.StartsWith(shorter, StringComparison.Ordinal) &&
            (longer.Length == shorter.Length || longer[shorter.Length] == ' '))
            return FuzzyScore;
        if (longer.Contains(" " + shorter + " ", StringComparison.Ordinal)
            || longer.EndsWith(" " + shorter, StringComparison.Ordinal))
            return FuzzySubstringScore;
        return 0;
    }

    private static bool AuthorCompatible(string local, string device)
    {
        if (local == device)
            return true;
        var shorter = local.Length <= device.Length ? local : device;
        var longer = local.Length <= device.Length ? device : local;
        if (shorter.Length < 3)
            return false;
        return longer.StartsWith(shorter + " ", StringComparison.Ordinal)
            || longer.EndsWith(" " + shorter, StringComparison.Ordinal)
            || longer.Contains(" " + shorter + " ", StringComparison.Ordinal);
    }
}

/// <summary>Comparaison PURE (aucune E/S, aucun SQL) entre les ouvrages locaux
/// et le catalogue lu sur la liseuse. Un livre n'est « associé » (installé)
/// que si l'entrée Kobo correspondante est PHYSIQUEMENT présente ; les entrées
/// sans fichier local, fichiers introuvables et indéterminés restent
/// distingués et ne participent JAMAIS aux suggestions automatiques.
/// Réutilise les règles de <see cref="KoboBookMatcher"/> sur les seuls livres
/// physiquement présents : un identifiant Kobo déjà connu n'est jamais
/// relinké.</summary>
public static class KoboLibraryComparisonService
{
    public static KoboLibraryComparison Compare(
        IReadOnlyList<Book> localBooks,
        IReadOnlyList<KoboCatalogBook> catalog)
    {
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(catalog);

        var deviceById = new Dictionary<string, KoboCatalogBook>(StringComparer.Ordinal);
        foreach (var book in catalog)
            deviceById.TryAdd(book.ContentId, book);

        var matched = new List<KoboMatchedBook>();
        var matchedNonPhysical = new List<KoboMatchedBook>();
        var localOnly = new List<KoboLocalOnlyBook>();
        var matchedContentIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var local in localBooks)
        {
            if (!string.IsNullOrWhiteSpace(local.KoboContentId) &&
                deviceById.TryGetValue(local.KoboContentId, out var device))
            {
                if (device.Status == KoboCatalogItemStatus.PresentOnDevice)
                    matched.Add(new KoboMatchedBook(local, device));
                else
                    matchedNonPhysical.Add(new KoboMatchedBook(local, device));
                matchedContentIds.Add(device.ContentId);
            }
            else
            {
                localOnly.Add(new KoboLocalOnlyBook(local, !string.IsNullOrWhiteSpace(local.KoboContentId)));
            }
        }

        var present = catalog
            .Where(d => d.Status == KoboCatalogItemStatus.PresentOnDevice)
            .ToList();
        var deviceOnly = present
            .Where(d => !matchedContentIds.Contains(d.ContentId))
            .ToList();
        var referenceOnly = catalog
            .Where(d => d.Status is KoboCatalogItemStatus.ReferenceWithoutLocalFile
                or KoboCatalogItemStatus.RemoteOrNotDownloaded)
            .Where(d => !matchedContentIds.Contains(d.ContentId))
            .ToList();
        var uncertain = catalog
            .Where(d => d.Status is KoboCatalogItemStatus.FileMissing or KoboCatalogItemStatus.Unknown)
            .Where(d => !matchedContentIds.Contains(d.ContentId))
            .ToList();

        // Suggestions : uniquement sur les livres PHYSIQUEMENT présents et les
        // ouvrages locaux sans identifiant Kobo connu. Les références sans
        // fichier local ou fichiers introuvables ne sont jamais associés
        // automatiquement ni proposés comme suggestions d'installation.
        var unlinkedLocal = localOnly
            .Where(l => string.IsNullOrWhiteSpace(l.Local.KoboContentId))
            .Select(l => l.Local)
            .ToList();
        var presentDeviceBooks = present
            .Select(d => new DeviceBook(d.ContentId, d.Title, d.Author, d.Isbn))
            .ToList();
        var (autoLinks, matcherSuggestions) = KoboBookMatcher.Match(unlinkedLocal, presentDeviceBooks);

        // Suggestions finales : celles du matcher (sauf « édition différente »
        // score 40 remplacée si un titre proche + auteur compatible existe) +
        // rapprochement prudent titre proche pour les ouvrages sans candidat.
        var suggestionsByLocal = new Dictionary<long, KoboMatchSuggestion>();
        foreach (var suggestion in matcherSuggestions)
        {
            if (!KoboSimilarity.IsDifferentEditionSuggestion(suggestion))
                suggestionsByLocal[suggestion.LocalBookId] = suggestion;
        }
        foreach (var local in unlinkedLocal)
        {
            if (autoLinks.ContainsKey(local.Id) || suggestionsByLocal.ContainsKey(local.Id))
                continue;
            var fuzzy = KoboSimilarity.FindFuzzyCandidate(local, present);
            if (fuzzy is not null)
            {
                suggestionsByLocal[local.Id] = fuzzy;
                continue;
            }
            // Conserver l'avertissement « édition différente » s'il existe,
            // sans l'utiliser comme correspondance.
            var editionDifferent = matcherSuggestions.FirstOrDefault(s => s.LocalBookId == local.Id);
            if (editionDifferent is not null)
                suggestionsByLocal[local.Id] = editionDifferent;
        }
        var suggestions = suggestionsByLocal.Values
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.LocalTitle, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        return new KoboLibraryComparison(
            matched, localOnly, deviceOnly, suggestions,
            matchedNonPhysical, referenceOnly, uncertain);
    }
}
