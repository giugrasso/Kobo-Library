using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Élément de préparation d'un transfert/synchronisation vers la
/// liseuse. Purement descriptif : aucune action n'est exécutée, aucune
/// écriture n'est autorisée (DeviceWritesAllowed reste false).</summary>
public sealed record KoboTransferItem(
    string Kind,
    long LocalBookId,
    string LocalTitle,
    string DeviceContentId,
    string Summary,
    IReadOnlyList<string> Details);

/// <summary>Plan de préparation en LECTURE SEULE : liste de constats et de
/// différences à traiter lors d'une future phase d'écriture explicitement
/// validée. Ne constitue ni une file d'exécution ni une autorisation.</summary>
public sealed record KoboTransferPlan(
    string Disclaimer,
    IReadOnlyList<KoboTransferItem> Items);

/// <summary>Construit le plan de préparation (fonction PURE, testable) :
/// différences de métadonnées bibliographiques pour les livres associés à un
/// fichier PHYSIQUEMENT présent, livres locaux absents de la liseuse, liens
/// connus devenus introuvables, livres présents uniquement sur la liseuse,
/// références sans fichier local et entrées indéterminées. Ne propose jamais
/// d'effacer une valeur de la liseuse avec une valeur locale vide.
///
/// <para>Règles anti-doublon / prudence : avant de proposer un transfert pour
/// un livre local, le plan vérifie s'il existe déjà une correspondance
/// (fiable ou simple suggestion) sur un livre physiquement présent OU sur une
/// entrée non physique (référence sans fichier local, fichier introuvable,
/// indéterminé). Dans ce cas le transfert est SUSPENDU et l'incertitude est
/// présentée — aucune association automatique, aucun transfert en double, et
/// un même livre local n'apparaît qu'une seule fois dans le plan.</para>
/// </summary>
public static class KoboTransferPlanner
{
    public const string DisclaimerText =
        "Préparation en lecture seule : le plan sert à vérifier les écarts. " +
        "Les mises à jour de métadonnées et de couverture s'exécutent par « Synchroniser la sélection / Tout synchroniser » " +
        "(writer de remplacement contrôlé, sauvegarde vérifiée obligatoire) ; " +
        "les données de lecture (progression, ReadStatus, annotations, mots) restent en lecture seule.";

    public const string KindMetadata = "metadonnees";
    public const string KindLocalAbsent = "livre-absent";
    public const string KindLinkMissing = "lien-manquant";
    public const string KindDeviceOnly = "present-liseuse";
    public const string KindExistingCandidate = "correspondance-presente";
    public const string KindReferenceCandidate = "reference-sans-fichier";
    public const string KindNonPhysicalLink = "lien-non-physique";
    public const string KindDeviceReference = "reference-liseuse";
    public const string KindDeviceUncertain = "liseuse-incertain";

    public static KoboTransferPlan Build(
        IReadOnlyList<Book> localBooks,
        IReadOnlyList<KoboCatalogBook> catalog,
        KoboLibraryComparison? comparison = null)
    {
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(catalog);
        comparison ??= KoboLibraryComparisonService.Compare(localBooks, catalog);

        var items = new List<KoboTransferItem>();
        var coveredLocalIds = new HashSet<long>();
        // Entrées déjà mentionnées comme candidat d'un livre local : ne pas
        // les répéter une seconde fois dans les listes « liseuse seule ».
        var consumedDeviceIds = new HashSet<string>(StringComparer.Ordinal);

        void AddLocalItem(KoboTransferItem item)
        {
            // Un même ouvrage local ne doit jamais produire deux entrées
            // (prévention des doublons dans le plan de transfert).
            if (item.LocalBookId > 0 && !coveredLocalIds.Add(item.LocalBookId))
                return;
            items.Add(item);
        }

        var presentEntries = catalog
            .Where(b => b.Status == KoboCatalogItemStatus.PresentOnDevice)
            .ToList();
        var nonPhysicalEntries = catalog
            .Where(b => b.Status is not (KoboCatalogItemStatus.PresentOnDevice or KoboCatalogItemStatus.Technical))
            .ToList();

        // 1 — livres liés à un fichier physiquement présent : différences de
        // métadonnées uniquement (jamais de transfert).
        foreach (var match in comparison.Matched)
        {
            var local = match.Local;
            var device = match.Device;
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(local.Title) && !string.Equals(local.Title, device.Title, StringComparison.Ordinal))
                details.Add($"Titre : « {device.Title} » → « {local.Title} »");
            if (!string.IsNullOrWhiteSpace(local.Author) && !string.Equals(local.Author, device.Author, StringComparison.Ordinal))
                details.Add($"Auteur : « {device.Author} » → « {local.Author} »");
            if (!string.IsNullOrWhiteSpace(local.Series) && !string.Equals(local.Series, device.Series, StringComparison.Ordinal))
                details.Add($"Série : « {device.Series} » → « {local.Series} »");
            if (!string.IsNullOrWhiteSpace(local.VolumeNumber) && !string.Equals(local.VolumeNumber, device.SeriesNumber, StringComparison.Ordinal))
                details.Add($"Tome : « {device.SeriesNumber} » → « {local.VolumeNumber} »");

            if (details.Count > 0)
            {
                AddLocalItem(new KoboTransferItem(
                    KindMetadata,
                    local.Id,
                    local.Title,
                    device.ContentId,
                    "Métadonnées locales différentes de la liseuse — à préparer (aucune écriture exécutée)",
                    details));
            }
        }

