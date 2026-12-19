using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Écriture des couvertures vers la liseuse — PHASE ÉCRITURE, pas encore
/// activée. Attention documentée : modifier la base ne garantit PAS que la
/// liseuse rafraîchira l'affichage (caches/miniatures .kobo-images,
/// indexation propres au firmware) — le rôle de chaque cache devra être
/// identifié avant toute modification. Obligations identiques à
/// <see cref="KoboMetadataSynchronizer"/> : sauvegarde vérifiée, intégrité
/// avant/après, transaction, déconnexion, comparaison préalable.
/// </summary>
public sealed class KoboCoverSynchronizer
{
    /// <summary>Applique la couverture locale d'un ouvrage sur la liseuse.</summary>
    public void Push(Book book, KoboDeviceInfo device) =>
        throw new NotSupportedException(
            "Phase lecture seule : l'écriture des couvertures sur la liseuse sera activée " +
            "après validation du rapport de schéma et l'identification des caches (voir docs/kobo-rapport-schema.md).");
}
