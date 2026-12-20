using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Livre local associé à un livre identifié sur la liseuse.</summary>
public sealed record KoboMatchedBook(Book Local, KoboCatalogBook Device);

/// <summary>Livre local sans correspondance sur la liseuse. <see cref="KnownLinkMissingOnDevice"/>
/// signale un ContentID Kobo déjà connu mais absent du catalogue actuel (le
/// lien n'est jamais relinké automatiquement).</summary>
public sealed record KoboLocalOnlyBook(Book Local, bool KnownLinkMissingOnDevice);

/// <summary>Comparaison bibliothèque locale ↔ catalogue de la liseuse : livres
/// associés, présents uniquement d'un côté, suggestions d'association
/// incertaines (jamais appliquées automatiquement).</summary>
public sealed record KoboLibraryComparison(
    IReadOnlyList<KoboMatchedBook> Matched,
    IReadOnlyList<KoboLocalOnlyBook> LocalOnly,
    IReadOnlyList<KoboCatalogBook> DeviceOnly,
    IReadOnlyList<KoboMatchSuggestion> Suggestions);

/// <summary>Comparaison PURE (aucune E/S, aucun SQL) entre les ouvrages locaux
/// et le catalogue lu sur la liseuse. Réutilise les règles de
/// <see cref="KoboBookMatcher"/> : un identifiant Kobo déjà connu n'est jamais
/// relinké ; ISBN/nom de fichier fiables sont signalés ; titre+auteur et
/// ISBN différents restent des suggestions.</summary>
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
        var localOnly = new List<KoboLocalOnlyBook>();
        var matchedContentIds = new HashSet<string>(StringComparer.Ordinal);

        foreach (var local in localBooks)
        {
            if (!string.IsNullOrWhiteSpace(local.KoboContentId) &&
                deviceById.TryGetValue(local.KoboContentId, out var device))
            {
                matched.Add(new KoboMatchedBook(local, device));
                matchedContentIds.Add(device.ContentId);
            }
            else
            {
                localOnly.Add(new KoboLocalOnlyBook(local, !string.IsNullOrWhiteSpace(local.KoboContentId)));
            }
        }

        var deviceOnly = catalog
            .Where(d => !matchedContentIds.Contains(d.ContentId))
            .ToList();

        // Suggestions : on réutilise le matcher sur les livres non encore
        // associés. Un ouvrage portant un identifiant Kobo connu n'est jamais
        // proposé pour un autre ContentID (règle de conservation du lien).
        var unlinkedLocal = localOnly
            .Where(l => string.IsNullOrWhiteSpace(l.Local.KoboContentId))
            .Select(l => l.Local)
            .ToList();
        var deviceBooks = catalog
            .Select(d => new DeviceBook(d.ContentId, d.Title, d.Author, d.Isbn))
            .ToList();
        var (_, suggestions) = KoboBookMatcher.Match(unlinkedLocal, deviceBooks);

        return new KoboLibraryComparison(matched, localOnly, deviceOnly, suggestions);
    }
}
