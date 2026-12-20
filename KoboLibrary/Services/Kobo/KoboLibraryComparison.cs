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
        var (_, suggestions) = KoboBookMatcher.Match(unlinkedLocal, presentDeviceBooks);

        return new KoboLibraryComparison(
            matched, localOnly, deviceOnly, suggestions,
            matchedNonPhysical, referenceOnly, uncertain);
    }
}
