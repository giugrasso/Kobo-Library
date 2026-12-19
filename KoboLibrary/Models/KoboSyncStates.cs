namespace KoboLibrary.Models;

/// <summary>
/// États de synchronisation Kobo d'un ouvrage (colonne Books.kobo_sync_state,
/// migration v7). Volontairement des chaînes : la base reste lisible à la main.
/// </summary>
public static class KoboSyncStates
{
    /// <summary>Non synchronisé (jamais vu sur une liseuse).</summary>
    public const string None = "none";

    /// <summary>En attente (lié à un livre de liseuse, opération prévue).</summary>
    public const string Pending = "pending";

    /// <summary>Synchronisation en cours.</summary>
    public const string Syncing = "syncing";

    /// <summary>Synchronisé sans réserve.</summary>
    public const string Synced = "synced";

    /// <summary>Synchronisé avec avertissement (voir historique).</summary>
    public const string SyncedWithWarning = "synced_warning";

    /// <summary>Erreur de synchronisation (voir historique).</summary>
    public const string Error = "error";

    /// <summary>Libellé français affiché dans l'interface.</summary>
    public static string ToFrench(string state) => state switch
    {
        Pending => "En attente",
        Syncing => "Synchronisation en cours",
        Synced => "Synchronisé",
        SyncedWithWarning => "Synchronisé avec avertissement",
        Error => "Erreur de synchronisation",
        _ => "Non synchronisé",
    };

    /// <summary>Symbole affiché sur la vignette (badge ⟳ Kobo).</summary>
    public static string ToSymbol(string state) => state switch
    {
        Pending => "⏳",
        Syncing => "⟳",
        Synced => "✓",
        SyncedWithWarning => "⚠",
        Error => "✗",
        _ => "",
    };
}
