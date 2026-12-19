using System.IO;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Résultat d'une opération de synchronisation (diagnostic + import
/// des données de lecture, phase lecture seule). <see cref="Conflicts"/>
/// décrit en français les conflits détectés — jamais résolus
/// automatiquement, présentés à l'utilisateur.</summary>
public sealed record KoboSyncResult(
    bool Success,
    KoboDeviceInfo? Device,
    KoboSchemaReport? Schema,
    KoboSchemaAssessment? Assessment,
    KoboImportReport? Import,
    IReadOnlyList<string> Conflicts,
    string Message);

/// <summary>
/// Orchestration de la synchronisation Kobo — SEULE porte d'entrée pour
/// l'interface (l'UI n'exécute jamais de SQL sur la base de la liseuse).
/// Phase courante : LECTURE SEULE. Toute tentative d'écriture sur la liseuse
/// est refusée explicitement jusqu'à validation du rapport technique de schéma.
/// Chaque opération : vérifie la présence du périphérique, ouvre sa propre
/// connexion (jamais conservée), journalise dans l'historique local, et
/// interrompt proprement en cas de déconnexion ou d'erreur.
/// </summary>
public sealed class KoboSyncService
{
    private readonly KoboDeviceDetector _detector;
    private readonly KoboConnectionManager _connections;
    private readonly KoboDatabaseInspector _inspector;
    private readonly KoboSchemaAdapter _schemaAdapter;
    private readonly KoboBackupService _backupService;
    private readonly KoboReadingDataImporter _importer;
    private readonly KoboSyncRepository _local;
    private readonly KoboSyncHistoryService _history;
    private readonly Services.LibraryService _library;

    public KoboSyncService(
        KoboDeviceDetector detector,
        KoboConnectionManager connections,
        KoboDatabaseInspector inspector,
        KoboSchemaAdapter schemaAdapter,
        KoboBackupService backupService,
        KoboReadingDataImporter importer,
        KoboSyncRepository local,
        KoboSyncHistoryService history,
        Services.LibraryService library)
    {
        _detector = detector;
        _connections = connections;
        _inspector = inspector;
        _schemaAdapter = schemaAdapter;
        _backupService = backupService;
        _importer = importer;
        _local = local;
        _history = history;
        _library = library;
    }

    /// <summary>Inventaire des liseuses branchées.</summary>
    public IReadOnlyList<KoboDeviceInfo> DetectDevices() => _detector.Detect();

