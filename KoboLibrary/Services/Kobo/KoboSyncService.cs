using System.IO;
using KoboLibrary.Data;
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
    string Message,
    KoboCatalogReadResult? Catalog = null,
    KoboLibraryComparison? Comparison = null,
    KoboTransferPlan? TransferPlan = null);

/// <summary>Résultat d'une association manuelle locale d'un ouvrage vers un
/// livre de la liseuse (écriture locale uniquement — jamais sur la liseuse).</summary>
public sealed record KoboManualLinkResult(bool Success, string Message);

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
    private readonly KoboCatalogService _catalog;
    private readonly KoboFileSyncService _fileSync;
    private readonly KoboMetadataCoverSyncService _metadataCoverSync;

    public KoboSyncService(
        KoboDeviceDetector detector,
        KoboConnectionManager connections,
        KoboDatabaseInspector inspector,
        KoboSchemaAdapter schemaAdapter,
        KoboBackupService backupService,
        KoboReadingDataImporter importer,
        KoboSyncRepository local,
        KoboSyncHistoryService history,
        Services.LibraryService library,
        IKoboReplacementWriter? metadataWriter = null)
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
        _catalog = new KoboCatalogService(connections);
        _fileSync = new KoboFileSyncService(connections);
        var journal = new KoboWriteJournalRepository(new LibraryDatabase(library.DatabasePath));
        _metadataCoverSync = new KoboMetadataCoverSyncService(
            connections,
            metadataWriter ?? new KoboReplacementWriter(connections, backupService, journal),
            backupService);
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

            // Catalogue classifié lu AVANT l'import : seuls les livres dont le
            // fichier physique est confirmé peuvent être associés
            // automatiquement ; les références sans fichier local, fichiers
            // introuvables et entrées indéterminées restent importés
            // (progression/annotations conservées) sans auto-association.
            var catalog = _catalog.ReadCatalog(device, schema);
            var import = _importer.Import(device, schema, _local, _library.Books.GetAll(), catalog);
            var now = DateTime.UtcNow.ToString("O");
            var conflictMessages = new List<string>(import.Conflicts);
            var staleLinkNotes = new List<string>();

            // ContentID encore présents sur la liseuse (livres et contenus
            // techniques) : sert à distinguer un lien vivant d'un lien obsolète.
            var catalogContentIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in catalog.Books)
                catalogContentIds.Add(entry.ContentId);
            foreach (var technical in catalog.Technical)
                catalogContentIds.Add(technical.ContentId);

            // État de synchronisation des ouvrages liés (badge ⟳ Kobo).
            // L'identifiant Kobo connu est JAMAIS relinké tant qu'il existe sur
            // la liseuse : un identifiant différent proposé = conflit de lien,
            // présenté à l'utilisateur — la valeur existante est conservée.
            // En revanche un lien obsolète (ContentID absent de la liseuse :
            // livres supprimés/déplacés/recopiés sous un autre chemin) peut
            // être remplacé par le lien à preuve forte de l'import (fichier
            // identique vérifié par SHA-256), sinon la progression ne pourrait
            // jamais être rattachée à nouveau.
            var warnings = import.Warnings.Count;
            foreach (var book in _library.Books.GetAll())
            {
                if (import.AutoLinks.TryGetValue(book.Id, out var contentId))
                {
                    if (!string.IsNullOrWhiteSpace(book.KoboContentId) &&
                        !string.Equals(book.KoboContentId, contentId, StringComparison.Ordinal))
                    {
                        // Seule une preuve d'identité binaire (fichier local
                        // identique au fichier physique de la liseuse) peut
                        // remplacer un lien connu — et uniquement si l'ancien
                        // ContentID n'existe plus du tout sur la liseuse.
                        var strongIdentity = import.BinaryIdentityBookIds?.Contains(book.Id) == true;
                        var knownLinkPresent = catalogContentIds.Contains(book.KoboContentId);
                        if (!(strongIdentity && !knownLinkPresent))
                        {
                            var reason = $"un identifiant Kobo différent est déjà connu pour cet ouvrage " +
                                $"({book.KoboContentId}) — lien conservé, association à vérifier";
                            _local.RecordConflict(new KoboSyncConflict(
                                0, contentId, book.Id, KoboConflictKinds.Link, book.Title,
                                book.KoboContentId, contentId, "", "", reason, now, Resolved: false));
                            conflictMessages.Add($"« {book.Title} » : {reason}.");
                            continue;
                        }

                        staleLinkNotes.Add(
                            $"« {book.Title} » : lien obsolète remplacé « {book.KoboContentId} » → " +
                            $"« {contentId} » (l'ancien n'existe plus sur la liseuse ; fichier identique vérifié par SHA-256)");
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

            // Comparaison + préparation (lecture seule) sur le catalogue classifié.
            var localBooks = _library.Books.GetAll();
            var comparison = KoboLibraryComparisonService.Compare(localBooks, catalog.Books);
            var transferPlan = KoboTransferPlanner.Build(localBooks, catalog.Books, comparison);
            warnings += catalog.Warnings.Count;

            var suggestionCount = import.Suggestions
                .Select(s => (s.LocalBookId, s.DeviceContentId))
                .Concat(comparison.Suggestions.Select(s => (s.LocalBookId, s.DeviceContentId)))
                .Distinct()
                .Count();
            var details =
                $"Schéma : {assessment.Status} ({assessment.Family}, DbVersion {schema.DbVersion?.ToString() ?? "?"}) · " +
                $" WAL : {(schema.WalSidecarFiles.Count > 0 ? string.Join(", ", schema.WalSidecarFiles.Select(Path.GetFileName)) : "aucun")} · " +
                $"{import.ReadingStates} état(s) de lecture, {import.Annotations} annotation(s), {import.Words} mot(s), " +
                $"{import.AutoLinks.Count} lien(s) automatique(s), {suggestionCount} suggestion(s) · " +
                $"Catalogue liseuse : {catalog.PhysicalCount} fichier(s) physique(s) réel(s) (source du comptage), " +
                $"{catalog.MatchedCount} entrée(s) de base reliée(s) à un fichier (reconnues Nickel), " +
                $"{catalog.UnindexedCount} fichier(s) non indexé(s) (intégration Nickel non encore constatée), " +
                $"{catalog.OrphanedCount} entrée(s) orpheline(s) sans fichier physique, " +
                $"{catalog.RemoteCount} référence(s) distante(s)/sans chemin " +
                $"({catalog.RemoteOrNotDownloadedCount} non téléchargée(s) établie(s)), " +
                $"{catalog.Technical.Count} contenu(s) technique(s)/interne(s) exclu(s) · " +
                $"associés {comparison.Matched.Count}, liens non physiques {comparison.MatchedNonPhysicalList.Count}, " +
                $"locaux seuls {comparison.LocalOnly.Count}, liseuse seule {comparison.DeviceOnly.Count}, " +
                $"références non liées {comparison.ReferenceOnlyList.Count}, incertains {comparison.UncertainDeviceList.Count}, " +
                $"à préparer {transferPlan.Items.Count}.";
            if (import.Warnings.Count > 0)
                details += " Avertissements : " + string.Join(" ; ", import.Warnings);
            if (catalog.Warnings.Count > 0)
                details += " Catalogue : " + string.Join(" ; ", catalog.Warnings);
            if (conflictMessages.Count > 0)
                details += " Conflits : " + string.Join(" ; ", conflictMessages);
            if (staleLinkNotes.Count > 0)
                details += " Liens mis à jour : " + string.Join(" ; ", staleLinkNotes);

            _history.AddEntry(device.DisplayLabel, "diagnostic+import",
                warnings > 0 || conflictMessages.Count > 0 ? "warning" : "success", startedAt, now, details);

            return new KoboSyncResult(true, device, schema, assessment, import, conflictMessages, details,
                catalog, comparison, transferPlan);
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

    /// <summary>Liste des sauvegardes PC existantes (lecture seule du dossier).</summary>
    public IReadOnlyList<KoboBackupEntry> GetBackups() => _backupService.ListBackups();

    /// <summary>Construit le plan de placement physique (aucune écriture) à
    /// partir des livres locaux et du catalogue classifié de la liseuse.</summary>
    public KoboPlacementPlan BuildSyncPlan(
        IReadOnlyList<Book> localBooks,
        KoboCatalogReadResult? catalog,
        KoboDeviceInfo device)
        => catalog is null
            ? KoboPlacement.Build(localBooks, [], device)
            : KoboPlacement.Build(localBooks, catalog, device);

    /// <summary>Plan (lecture seule) des mises à jour de métadonnées et de
    /// couverture pour les livres déjà présents sur la liseuse.</summary>
    public KoboMetadataUpdatePlan BuildMetadataUpdatePlan(
        KoboDeviceInfo device,
        IReadOnlyList<Book> localBooks,
        KoboCatalogReadResult catalog)
        => _metadataCoverSync.BuildPlan(device, localBooks, catalog);

    /// <summary>Applique les mises à jour de métadonnées/couverture des livres
    /// déjà présents (writer de remplacement contrôlé + EPUB + caches Kobo,
    /// avec sauvegardes vérifiées). Journalise dans l'historique local.</summary>
    public KoboMetadataSyncResult SynchronizeMetadataAndCovers(
        KoboDeviceInfo device,
        KoboMetadataUpdatePlan plan,
        IProgress<KoboMetadataSyncProgress>? progress = null)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        var result = _metadataCoverSync.Apply(device, plan, progress);
        var details =
            $"Métadonnées et couvertures : {result.Items.Count} livre(s) traité(s) — " +
            $"{result.MetadataUpdatedCount} base Kobo, {result.EpubUpdatedCount} EPUB, " +
            $"{result.CoverUpdatedCount} cache(s) couverture, {result.FailedCount} échec(s).";
        foreach (var item in result.Items)
            details += $" « {item.Title} » : {(item.Success ? "ok" : "échec")} — {item.Message}.";
        try
        {
            _history.AddEntry(device.DisplayLabel, "métadonnées+couvertures",
                result.FailedCount > 0 ? "warning" : "success",
                startedAt, DateTime.UtcNow.ToString("O"), details);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            // Historique local indisponible : le résultat détaillé reste retourné.
        }
        return result;
    }

    /// <summary>Intègre les métadonnées et la couverture locales dans les EPUB
    /// qui viennent d'être copiés sur la liseuse (avant le scan Nickel).</summary>
    public KoboMetadataSyncResult EmbedMetadataInNewFiles(IReadOnlyList<KoboFileSyncItemResult> copiedItems)
        => _metadataCoverSync.EmbedInNewFiles(copiedItems);

    /// <summary>Exécute l'ENVOI des nouveaux fichiers uniquement (copie sur le
    /// volume, aucune écriture dans KoboReader.sqlite ; Nickel importera au
    /// prochain scan USB). Les entrées ambigües/probables/conflictuelles ne
    /// sont jamais exécutées ; les livres déjà présents ne sont jamais déplacés.
    /// Journalise dans l'historique local.</summary>
    public KoboFileSyncResult SynchronizeBooks(
        KoboPlacementPlan plan,
        KoboDeviceInfo device,
        IProgress<KoboFileSyncProgress>? progress = null)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        var result = _fileSync.Synchronize(plan, device, progress);
        var details = $"Envoi de fichiers : {result.CopiedCount} copié(s) et vérifié(s) (taille + SHA-256), " +
                      $"{result.FailedCount} échec(s) sur {plan.ExecutableCount} planifié(s). " +
                      $"Nouveaux {plan.NewCount}, déjà présents {plan.AlreadyPresentBinaryCount}, " +
                      $"contenus identiques {plan.AlreadyPresentStructuralCount}, " +
                      $"correspondances probables {plan.ProbableMatchCount}, ambigus {plan.AmbiguousCount}, " +
                      $"conflits {plan.ConflictCount}, impossibles {plan.ImpossibleCount}. " +
                      "Copié sur la liseuse ≠ intégré par Nickel : intégration Nickel non encore constatée " +
                      "(à vérifier par un nouveau diagnostic après déconnexion/reconnexion). " +
                      "Aucune écriture dans KoboReader.sqlite.";
        foreach (var item in result.Items)
        {
            if (item.Success && item.Kind == KoboPlacementKind.NewToSend)
                details += $" Copié : « {item.Book.Title} » → {item.DestinationPath} " +
                           $"(SHA-256 {item.Sha256}, {item.SizeBytes} octets ; intégration Nickel non encore constatée).";
            else if (!item.Success)
                details += $" Échec : « {item.Book.Title} » — {item.Message}.";
        }
        _history.AddEntry(device.DisplayLabel, "envoi-fichiers",
            result.FailedCount == 0 ? "success" : "error", startedAt, DateTime.UtcNow.ToString("O"), details);
        return result;
    }

    /// <summary>Vérifie une sauvegarde existante (manifeste, SHA-256, intégrité
    /// sur copie temporaire) sans modifier l'original ; journalise le résultat.</summary>
    public KoboBackupVerification VerifyBackup(string backupPath)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        var (exists, manifestOk, integrityOk, message) = _backupService.VerifyBackup(backupPath);
        var verification = new KoboBackupVerification(exists, manifestOk, manifestOk, integrityOk, false, message, backupPath);
        _history.AddEntry("PC (sauvegardes)", "vérification-sauvegarde",
            exists && manifestOk && integrityOk ? "success" : "warning", startedAt, DateTime.UtcNow.ToString("O"), message);
        return verification;
    }

    /// <summary>Vérifie une sauvegarde puis teste sa restauration sur une copie
    /// temporaire PC (jamais sur la liseuse, jamais sur l'original) ; journalise.</summary>
    public KoboBackupVerification TestRestoreBackup(string backupPath)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        var verification = _backupService.VerifyBackupWithRestoreTest(backupPath);
        var ok = verification.Exists && verification.ManifestOk && verification.ShaOk &&
                 verification.IntegrityOk && verification.RestoreTestOk;
        _history.AddEntry("PC (restauration test)", "test-restauration",
            ok ? "success" : "warning", startedAt, DateTime.UtcNow.ToString("O"), verification.Message);
        return verification;
    }

    /// <summary>Association MANUELLE et EXPLICITE d'un ouvrage local à un livre
    /// de la liseuse : écrit uniquement dans la bibliothèque locale (jamais sur
    /// la liseuse). Refus conservateur si un identifiant Kobo différent est
    /// déjà connu (règle « identifiant connu jamais relinké ») ou si le
    /// ContentID n'existe pas sur la liseuse. Journalisé dans l'historique.</summary>
    public KoboManualLinkResult LinkBookManually(long bookId, string contentId, KoboDeviceInfo device)
    {
        var startedAt = DateTime.UtcNow.ToString("O");
        try
        {
            var book = _library.Books.GetAll().FirstOrDefault(b => b.Id == bookId);
            if (book is null)
                return FailLink(startedAt, device, bookId, "ouvrage local introuvable — association refusée.");
            if (string.IsNullOrWhiteSpace(contentId))
                return FailLink(startedAt, device, bookId, "identifiant Kobo vide — association refusée.");
            if (!string.IsNullOrWhiteSpace(book.KoboContentId))
            {
                if (string.Equals(book.KoboContentId, contentId, StringComparison.Ordinal))
                {
                    var already = $"« {book.Title} » est déjà associé à {contentId}.";
                    _history.AddEntry(device.DisplayLabel, "association-manuelle", "success",
                        startedAt, DateTime.UtcNow.ToString("O"), already);
                    return new KoboManualLinkResult(true, already);
                }
                return FailLink(startedAt, device, bookId,
                    $"« {book.Title} » possède déjà un identifiant Kobo connu ({book.KoboContentId}) — " +
                    "le lien existant est conservé, aucun relinkage automatique ni manuel n'écrase un lien connu.");
            }

            var schema = _inspector.Inspect(device);
            if (!schema.IntegrityOk)
                return FailLink(startedAt, device, bookId,
                    $"intégrité de la base de la liseuse en échec ({schema.IntegrityMessage}) — association refusée.");
            var catalog = _catalog.ReadCatalog(device, schema);
            var deviceBook = catalog.Books.FirstOrDefault(b => string.Equals(b.ContentId, contentId, StringComparison.Ordinal));
            if (deviceBook is null)
            {
                return FailLink(startedAt, device, bookId,
                    $"le livre {contentId} n'existe pas sur la liseuse « {device.DisplayLabel} » — association refusée.");
            }
            if (deviceBook.Status != KoboCatalogItemStatus.PresentOnDevice)
            {
                return FailLink(startedAt, device, bookId,
                    $"l'entrée {contentId} n'est pas un livre physiquement présent sur la liseuse " +
                    $"({deviceBook.StatusLabel} : {deviceBook.StatusDetail}) — association refusée " +
                    "(une référence sans fichier local ou introuvable ne constitue pas un EPUB installé).");
            }

            var now = DateTime.UtcNow.ToString("O");
            _local.SetBookKoboInfo(book.Id, contentId, KoboSyncStates.Synced, device.DisplayLabel, now);
            var message = $"« {book.Title} » associé manuellement à « {deviceBook.Title} » ({contentId}) — " +
                          "bibliothèque locale uniquement, aucune écriture sur la liseuse.";
            _history.AddEntry(device.DisplayLabel, "association-manuelle", "success", startedAt, now, message);
            return new KoboManualLinkResult(true, message);
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            return FailLink(startedAt, device, bookId, ex.Message);
        }
        catch (KoboDeviceAccessException ex)
        {
            return FailLink(startedAt, device, bookId, ex.Message);
        }
        catch (Exception ex)
        {
            return FailLink(startedAt, device, bookId, $"association impossible : {ex.Message}");
        }
    }

    private KoboManualLinkResult FailLink(string startedAt, KoboDeviceInfo device, long bookId, string message)
    {
        try
        {
            _history.AddEntry(device.DisplayLabel, "association-manuelle", "error",
                startedAt, DateTime.UtcNow.ToString("O"), $"livre local #{bookId} : {message}");
        }
        catch
        {
            // Journal local indisponible : le refus reste retourné.
        }
        return new KoboManualLinkResult(false, message);
    }

    /// <summary>Écriture de métadonnées sur la liseuse — REFUSÉE en phase
    /// lecture seule. Sera implémentée après validation du rapport technique
    /// (sauvegarde vérifiée + intégrité avant/après + transactions + rollback).</summary>
    public void PushMetadata(Book book, KoboDeviceInfo device) =>
        throw new NotSupportedException(
            "Phase lecture seule : l'écriture sur la liseuse sera activée après validation du rapport de schéma.");
}
