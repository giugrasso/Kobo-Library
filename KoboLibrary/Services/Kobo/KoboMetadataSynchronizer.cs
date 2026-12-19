using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Écriture des métadonnées vers la liseuse (table content) — PHASE ÉCRITURE,
/// pas encore activée. Sera implémentée après validation du rapport technique
/// de schéma, avec obligatoirement : sauvegarde datée et vérifiée
/// (<see cref="KoboBackupService"/>), contrôle d'intégrité avant/après,
/// transaction avec rollback, détection de déconnexion, et comparaison
/// préalable (jamais d'écrasement automatique d'une donnée utilisateur en
/// cas de conflit).
/// </summary>
public sealed class KoboMetadataSynchronizer
{
    /// <summary>Propulse les métadonnées locales d'un ouvrage vers la liseuse.</summary>
    public void Push(Book book, KoboDeviceInfo device) =>
        throw new NotSupportedException(
            "Phase lecture seule : l'écriture des métadonnées sur la liseuse sera activée " +
            "après validation du rapport de schéma (voir docs/kobo-rapport-schema.md).");
}