        // 2 — livres locaux liés à une entrée Kobo NON physique : ce n'est pas
        // un EPUB installé ; aucune action, incertitude présentée.
        foreach (var match in comparison.MatchedNonPhysicalList)
        {
            var local = match.Local;
            var device = match.Device;
            AddLocalItem(new KoboTransferItem(
                KindNonPhysicalLink,
                local.Id,
                local.Title,
                device.ContentId,
                "Livre local lié à une entrée Kobo non physique — pas un EPUB installé, aucune action proposée",
                [
                    $"Statut liseuse : {device.StatusLabel} — {device.StatusDetail}",
                    $"ContentID lié : {device.ContentId}",
                    "Le lien existant est conservé ; vérifier manuellement la présence réelle du fichier.",
                ]));
        }

        // 3 — livres locaux sans correspondance liée.
        foreach (var localOnly in comparison.LocalOnly)
        {
            var local = localOnly.Local;
            if (localOnly.KnownLinkMissingOnDevice)
            {
                AddLocalItem(new KoboTransferItem(
                    KindLinkMissing,
                    local.Id,
                    local.Title,
                    local.KoboContentId,
                    "Lien Kobo connu mais livre absent du catalogue actuel — vérifier le fichier présent sur la liseuse",
                    [
                        $"ContentID connu : {local.KoboContentId}",
                        "Le lien existant est conservé tel quel (aucun relinkage automatique).",
                    ]));
                continue;
            }

            // Prévention des doublons : une correspondance existe-t-elle déjà
            // sur un livre physiquement présent ?
            var presentCandidate = FindBestCandidate(local, presentEntries);
            if (presentCandidate is not null)
            {
                consumedDeviceIds.Add(presentCandidate.Value.Entry.ContentId);
                AddLocalItem(new KoboTransferItem(
                    KindExistingCandidate,
                    local.Id,
                    local.Title,
                    presentCandidate.Value.Entry.ContentId,
                    "Correspondance possible avec un livre déjà présent sur la liseuse — transfert suspendu, à vérifier",
                    [
                        $"Candidat présent : « {presentCandidate.Value.Entry.Title} » ({presentCandidate.Value.Entry.ContentId})",
                        $"Score {presentCandidate.Value.Suggestion.Score} : {presentCandidate.Value.Suggestion.Reason}",
                        "Aucun transfert n'est proposé : éviter un doublon ; confirmer l'association manuellement si nécessaire (écriture locale uniquement).",
                    ]));
                continue;
            }

            // Une référence Kobo non physique (sans fichier local, fichier
            // introuvable, indéterminé) correspond-elle déjà ? Ne pas traiter
            // comme un livre absent ni déclencher un transfert aveugle.
            var referenceCandidate = FindBestCandidate(local, nonPhysicalEntries);
            if (referenceCandidate is not null)
            {
                var entry = referenceCandidate.Value.Entry;
                consumedDeviceIds.Add(entry.ContentId);
                var isMissing = entry.Status == KoboCatalogItemStatus.FileMissing;
                AddLocalItem(new KoboTransferItem(
                    KindReferenceCandidate,
                    local.Id,
                    local.Title,
                    entry.ContentId,
                    isMissing
                        ? "Référence Kobo avec fichier introuvable correspondant — transfert suspendu, incertitude à vérifier"
                        : "Référence Kobo sans fichier local correspondant — transfert suspendu, incertitude à vérifier",
                    [
                        $"Entrée liseuse : « {entry.Title} » ({entry.ContentId}) — {entry.StatusLabel}",
                        entry.StatusDetail,
                        $"Score {referenceCandidate.Value.Suggestion.Score} : {referenceCandidate.Value.Suggestion.Reason}",
                        "Ne pas transférer automatiquement : risque de doublon avec une entrée déjà présente dans la base Kobo ; aucune association automatique.",
                    ]));
                continue;
            }

            // Aucune correspondance : transfert à préparer (non exécuté).
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(local.Author))
                details.Add($"Auteur : {local.Author}");
            if (!string.IsNullOrWhiteSpace(local.SeriesLabel))
                details.Add($"Série : {local.SeriesLabel}");
            if (!string.IsNullOrWhiteSpace(local.Isbn))
                details.Add($"ISBN : {local.Isbn}");
            AddLocalItem(new KoboTransferItem(
                KindLocalAbsent,
                local.Id,
                local.Title,
                "",
                "Livre local absent de la liseuse — transfert à préparer (aucun envoi effectué)",
                details));
        }

        // 4 — livres physiquement présents non associés.
        foreach (var device in comparison.DeviceOnly.Where(d => !consumedDeviceIds.Contains(d.ContentId)))
        {
            var details = new List<string>
            {
                $"Progression : {device.PercentRead} %",
            };
            if (!string.IsNullOrWhiteSpace(device.DateLastRead))
                details.Add($"Dernière lecture : {device.DateLastRead}");
            if (device.AnnotationCount > 0)
                details.Add($"Annotations : {device.AnnotationCount}");
            if (!string.IsNullOrWhiteSpace(device.SeriesLabel))
                details.Add($"Série : {device.SeriesLabel}");
            if (!string.IsNullOrWhiteSpace(device.LocalRelativePath))
                details.Add($"Fichier : {device.LocalRelativePath}");
            items.Add(new KoboTransferItem(
                KindDeviceOnly,
                0,
                device.Title,
                device.ContentId,
                "Présent physiquement sur la liseuse — aucune association locale",
                details));
        }

        // 5 — références sans fichier local non liées : jamais « présentes ».
        foreach (var device in comparison.ReferenceOnlyList.Where(d => !consumedDeviceIds.Contains(d.ContentId)))
        {
            var details = new List<string>
            {
                device.StatusDetail,
                $"Type de contenu : ContentType={device.ContentType}" +
                (string.IsNullOrWhiteSpace(device.MimeType) ? "" : $" · {device.MimeType}"),
            };
            if (device.IsDownloaded is not null)
                details.Add($"IsDownloaded={device.IsDownloaded.Value.ToString().ToLowerInvariant()}");
            if (!string.IsNullOrWhiteSpace(device.DateCreated))
                details.Add($"DateCreated : {device.DateCreated}");
            if (device.PercentRead > 0 || !string.IsNullOrWhiteSpace(device.DateLastRead))
                details.Add($"Progression conservée : {device.PercentRead} %" +
                            (string.IsNullOrWhiteSpace(device.DateLastRead) ? "" : $" · lue le {device.DateLastRead}"));
            items.Add(new KoboTransferItem(
                KindDeviceReference,
                0,
                device.Title,
                device.ContentId,
                "Référence de catalogue sans fichier local — non installée sur la liseuse",
                details));
        }

        // 6 — entrées non physiques indéterminées ou fichiers introuvables.
        foreach (var device in comparison.UncertainDeviceList.Where(d => !consumedDeviceIds.Contains(d.ContentId)))
        {
            items.Add(new KoboTransferItem(
                KindDeviceUncertain,
                0,
                device.Title,
                device.ContentId,
                device.Status == KoboCatalogItemStatus.FileMissing
                    ? "Fichier référencé introuvable sur la liseuse"
                    : "Entrée de catalogue au statut indéterminé",
                [
                    device.StatusDetail,
                    $"ContentID : {device.ContentId}",
                    $"Type de contenu : ContentType={device.ContentType}" +
                    (string.IsNullOrWhiteSpace(device.MimeType) ? "" : $" · {device.MimeType}"),
                ]));
        }

        return new KoboTransferPlan(DisclaimerText, items);
    }

    /// <summary>Meilleur candidat (fiable ou suggestion) entre un ouvrage
    /// local et un ensemble d'entrées de la liseuse, via les règles pures de
    /// <see cref="KoboBookMatcher"/>. Sert uniquement à DÉTECTER une
    /// correspondance existante pour suspendre un transfert/éviter un doublon —
    /// aucune association n'est écrite ici.</summary>
    private static (KoboMatchSuggestion Suggestion, KoboCatalogBook Entry)? FindBestCandidate(
        Book local, IReadOnlyList<KoboCatalogBook> entries)
    {
        if (entries.Count == 0)
            return null;

        var deviceBooks = entries
            .Select(e => new DeviceBook(e.ContentId, e.Title, e.Author, e.Isbn))
            .ToList();
        var (autoLinks, suggestions) = KoboBookMatcher.Match([local], deviceBooks);

        KoboMatchSuggestion? suggestion = null;
        if (autoLinks.TryGetValue(local.Id, out var contentId))
        {
            var entry = entries.First(e => string.Equals(e.ContentId, contentId, StringComparison.Ordinal));
            suggestion = new KoboMatchSuggestion(
                local.Id, local.Title, contentId, entry.Title, 100,
                "correspondance fiable (ISBN / nom de fichier / identifiant Kobo) — association à confirmer");
        }
        else if (suggestions.Count > 0 && !KoboSimilarity.IsDifferentEditionSuggestion(suggestions[0]))
        {
            suggestion = suggestions[0];
        }

        // Aucun candidat exploitable (ou seulement « ISBN différents —
        // édition différente », qui n'est PAS une correspondance) : tenter un
        // rapprochement prudent titre proche + auteur compatible pour éviter
        // un transfert en double (ex. titre local abrégé vs titre complet).
        suggestion ??= KoboSimilarity.FindFuzzyCandidate(local, entries);

        if (suggestion is null)
            return null;
        var matchedEntry = entries.First(e => string.Equals(e.ContentId, suggestion.DeviceContentId, StringComparison.Ordinal));
        return (suggestion, matchedEntry);
    }
}