    /// <summary>Diagnostic complet EN LECTURE SEULE : inspection du schéma,
    /// évaluation de compatibilité, puis import des données de lecture si le
    /// schéma est exploitable. Journalise dans l'historique. Ne lève jamais :
    /// le résultat porte le succès et le message en français.</summary>
    public KoboSyncResult RunReadOnlySync(KoboDeviceInfo device)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        try
        {
            var schema = _inspector.Inspect(device);
            var assessment = _schemaAdapter.Assess(schema);

            if (!schema.IntegrityOk)
            {
                var message = $"Contrôle d'intégrité en échec ({schema.IntegrityMessage}) — opération refusée, aucune écriture n'est possible sur cette base.";
                _history.AddEntry(device.DisplayLabel, "diagnostic", "error", startedAt, DateTime.UtcNow.ToString("O"), message);
                return new KoboSyncResult(false, device, schema, assessment, null, Array.Empty<string>(), message);
            }

            if (assessment.Status == KoboSchemaStatus.Unknown || assessment.Status == KoboSchemaStatus.Incompatible)
            {
                _history.AddEntry(device.DisplayLabel, "diagnostic", "error", startedAt, DateTime.UtcNow.ToString("O"), assessment.Explanation);
                return new KoboSyncResult(false, device, schema, assessment, null, Array.Empty<string>(), assessment.Explanation);
            }

            var import = _importer.Import(device, schema, _local, _library.Books.GetAll());
            var now = DateTime.UtcNow.ToString("O");
            var conflictMessages = new List<string>(import.Conflicts);

            // État de synchronisation des ouvrages liés (badge ⟳ Kobo).
            // L'identifiant Kobo connu est JAMAIS relinké : un identifiant
            // différent proposé = conflit de lien, présenté à l'utilisateur —
            // la valeur existante est conservée.
            var warnings = import.Warnings.Count;
            foreach (var book in _library.Books.GetAll())
            {
                if (import.AutoLinks.TryGetValue(book.Id, out var contentId))
                {
                    if (!string.IsNullOrWhiteSpace(book.KoboContentId) &&
                        !string.Equals(book.KoboContentId, contentId, StringComparison.Ordinal))
                    {
                        var reason = $"un identifiant Kobo différent est déjà connu pour cet ouvrage " +
                            $"({book.KoboContentId}) — lien conservé, association à vérifier";
                        _local.RecordConflict(new KoboSyncConflict(
                            0, contentId, book.Id, KoboConflictKinds.Link, book.Title,
                            book.KoboContentId, contentId, "", "", reason, now, Resolved: false));
                        conflictMessages.Add($"« {book.Title} » : {reason}.");
                        continue;
                    }

                    var hasIssues = warnings > 0 || conflictMessages.Count > 0;
                    _local.SetBookKoboInfo(book.Id, contentId,
                        hasIssues ? KoboSyncStates.SyncedWithWarning : KoboSyncStates.Synced,
                        device.DisplayLabel, now);
                    book.KoboContentId = contentId;
                    book.KoboSyncState = hasIssues ? KoboSyncStates.SyncedWithWarning : KoboSyncStates.Synced;
                    book.KoboDeviceLabel = device.DisplayLabel;
                    book.KoboLastSync = now;
                }
            }

            var details =
                $"Schéma : {assessment.Status} ({assessment.Family}, DbVersion {schema.DbVersion?.ToString() ?? "?"}) · " +
                $" WAL : {(schema.WalSidecarFiles.Count > 0 ? string.Join(", ", schema.WalSidecarFiles.Select(Path.GetFileName)) : "aucun")} · " +
                $"{import.ReadingStates} état(s) de lecture, {import.Annotations} annotation(s), {import.Words} mot(s), " +
                $"{import.AutoLinks.Count} lien(s) automatique(s), {import.Suggestions.Count} suggestion(s).";
            if (warnings > 0)
                details += " Avertissements : " + string.Join(" ; ", import.Warnings);
            if (conflictMessages.Count > 0)
                details += " Conflits : " + string.Join(" ; ", conflictMessages);

            _history.AddEntry(device.DisplayLabel, "diagnostic+import",
                warnings > 0 || conflictMessages.Count > 0 ? "warning" : "success", startedAt, now, details);

            return new KoboSyncResult(true, device, schema, assessment, import, conflictMessages, details);
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            _history.AddEntry(device.DisplayLabel, "diagnostic", "error", startedAt, DateTime.UtcNow.ToString("O"), ex.Message);
            return new KoboSyncResult(false, device, null, null, null, Array.Empty<string>(), ex.Message);
        }
        catch (KoboDeviceAccessException ex)
        {
            _history.AddEntry(device.DisplayLabel, "diagnostic", "error", startedAt, DateTime.UtcNow.ToString("O"), ex.Message);
            return new KoboSyncResult(false, device, null, null, null, Array.Empty<string>(), ex.Message);
        }
        catch (Exception ex)
        {
            var message = $"Échec du diagnostic : {ex.Message}";
            _history.AddEntry(device.DisplayLabel, "diagnostic", "error", startedAt, DateTime.UtcNow.ToString("O"), message);
            return new KoboSyncResult(false, device, null, null, null, Array.Empty<string>(), message);
        }
    }

    /// <summary>Crée une sauvegarde datée et vérifiée de la base de la
    /// liseuse (jamais requise pour la lecture seule, indispensable avant
    /// toute écriture future). Journalisée dans l'historique.</summary>
    public KoboBackupResult CreateVerifiedBackup(KoboDeviceInfo device)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        var result = _backupService.CreateVerifiedBackup(device);
        _history.AddEntry(device.DisplayLabel, "sauvegarde",
            result.Success ? "success" : "error", startedAt, DateTime.UtcNow.ToString("O"), result.Message);
        return result;
    }

    /// <summary>Écriture de métadonnées sur la liseuse — REFUSÉE en phase
    /// lecture seule. Sera implémentée après validation du rapport technique
    /// (sauvegarde vérifiée + intégrité avant/après + transactions + rollback).</summary>
    public void PushMetadata(Book book, KoboDeviceInfo device) =>
        throw new NotSupportedException(
            "Phase lecture seule : l'écriture sur la liseuse sera activée après validation du rapport de schéma.");
}
