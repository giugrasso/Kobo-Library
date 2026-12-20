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
/// différences de métadonnées bibliographiques pour les livres associés,
/// livres locaux absents de la liseuse, liens connus devenus introuvables,
/// livres présents uniquement sur la liseuse. Ne propose jamais d'effacer une
/// valeur de la liseuse avec une valeur locale vide.</summary>
public static class KoboTransferPlanner
{
    public const string DisclaimerText =
        "Préparation en lecture seule : aucune écriture ni transfert n'est exécuté. " +
        "Les écritures sur la liseuse restent désactivées (DeviceWritesAllowed = false).";

    public const string KindMetadata = "metadonnees";
    public const string KindLocalAbsent = "livre-absent";
    public const string KindLinkMissing = "lien-manquant";
    public const string KindDeviceOnly = "present-liseuse";

    public static KoboTransferPlan Build(
        IReadOnlyList<Book> localBooks,
        IReadOnlyList<KoboCatalogBook> catalog,
        KoboLibraryComparison? comparison = null)
    {
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(catalog);
        comparison ??= KoboLibraryComparisonService.Compare(localBooks, catalog);

        var items = new List<KoboTransferItem>();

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
                items.Add(new KoboTransferItem(
                    KindMetadata,
                    local.Id,
                    local.Title,
                    device.ContentId,
                    "Métadonnées locales différentes de la liseuse — à préparer (aucune écriture exécutée)",
                    details));
            }
        }

        foreach (var localOnly in comparison.LocalOnly)
        {
            var local = localOnly.Local;
            if (localOnly.KnownLinkMissingOnDevice)
            {
                items.Add(new KoboTransferItem(
                    KindLinkMissing,
                    local.Id,
                    local.Title,
                    local.KoboContentId,
                    "Lien Kobo connu mais livre introuvable sur la liseuse — vérifier le fichier présent sur la liseuse",
                    [
                        $"ContentID connu : {local.KoboContentId}",
                        "Le lien existant est conservé tel quel (aucun relinkage automatique).",
                    ]));
            }
            else
            {
                var details = new List<string>();
                if (!string.IsNullOrWhiteSpace(local.Author))
                    details.Add($"Auteur : {local.Author}");
                if (!string.IsNullOrWhiteSpace(local.SeriesLabel))
                    details.Add($"Série : {local.SeriesLabel}");
                if (!string.IsNullOrWhiteSpace(local.Isbn))
                    details.Add($"ISBN : {local.Isbn}");
                items.Add(new KoboTransferItem(
                    KindLocalAbsent,
                    local.Id,
                    local.Title,
                    "",
                    "Livre local absent de la liseuse — transfert à préparer (aucun envoi effectué)",
                    details));
            }
        }

        foreach (var device in comparison.DeviceOnly)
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
            items.Add(new KoboTransferItem(
                KindDeviceOnly,
                0,
                device.Title,
                device.ContentId,
                "Présent uniquement sur la liseuse — aucune association locale",
                details));
        }

        return new KoboTransferPlan(DisclaimerText, items);
    }
}
