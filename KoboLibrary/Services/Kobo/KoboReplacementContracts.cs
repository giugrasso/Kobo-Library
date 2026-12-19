using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Requête de remplacement contrôlé des métadonnées d'un ouvrage
/// (lot A étendu au fichier de remplacement indépendant).</summary>
public sealed record KoboReplacementRequest(Book Book, KoboDeviceInfo Device);

/// <summary>Codes de refus stables du writer de remplacement (le message
/// français détaillé reste dans <see cref="KoboReplacementOutcome.Message"/>).</summary>
public static class KoboReplacementFailureCodes
{
    public const string InvalidRequest = "requete-invalide";
    public const string InvalidPath = "chemin-invalide";
    public const string TargetMissing = "cible-absente";
    public const string TargetAccess = "cible-inaccessible";
    public const string Sidecars = "sidecars-presents";
    public const string Schema = "schema-incompatible";
    public const string Integrity = "integrite-en-echec";
    public const string Snapshot = "snapshots-instantanes";
    public const string Holder = "detenteur-windows";
    public const string ContentMissing = "contenu-introuvable";
    public const string IsbnMismatch = "isbn-different";
    public const string Backup = "sauvegarde-invalide";
    public const string Manifest = "manifeste-absent";
    public const string Volume = "volume-different";
    public const string WorkCopy = "copie-travail";
    public const string TargetChanged = "cible-modifiee";
    public const string Update = "mise-a-jour";
    public const string MoveFailed = "remplacement-refuse";
    public const string PostVerification = "verification-apres";
    public const string Unexpected = "erreur-inattendue";
}

/// <summary>Résultat détaillé d'une tentative de remplacement contrôlé.
/// <see cref="Steps"/> et le message du lot journalisé contiennent la trace
/// complète des étapes exécutées et, en cas de refus, le motif et l'étape.</summary>
public sealed record KoboReplacementOutcome(
    bool Success,
    string SyncId,
    string Message,
    IReadOnlyList<string> ModifiedColumns,
    IReadOnlyList<string> Steps,
    string? BackupPath,
    string? FailureCode,
    string? FailureStep);

/// <summary>Interface du writer de remplacement — destinée à une couche MVVM
/// (ViewModel → service), jamais à un accès direct de la vue. Le writer n'est
/// câblé sur aucune interface de l'application et DeviceWritesAllowed reste
/// false : l'implémentation ne vaut pas autorisation d'écriture réelle.</summary>
public interface IKoboReplacementWriter
{
    KoboReplacementOutcome ReplaceMetadata(KoboReplacementRequest request);
}

/// <summary>Contexte passé au crochet de test interne (jamais renseigné par
/// l'application ; visible de KoboLibrary.Tests via InternalsVisibleTo).</summary>
internal sealed record KoboReplacementHookContext(
    string Stage,
    string TargetPath,
    string? BackupPath,
    string? WorkingPath,
    KoboDeviceInfo Device);
