using System.Globalization;
using System.IO;
using KoboLibrary.Models;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Writer de REMPLACEMENT CONTRÔLÉ (Phase 2) : prépare les métadonnées
/// bibliographiques sur une copie de travail indépendante, consolide son WAL,
/// puis remplace le fichier cible par un unique File.Move(overwrite:true)
/// après diagnostics conservateurs. NE REMPLACE PAS l'écriture directe du
/// lot A : <see cref="KoboContentWriter"/> reste le mécanisme direct non
/// activé ; ce writer applique l'architecture de
/// docs/kobo-validation-remplacement.md (ReadWrite sans écriture, snapshots
/// stables, refus sidecars/détenteur Windows, sauvegarde vérifiée, aucun
/// renommage/suppression préalables, vérification après remplacement).
///
/// <para>IMPORTANT : ce service n'est câblé sur AUCUNE interface et
/// DeviceWritesAllowed reste false. Il est exercé uniquement par les tests
/// synthétiques ; son implémentation ne vaut pas autorisation d'écriture sur
/// une liseuse réelle.</para>
/// </summary>
public sealed class KoboReplacementWriter : IKoboReplacementWriter
{
    /// <summary>Liste blanche unique des colonnes modifiables (même liste que
    /// le lot A : Title, Attribution, Series, SeriesNumber).</summary>
    public static readonly IReadOnlyList<string> AllowedColumns = KoboContentWriter.AllowedColumns;

    private static readonly SemaphoreSlim Serial = new(1, 1);

    private readonly KoboConnectionManager _connections;
    private readonly KoboBackupService _backup;
    private readonly KoboWriteJournalRepository _journal;
    private readonly KoboDatabaseInspector _inspector;
    private readonly KoboSchemaAdapter _schemaAdapter;

    /// <summary>Délai entre les deux snapshots de stabilité (défaut 1 s,
    /// comme recommandé par le rapport de validation). Réglable pour les tests.</summary>
    public TimeSpan SnapshotStabilityDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Crochet de test interne (jamais renseigné par l'application).</summary>
    internal Action<KoboReplacementHookContext>? StageHook { get; set; }

    /// <summary>Override de test interne pour le contrôle de volume (jamais
    /// renseigné par l'application ; permet de simuler un volume différent sans
    /// second volume local réel).</summary>
    internal Func<string, string, bool>? SameVolumeOverride { get; set; }

    public KoboReplacementWriter(
        KoboConnectionManager connections,
        KoboBackupService backup,
        KoboWriteJournalRepository journal,
        KoboSchemaAdapter? schemaAdapter = null,
        KoboDatabaseInspector? inspector = null)
    {
        _connections = connections;
        _backup = backup;
        _journal = journal;
        _schemaAdapter = schemaAdapter ?? new KoboSchemaAdapter();
        _inspector = inspector ?? new KoboDatabaseInspector(connections);
    }

    private sealed record ColumnChange(string Column, string OldValue, string NewValue);

    private sealed record ContentRowState(bool Found, Dictionary<string, string> Values)
    {
        public string Get(string column) =>
            Values.TryGetValue(column, out var value) ? value : "";
    }

    public KoboReplacementOutcome ReplaceMetadata(KoboReplacementRequest request)
    {
        Serial.Wait();
        var syncId = Guid.NewGuid().ToString("N");
        var steps = new List<string>();
        string deviceLabel = "appareil inconnu";
        string targetPath = "";
        string? backupPath = null;
        string? workingPath = null;
        int dbVersion = 0;
        string integrityBefore = "";
        bool moved = false;

        void Trace(string text) => steps.Add($"{steps.Count + 1}. {text}");

        KoboReplacementOutcome Fail(string code, string step, string message)
        {
            steps.Add($"REFUS [{code}] ({step}) : {message}");
            var fullMessage = $"Refus ({step}) : {message}";
            var warning = "";
            try
            {
                _journal.StartBatch(syncId, deviceLabel, dbVersion);
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Failed,
                    $"{fullMessage} | Étapes : {string.Join(" ; ", steps)}",
                    integrityBefore, "");
            }
            catch (Exception ex)
            {
                warning = $" — AVIS : journalisation locale impossible ({PremiereLigne(ex.Message)}).";
            }
            return new KoboReplacementOutcome(false, syncId, fullMessage + warning,
                [], steps.ToList(), backupPath, code, step);
        }

        void Hook(string stage)
        {
            if (StageHook is null || request is null) return;
            StageHook(new KoboReplacementHookContext(stage, targetPath, backupPath, workingPath, request.Device));
        }

        bool IsSameVolume(string a, string b) =>
            SameVolumeOverride?.Invoke(a, b) ?? KoboWindowsFileGuard.SameVolume(a, b);

        try
        {
            // 1 — validation de la requête, du chemin et de l'existence de la cible
            if (request is null || request.Book is null || request.Device is null)
            {
                return Fail(KoboReplacementFailureCodes.InvalidRequest, "validation-requete",
                    "requête invalide : livre et périphérique sont obligatoires.");
            }

            try { deviceLabel = request.Device.DisplayLabel; }
            catch { deviceLabel = "appareil inconnu"; }

            var book = request.Book;
            var device = request.Device;
            targetPath = device.DatabasePath ?? "";

            if (string.IsNullOrWhiteSpace(targetPath) || !Path.IsPathFullyQualified(targetPath))
            {
                Trace("Validation du chemin de la cible : échec (chemin vide ou non absolu).");
                return Fail(KoboReplacementFailureCodes.InvalidPath, "validation-chemin",
                    "le chemin de la base cible est vide ou n'est pas un chemin absolu.");
            }
            if (!File.Exists(targetPath))
            {
                Trace("Validation de l'existence de la cible : fichier absent.");
                return Fail(KoboReplacementFailureCodes.TargetMissing, "existence-cible",
                    $"la base cible est absente ou introuvable : {targetPath}");
            }
            if (string.IsNullOrWhiteSpace(book.KoboContentId))
            {
                Trace("Validation du livre : aucun ContentID Kobo.");
                return Fail(KoboReplacementFailureCodes.InvalidRequest, "validation-livre",
                    $"« {book.Title} » n'est lié à aucun livre de la liseuse — lien à établir d'abord.");
            }
            Trace($"Validation cible : chemin absolu, fichier présent ({new FileInfo(targetPath).Length} octets), ContentID renseigné.");

            // 2 — refus immédiat de tout sidecar -wal/-shm/-journal (avant toute ouverture SQLite)
            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                Trace("Refus : sidecars -wal/-shm/-journal présents sur la cible.");
                return Fail(KoboReplacementFailureCodes.Sidecars, "sidecars",
                    "la cible présente des fichiers -wal/-shm/-journal : base non fermée ou état WAL non consolidé — aucun remplacement.");
            }

            // 3 — fichier de travail sur le même volume que la cible (contrôle précoce)
            workingPath = targetPath + ".remplacement-" + syncId + ".tmp";
            if (File.Exists(workingPath))
            {
                workingPath = null;
                return Fail(KoboReplacementFailureCodes.WorkCopy, "copie-travail",
                    "un fichier temporaire de travail portant ce nom existe déjà.");
            }
            if (!IsSameVolume(targetPath, workingPath))
            {
                Trace("Refus : le fichier de travail ne serait pas sur le même volume que la cible.");
                return Fail(KoboReplacementFailureCodes.Volume, "volume",
                    "le fichier de travail doit être créé sur le même volume que la cible (remplacement atomique impossible autrement).");
            }

            // 4 — diagnostic schéma + intégrité en ReadWrite SANS écriture (jamais ReadOnly)
            KoboSchemaReport report;
            try
            {
                using var connection = _connections.OpenForDiagnostics(device);
                report = _inspector.Inspect(connection, device: null);
            }
            catch (KoboDeviceDisconnectedException ex)
            {
                Trace("Diagnostic : périphérique déconnecté.");
                return Fail(KoboReplacementFailureCodes.TargetMissing, "diagnostic", ex.Message);
            }
            catch (KoboDeviceAccessException ex)
            {
                Trace("Diagnostic : base cible inaccessible.");
                return Fail(KoboReplacementFailureCodes.TargetAccess, "diagnostic", ex.Message);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Trace("Diagnostic : base cible illisible ou corrompue.");
                return Fail(KoboReplacementFailureCodes.Integrity, "diagnostic",
                    "base cible illisible ou corrompue : " + PremiereLigne(ex.Message));
            }

            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                Trace("Refus : sidecars -wal/-shm/-journal apparus pendant le diagnostic.");
                return Fail(KoboReplacementFailureCodes.Sidecars, "diagnostic",
                    "des fichiers -wal/-shm/-journal sont apparus pendant le diagnostic — refus conservateur.");
            }

            var assessment = _schemaAdapter.Assess(report);
            if (assessment.Status != KoboSchemaStatus.Known)
            {
                Trace($"Refus : schéma {assessment.Status} — {assessment.Explanation}");
                return Fail(KoboReplacementFailureCodes.Schema, "schema", assessment.Explanation);
            }
            if (!report.IntegrityOk)
            {
                Trace($"Refus : intégrité SQLite en échec — {report.IntegrityMessage}");
                return Fail(KoboReplacementFailureCodes.Integrity, "integrite",
                    $"contrôle d'intégrité en échec ({report.IntegrityMessage}) — aucune écriture.");
            }
            if (report.DbVersion is null or <= 0)
            {
                Trace("Refus : version DbVersion absente ou invalide.");
                return Fail(KoboReplacementFailureCodes.Schema, "schema",
                    "version DbVersion absente ou invalide dans la base cible.");
            }
            dbVersion = report.DbVersion.Value;
            var journalMode = report.JournalMode ?? "";
            integrityBefore = "ok";
            Trace($"Diagnostic : schéma {assessment.Status} ({assessment.Family}, DbVersion {dbVersion}), intégrité ok, mode journal {journalMode}, aucun sidecar.");

            // 5 — deux snapshots stables (taille, SHA-256, identité, mtime, sidecars)
            var snap1 = KoboWindowsFileGuard.CaptureSnapshot(targetPath);
            if (!snap1.Exists || snap1.SidecarsPresent || snap1.Sha256.Length == 0 || snap1.Identity.Length == 0)
            {
                var motif = !snap1.Exists ? "cible absente"
                    : snap1.SidecarsPresent ? "sidecars -wal/-shm/-journal présents"
                    : "empreinte SHA-256 ou identité indisponible";
                Trace($"Refus au premier snapshot : {motif}.");
                return Fail(snap1.SidecarsPresent ? KoboReplacementFailureCodes.Sidecars : KoboReplacementFailureCodes.Snapshot,
                    "snapshots", $"premier snapshot impossible ({motif}).");
            }
            Trace($"Snapshot 1 : taille={snap1.Size}, SHA-256={Court(snap1.Sha256)}, identité={snap1.Identity}, mtime={snap1.LastWriteUtc:O}, sidecars=aucun.");
            Hook("snapshot-1");
            if (SnapshotStabilityDelay > TimeSpan.Zero)
                Thread.Sleep(SnapshotStabilityDelay);

            var snap2 = KoboWindowsFileGuard.CaptureSnapshot(targetPath);
            if (!snap2.Exists || snap2.SidecarsPresent || snap2.Sha256.Length == 0 || snap2.Identity.Length == 0)
            {
                var motif = !snap2.Exists ? "cible absente"
                    : snap2.SidecarsPresent ? "sidecars -wal/-shm/-journal présents"
                    : "empreinte SHA-256 ou identité indisponible";
                Trace($"Refus au second snapshot : {motif}.");
                return Fail(snap2.SidecarsPresent ? KoboReplacementFailureCodes.Sidecars : KoboReplacementFailureCodes.Snapshot,
                    "snapshots", $"second snapshot impossible ({motif}).");
            }
            if (!KoboWindowsFileGuard.SnapshotsEqual(snap1, snap2))
            {
                Trace("Refus : les deux snapshots diffèrent (taille/SHA-256/identité/mtime/sidecars).");
                return Fail(KoboReplacementFailureCodes.Snapshot, "snapshots",
                    "les deux snapshots consécutifs diffèrent (taille/SHA-256/identité/date de modification/sidecars) — cible instable, aucun remplacement.");
            }
            Trace($"Snapshot 2 stable : taille={snap2.Size}, SHA-256={Court(snap2.Sha256)}, identité={snap2.Identity}, mtime={snap2.LastWriteUtc:O}, sidecars=aucun.");

            // 6 — aucun détenteur Windows (Restart Manager + ouverture exclusive)
            if (!CheckNoWindowsHolder(targetPath, out var holderCode, out var holderMessage))
            {
                Trace("Refus détenteur Windows : " + holderMessage);
                return Fail(holderCode, "detenteur-windows", holderMessage);
            }
            Trace("Aucun détenteur Windows détecté (Restart Manager) et ouverture exclusive réussie.");

            // Vérification du livre et calcul des changements sur l'état cible
            ContentRowState targetRow;
            try
            {
                using var connection = _connections.OpenForDiagnostics(device);
                targetRow = ReadRowState(connection, book.KoboContentId);
            }
            catch (KoboDeviceDisconnectedException ex)
            {
                return Fail(KoboReplacementFailureCodes.TargetMissing, "verification-livre", ex.Message);
            }
            catch (KoboDeviceAccessException ex)
            {
                return Fail(KoboReplacementFailureCodes.TargetAccess, "verification-livre", ex.Message);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                return Fail(KoboReplacementFailureCodes.Integrity, "verification-livre",
                    "lecture du livre cible impossible : " + PremiereLigne(ex.Message));
            }
            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                Trace("Refus : sidecars apparus lors de la vérification du livre.");
                return Fail(KoboReplacementFailureCodes.Sidecars, "verification-livre",
                    "des fichiers -wal/-shm/-journal sont apparus pendant la vérification du livre — refus conservateur.");
            }
            if (!targetRow.Found)
            {
                Trace("Refus : ContentID introuvable (ContentType=6).");
                return Fail(KoboReplacementFailureCodes.ContentMissing, "verification-livre",
                    $"« {book.Title} » n'existe plus sur la liseuse (ContentID {book.KoboContentId} introuvable en tant que livre) — aucune écriture.");
            }
            var localIsbn = KoboBookMatcher.IsbnKey(book.Isbn);
            var deviceIsbn = KoboBookMatcher.IsbnKey(targetRow.Get("ISBN"));
            if (localIsbn.Length > 0 && deviceIsbn.Length > 0 && localIsbn != deviceIsbn)
            {
                Trace("Refus : ISBN local et ISBN cible différents (éditions distinctes).");
                return Fail(KoboReplacementFailureCodes.IsbnMismatch, "verification-livre",
                    $"« {book.Title} » : ISBN local et ISBN de la liseuse différents — deux éditions distinctes, écriture refusée.");
            }
            var plannedChanges = ComputeChanges(book, targetRow);
            Trace($"Livre vérifié : ContentID présent (ContentType=6), ISBN compatible, {plannedChanges.Count} colonne(s) à modifier" +
                  (plannedChanges.Count > 0 ? $" ({string.Join(", ", plannedChanges.Select(c => c.Column))})" : "") + ".");

            // Aucune modification nécessaire : pas de sauvegarde ni de remplacement
            if (plannedChanges.Count == 0)
            {
                const string noChange = "aucune modification nécessaire.";
                var message = $"« {book.Title} » : {noChange}";
                Trace("Succès sans écriture : aucune modification nécessaire.");
                var noChangeJournalWarning = "";
                try
                {
                    _journal.StartBatch(syncId, deviceLabel, dbVersion);
                    _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Success,
                        $"{message} | Étapes : {string.Join(" ; ", steps)}", integrityBefore, "");
                }
                catch (Exception ex)
                {
                    noChangeJournalWarning = $" — AVIS : journalisation locale impossible ({PremiereLigne(ex.Message)}).";
                }
                return new KoboReplacementOutcome(true, syncId, message + noChangeJournalWarning,
                    [], steps.ToList(), null, null, null);
            }

            // Ouverture du lot de journal local (idempotent)
            try
            {
                _journal.StartBatch(syncId, deviceLabel, dbVersion);
            }
            catch (Exception ex)
            {
                Trace("Échec d'ouverture du lot de journal local.");
                return Fail(KoboReplacementFailureCodes.Unexpected, "journalisation",
                    "journal local indisponible : " + PremiereLigne(ex.Message));
            }

            // 7 — sauvegarde vérifiée (API SQLite Backup, source ReadWrite sans écriture)
            var backupResult = _backup.CreateVerifiedBackup(device);
            if (!backupResult.Success || string.IsNullOrEmpty(backupResult.BackupPath))
            {
                Trace($"Refus : sauvegarde vérifiée impossible ({backupResult.Message}).");
                return Fail(KoboReplacementFailureCodes.Backup, "sauvegarde",
                    "sauvegarde vérifiée impossible — aucune écriture : " + backupResult.Message);
            }
            backupPath = backupResult.BackupPath;
            Trace($"Sauvegarde créée : {Path.GetFileName(backupPath)} (SHA-256 {Court(backupResult.Sha256)}).");
            Hook("backup-created");

            // 8 — vérification indépendante du manifeste et de la sauvegarde
            // (ne compare JAMAIS le SHA de la sauvegarde à celui de la source)
            if (!File.Exists(backupPath))
            {
                Trace("Refus : fichier de sauvegarde introuvable après création.");
                return Fail(KoboReplacementFailureCodes.Backup, "verification-sauvegarde",
                    "fichier de sauvegarde introuvable après sa création.");
            }
            var manifestPath = KoboBackupService.ManifestPathFor(backupPath);
            if (!File.Exists(manifestPath))
            {
                Trace("Refus : manifeste de sauvegarde absent.");
                return Fail(KoboReplacementFailureCodes.Manifest, "verification-manifeste",
                    "manifeste de sauvegarde absent : la sauvegarde n'est pas considérée comme vérifiée.");
            }
            var verify = _backup.VerifyBackup(backupPath);
            if (!verify.Exists || !verify.ManifestOk || !verify.IntegrityOk)
            {
                Trace($"Refus : sauvegarde non vérifiée ({verify.Message}).");
                return Fail(KoboReplacementFailureCodes.Backup, "verification-sauvegarde",
                    "sauvegarde non vérifiée (manifeste/empreinte/intégrité) : " + verify.Message);
            }
            if (string.Equals(Path.GetFullPath(backupPath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            {
                Trace("Refus : la sauvegarde pointe sur la cible elle-même.");
                return Fail(KoboReplacementFailureCodes.Backup, "verification-sauvegarde",
                    "la sauvegarde ne peut pas être le fichier cible lui-même.");
            }
            ContentRowState backupRow;
            try
            {
                using var bconn = OpenLocalDiagnostic(backupPath);
                backupRow = ReadRowState(bconn, book.KoboContentId);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Trace("Refus : sauvegarde illisible.");
                return Fail(KoboReplacementFailureCodes.Backup, "verification-sauvegarde",
                    "sauvegarde illisible : " + PremiereLigne(ex.Message));
            }
            if (KoboWindowsFileGuard.SidecarsPresent(backupPath))
            {
                Trace("Refus : sidecars inattendus à côté de la sauvegarde.");
                return Fail(KoboReplacementFailureCodes.Backup, "verification-sauvegarde",
                    "la sauvegarde laisse des sidecars -wal/-shm/-journal inattendus.");
            }
            if (!backupRow.Found || !SameRowValues(targetRow.Values, backupRow.Values))
            {
                Trace("Refus : le contenu de la sauvegarde ne correspond pas à la cible.");
                return Fail(KoboReplacementFailureCodes.Backup, "verification-sauvegarde",
                    "le contenu de la sauvegarde ne correspond pas à l'état de la cible.");
            }
            Trace($"Sauvegarde vérifiée indépendamment de la source : manifeste + intégrité ok, contenu cohérent (SHA sauvegarde {Court(backupResult.Sha256)} non comparé au SHA source).");

            // 9 — copie de travail indépendante sur le MÊME VOLUME que la cible
            if (!IsSameVolume(workingPath, targetPath))
            {
                Trace("Refus : volume de la copie de travail différent de celui de la cible.");
                return Fail(KoboReplacementFailureCodes.Volume, "volume",
                    "la copie de travail doit être sur le même volume que la cible.");
            }
            try
            {
                using var source = _connections.OpenForDiagnostics(device);
                using var destination = new SqliteConnection($"Data Source={workingPath};Pooling=False");
                destination.Open();
                source.BackupDatabase(destination, "main", "main");
            }
            catch (KoboDeviceDisconnectedException ex)
            {
                return Fail(KoboReplacementFailureCodes.TargetMissing, "creation-copie-travail", ex.Message);
            }
            catch (KoboDeviceAccessException ex)
            {
                return Fail(KoboReplacementFailureCodes.TargetAccess, "creation-copie-travail", ex.Message);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Trace("Refus : création de la copie de travail impossible.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "creation-copie-travail",
                    "création de la copie de travail impossible : " + PremiereLigne(ex.Message));
            }
            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                Trace("Refus : sidecars apparus sur la cible pendant la copie de travail.");
                return Fail(KoboReplacementFailureCodes.Sidecars, "creation-copie-travail",
                    "des fichiers -wal/-shm/-journal sont apparus sur la cible pendant la copie de travail — refus conservateur.");
            }
            if (!File.Exists(workingPath))
            {
                Trace("Refus : copie de travail absente après création.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "creation-copie-travail",
                    "copie de travail absente après sa création.");
            }
            if (!KoboWindowsFileGuard.TryGetIdentity(workingPath, out var workIdentityInitial, out var workIdError))
            {
                Trace("Refus : identité de la copie de travail illisible.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "creation-copie-travail",
                    "identité de la copie de travail illisible : " + workIdError);
            }
            if (string.Equals(workIdentityInitial, snap1.Identity, StringComparison.OrdinalIgnoreCase))
            {
                Trace("Refus : la copie de travail partage l'identité de la cible.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "creation-copie-travail",
                    "la copie de travail partage l'identité de fichier de la cible.");
            }
            Trace($"Copie de travail créée hors cible : {Path.GetFileName(workingPath)}, identité distincte.");

            // 10–11 — liste blanche, transaction, colonnes non concernées, Bookmark/WordList
            Dictionary<string, string> baselineRow;
            Dictionary<string, string> expectedRow;
            string baselineBookmarks;
            string baselineWords;
            long baselineContentCount;
            long baselineBookCount;
            List<ColumnChange> appliedChanges;
            using (var work = OpenLocalDiagnostic(workingPath))
            {
                var beforeRow = ReadRowState(work, book.KoboContentId);
                if (!beforeRow.Found)
                {
                    Trace("Refus : ligne cible introuvable dans la copie de travail.");
                    return Fail(KoboReplacementFailureCodes.ContentMissing, "copie-travail",
                        $"ContentID {book.KoboContentId} introuvable dans la copie de travail.");
                }
                var workChanges = ComputeChanges(book, beforeRow);
                if (!ChangesEqual(plannedChanges, workChanges))
                {
                    Trace("Refus : la copie de travail ne correspond plus à l'état de la cible.");
                    return Fail(KoboReplacementFailureCodes.TargetChanged, "copie-travail",
                        "la cible a changé entre le diagnostic et la copie de travail — aucun remplacement.");
                }
                baselineRow = beforeRow.Values;
                baselineBookmarks = DumpTable(work, "Bookmark");
                baselineWords = DumpTable(work, "WordList");
                baselineContentCount = CountContent(work);
                baselineBookCount = CountBookContent(work);
                appliedChanges = workChanges;

                int changed;
                using (var tx = work.BeginTransaction())
                {
                    try
                    {
                        var setClauses = string.Join(", ", workChanges.Select(c => $"\"{c.Column}\" = ${c.Column}"));
                        using var command = work.CreateCommand();
                        command.Transaction = tx;
                        command.CommandText =
                            $"UPDATE content SET {setClauses} WHERE ContentID = $contentId AND ContentType = '6';";
                        command.Parameters.AddWithValue("$contentId", book.KoboContentId);
                        foreach (var change in workChanges)
                            command.Parameters.AddWithValue($"${change.Column}", change.NewValue);
                        changed = command.ExecuteNonQuery();
                        if (changed != 1)
                        {
                            tx.Rollback();
                            return Fail(KoboReplacementFailureCodes.Update, "mise-a-jour",
                                $"nombre de lignes modifiées inattendu ({changed} au lieu de 1) — rollback, aucune écriture sur la cible.");
                        }
                        tx.Commit();
                    }
                    catch (SqliteException ex)
                    {
                        try { tx.Rollback(); } catch { }
                        return Fail(KoboReplacementFailureCodes.Update, "mise-a-jour",
                            "échec SQLite pendant la mise à jour de la copie de travail : " + PremiereLigne(ex.Message));
                    }
                    catch
                    {
                        try { tx.Rollback(); } catch { }
                        throw;
                    }
                }

                var afterRow = ReadRowState(work, book.KoboContentId);
                if (!afterRow.Found)
                {
                    Trace("Refus : ligne cible disparue de la copie de travail après mise à jour.");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-copie",
                        "la ligne cible est introuvable dans la copie de travail après mise à jour.");
                }
                var beforeKeys = beforeRow.Values.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                var afterKeys = afterRow.Values.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
                if (!beforeKeys.SequenceEqual(afterKeys, StringComparer.Ordinal))
                {
                    Trace("Refus : structure des colonnes modifiée sur la copie de travail.");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-colonnes",
                        "la structure des colonnes de la copie de travail a changé.");
                }
                foreach (var key in beforeKeys)
                {
                    var expected = ExpectedAfterValue(beforeRow.Values, key, workChanges);
                    if (!string.Equals(afterRow.Values[key], expected, StringComparison.Ordinal))
                    {
                        Trace($"Refus : colonne {key} inattendue après mise à jour de la copie de travail.");
                        return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-colonnes",
                            $"colonne « {key} » inattendue après mise à jour de la copie de travail — rollback logique, cible intacte.");
                    }
                }
                if (CountContent(work) != baselineContentCount)
                {
                    Trace("Refus : nombre de lignes content modifié sur la copie de travail.");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-copie",
                        "le nombre de lignes de content a changé sur la copie de travail.");
                }
                if (CountBookContent(work) != baselineBookCount)
                {
                    Trace("Refus : nombre de livres (ContentType='6') modifié sur la copie de travail.");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-copie",
                        "le nombre de livres (ContentType='6') de content a changé sur la copie de travail.");
                }
                if (!string.Equals(DumpTable(work, "Bookmark"), baselineBookmarks, StringComparison.Ordinal))
                {
                    Trace("Refus : table Bookmark altérée sur la copie de travail.");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-copie",
                        "la table Bookmark a été altérée sur la copie de travail.");
                }
                if (!string.Equals(DumpTable(work, "WordList"), baselineWords, StringComparison.Ordinal))
                {
                    Trace("Refus : table WordList altérée sur la copie de travail.");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-copie",
                        "la table WordList a été altérée sur la copie de travail.");
                }
                var (integOk, integMessage) = KoboConnectionManager.CheckIntegrity(work);
                if (!integOk)
                {
                    Trace($"Refus : intégrité de la copie de travail en échec ({integMessage}).");
                    return Fail(KoboReplacementFailureCodes.WorkCopy, "verification-copie",
                        "contrôle d'intégrité de la copie de travail en échec : " + integMessage);
                }
                expectedRow = afterRow.Values;
                Trace($"Mise à jour appliquée sur la copie de travail : {workChanges.Count} colonne(s) ({string.Join(", ", workChanges.Select(c => c.Column))}), colonnes non concernées et tables Bookmark/WordList préservées, intégrité ok.");
            }

            // 12 — consolidation du fichier de travail (WAL éventuel) avant remplacement
            string consolidJournalMode;
            try
            {
                using var consolidate = OpenLocalDiagnostic(workingPath);
                using (var modeCommand = consolidate.CreateCommand())
                {
                    modeCommand.CommandText = "PRAGMA journal_mode;";
                    consolidJournalMode = modeCommand.ExecuteScalar()?.ToString() ?? "";
                }
                using (var checkpoint = consolidate.CreateCommand())
                {
                    checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    checkpoint.ExecuteNonQuery();
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                Trace("Refus : consolidation de la copie de travail impossible.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "consolidation",
                    "consolidation de la copie de travail impossible : " + PremiereLigne(ex.Message));
            }
            if (KoboWindowsFileGuard.SidecarsPresent(workingPath))
            {
                Trace("Refus : sidecars -wal/-shm/-journal résiduels sur la copie de travail.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "consolidation",
                    "des sidecars -wal/-shm/-journal subsistent sur la copie de travail après consolidation.");
            }
            if (!string.Equals(consolidJournalMode, journalMode, StringComparison.OrdinalIgnoreCase))
            {
                Trace($"Refus : mode journal de la copie ({consolidJournalMode}) différent de la cible ({journalMode}).");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "consolidation",
                    $"le mode journal de la copie de travail ({consolidJournalMode}) diffère de celui de la cible ({journalMode}).");
            }
            if (!KoboWindowsFileGuard.TryGetSha256(workingPath, out var workSha, out var workShaError))
            {
                Trace("Refus : empreinte de la copie de travail indisponible.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "consolidation",
                    "empreinte de la copie de travail indisponible : " + PremiereLigne(workShaError));
            }
            if (!KoboWindowsFileGuard.TryGetIdentity(workingPath, out var workIdentity, out var workIdentityError))
            {
                Trace("Refus : identité de la copie de travail indisponible.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "consolidation",
                    "identité de la copie de travail indisponible : " + PremiereLigne(workIdentityError));
            }
            var workSize = new FileInfo(workingPath).Length;
            Trace($"Copie de travail consolidée : taille={workSize}, SHA-256={Court(workSha)}, identité={workIdentity}, mode journal={consolidJournalMode}, sidecars absents.");
            Hook("work-ready");

            // 13 — dernière vérification complète immédiatement avant remplacement
            if (!File.Exists(targetPath))
            {
                Trace("Refus : cible disparue avant remplacement.");
                return Fail(KoboReplacementFailureCodes.TargetChanged, "etat-cible",
                    "la cible a disparu avant le remplacement.");
            }
            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                Trace("Refus : sidecars -wal/-shm/-journal présents sur la cible avant remplacement.");
                return Fail(KoboReplacementFailureCodes.Sidecars, "etat-cible",
                    "des fichiers -wal/-shm/-journal sont apparus sur la cible avant remplacement — refus conservateur.");
            }
            if (!CheckNoWindowsHolder(targetPath, out var holderCode2, out var holderMessage2))
            {
                Trace("Refus : " + holderMessage2);
                return Fail(holderCode2, "detenteur-windows", holderMessage2);
            }
            var finalSnapshot = KoboWindowsFileGuard.CaptureSnapshot(targetPath);
            if (!finalSnapshot.Exists ||
                !KoboWindowsFileGuard.SnapshotsEqual(snap1, finalSnapshot))
            {
                Trace("Refus : snapshot final divergent (cible modifiée entre le snapshot initial et le remplacement).");
                return Fail(KoboReplacementFailureCodes.TargetChanged, "etat-cible",
                    "la cible a été modifiée entre le snapshot initial et le remplacement (taille/SHA-256/identité/date/sidecars) — reprise refusée.");
            }
            if (!File.Exists(workingPath))
            {
                Trace("Refus : copie de travail introuvable avant remplacement.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "etat-cible",
                    "la copie de travail est introuvable avant le remplacement.");
            }
            if (KoboWindowsFileGuard.SidecarsPresent(workingPath))
            {
                Trace("Refus : sidecars apparus sur la copie de travail avant remplacement.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "etat-cible",
                    "des sidecars -wal/-shm/-journal sont apparus sur la copie de travail avant le remplacement.");
            }
            if (!KoboWindowsFileGuard.TryGetSha256(workingPath, out var currentWorkSha, out _) ||
                !string.Equals(currentWorkSha, workSha, StringComparison.Ordinal) ||
                new FileInfo(workingPath).Length != workSize)
            {
                Trace("Refus : la copie de travail a été modifiée après son empreinte.");
                return Fail(KoboReplacementFailureCodes.WorkCopy, "etat-cible",
                    "la copie de travail a été modifiée après son empreinte (SHA-256/taille divergents) — remplacement refusé.");
            }
            if (!IsSameVolume(workingPath, targetPath))
            {
                Trace("Refus : volume de la copie de travail différent de celui de la cible.");
                return Fail(KoboReplacementFailureCodes.Volume, "etat-cible",
                    "la copie de travail n'est pas sur le même volume que la cible.");
            }
            Trace("Dernière vérification avant remplacement : cible inchangée (snapshot), aucun détenteur Windows, copie de travail intacte, même volume.");
            Hook("before-move");

            // 14–15 — remplacement atomique unique, jamais de renommage/suppression préalables
            try
            {
                File.Move(workingPath, targetPath, overwrite: true);
                moved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Trace($"Échec du remplacement atomique : {ex.GetType().Name} (0x{ex.HResult:X8}).");
                return Fail(KoboReplacementFailureCodes.MoveFailed, "remplacement",
                    $"échec du remplacement atomique (cible laissée intacte) : {PremiereLigne(ex.Message)}");
            }
            Trace("Remplacement atomique effectué : un unique File.Move(overwrite:true), sans renommage ni suppression préalables.");
            Hook("after-move");

            // 16 — vérification systématique après remplacement
            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                Trace("ÉCHEC après remplacement : sidecars -wal/-shm/-journal présents sur la cible.");
                return Fail(KoboReplacementFailureCodes.PostVerification, "verification-apres",
                    "des sidecars -wal/-shm/-journal sont présents sur la cible après remplacement — sauvegarde vérifiée conservée pour restauration.");
            }
            if (!File.Exists(targetPath))
            {
                Trace("ÉCHEC après remplacement : cible absente.");
                return Fail(KoboReplacementFailureCodes.PostVerification, "verification-apres",
                    "cible absente après remplacement — sauvegarde vérifiée conservée.");
            }
            // L'identité de fichier APRÈS remplacement est purement informative :
            // sur FAT32 (volume de la Kobo), File.Move(overwrite:true) change
            // l'identité du fichier cible. Elle n'est plus une condition de
            // réussite ; les contrôles de contenu (taille, SHA-256, intégrité,
            // schéma, DbVersion, colonnes, tables, sidecars, sauvegarde)
            // restent, eux, strictement bloquants.
            string afterIdentity;
            string afterIdentityNote;
            if (!KoboWindowsFileGuard.TryGetIdentity(targetPath, out afterIdentity, out var afterIdError))
            {
                afterIdentity = "";
                afterIdentityNote =
                    "identité post-remplacement indisponible (" + PremiereLigne(afterIdError) +
                    ") — information non bloquante";
            }
            else if (string.Equals(afterIdentity, workIdentity, StringComparison.OrdinalIgnoreCase))
            {
                afterIdentityNote =
                    $"identité post-remplacement {afterIdentity} (identique à la copie de travail)";
            }
            else
            {
                afterIdentityNote =
                    $"identité post-remplacement {afterIdentity} différente de la copie de travail " +
                    $"{workIdentity} — information non bloquante (changement d'identité FAT32 attendu)";
            }
            Trace("Information identité : " + afterIdentityNote + ".");
            if (!KoboWindowsFileGuard.TryGetSha256(targetPath, out var afterSha, out var afterShaError) ||
                !string.Equals(afterSha, workSha, StringComparison.Ordinal) ||
                new FileInfo(targetPath).Length != workSize)
            {
                Trace("ÉCHEC après remplacement : SHA-256 ou taille de la cible différent de la copie de travail.");
                return Fail(KoboReplacementFailureCodes.PostVerification, "verification-apres",
                    "SHA-256 ou taille de la cible après remplacement différent de la copie de travail : " +
                    PremiereLigne(afterShaError) + " — sauvegarde vérifiée conservée.");
            }
            if (!VerifyTargetAfterReplacement(
                    device, targetPath, book.KoboContentId, expectedRow, baselineBookmarks, baselineWords,
                    baselineContentCount, baselineBookCount, journalMode, dbVersion, backupPath, out var postError))
            {
                Trace("ÉCHEC après remplacement : " + postError);
                return Fail(KoboReplacementFailureCodes.PostVerification, "verification-apres", postError);
            }
            // Re-contrôle final de l'empreinte après le diagnostic post-remplacement
            // (SQLite est ouvert en ReadWrite sans écriture : le fichier ne doit
            // pas avoir bougé).
            if (!KoboWindowsFileGuard.TryGetSha256(targetPath, out var finalSha, out var finalShaError) ||
                !string.Equals(finalSha, workSha, StringComparison.Ordinal) ||
                new FileInfo(targetPath).Length != workSize)
            {
                Trace("ÉCHEC après remplacement : empreinte finale divergente après diagnostic.");
                return Fail(KoboReplacementFailureCodes.PostVerification, "verification-apres",
                    "SHA-256 ou taille de la cible modifiés pendant la vérification après remplacement : " +
                    PremiereLigne(finalShaError) + " — sauvegarde vérifiée conservée.");
            }
            Trace("Vérification après remplacement : taille, SHA-256, intégrité SQLite, schéma/DbVersion, colonnes, livres, tables Bookmark/WordList, mode journal, absence de sidecars et sauvegarde préopération vérifiée — ok. Identité post-remplacement informative : " + afterIdentityNote + ".");

            // 17 — journalisation complète (lot + entrées par colonne)
            integrityBefore = "ok";
            var successMessage = $"« {book.Title} » : {appliedChanges.Count} colonne(s) mise(s) à jour " +
                $"({string.Join(", ", appliedChanges.Select(c => c.Column))}) — sauvegarde vérifiée " +
                $"{Path.GetFileName(backupPath)}.";
            string journalWarning = "";
            try
            {
                foreach (var change in appliedChanges)
                {
                    _journal.AddEntry(syncId, book.KoboContentId, change.Column,
                        change.OldValue, change.NewValue, dbVersion,
                        $"remplacement contrôlé — intégrité avant ok, sauvegarde {Path.GetFileName(backupPath)}");
                }
            }
            catch (Exception ex)
            {
                journalWarning = $" — AVIS : journalisation locale incomplète ({PremiereLigne(ex.Message)}).";
            }
            if (journalWarning.Length > 0)
                successMessage += journalWarning;
            try
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Success,
                    $"{successMessage} | Étapes : {string.Join(" ; ", steps)}",
                    integrityBefore, "ok");
            }
            catch (Exception ex)
            {
                successMessage += $" — AVIS : clôture du lot journal local impossible ({PremiereLigne(ex.Message)}).";
            }

            return new KoboReplacementOutcome(true, syncId, successMessage,
                appliedChanges.Select(c => c.Column).ToList(), steps.ToList(), backupPath, null, null);
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            return Fail(KoboReplacementFailureCodes.TargetMissing, "deconnexion", ex.Message);
        }
        catch (Exception ex)
        {
            var code = moved ? KoboReplacementFailureCodes.PostVerification : KoboReplacementFailureCodes.Unexpected;
            var step = moved ? "verification-apres" : "erreur-inattendue";
            return Fail(code, step,
                $"échec inattendu{(moved ? " après remplacement" : "")} : {PremiereLigne(ex.Message)}" +
                (moved ? " — sauvegarde vérifiée conservée pour restauration." : ""));
        }
        finally
        {
            CleanupWorking(workingPath, targetPath);
            Serial.Release();
        }
    }

    private static bool CheckNoWindowsHolder(string targetPath, out string code, out string message)
    {
        code = "";
        message = "";
        if (!File.Exists(targetPath))
        {
            code = KoboReplacementFailureCodes.TargetMissing;
            message = "la cible est absente lors du contrôle des détenteurs Windows.";
            return false;
        }
        var rm = KoboWindowsFileGuard.FindProcessesUsing(targetPath);
        if (!rm.Ok)
        {
            code = KoboReplacementFailureCodes.Holder;
            message = "diagnostic des détenteurs Windows impossible (Restart Manager) : " + rm.Error;
            return false;
        }
        if (rm.Pids.Count > 0)
        {
            code = KoboReplacementFailureCodes.Holder;
            message = "détenteur Windows détecté (Restart Manager) : pid=" + string.Join(",", rm.Pids);
            return false;
        }
        if (!KoboWindowsFileGuard.CanOpenExclusive(targetPath))
        {
            code = KoboReplacementFailureCodes.Holder;
            message = "détenteur Windows détecté : ouverture exclusive de la cible impossible.";
            return false;
        }
        return true;
    }

    private bool VerifyTargetAfterReplacement(
        KoboDeviceInfo device, string targetPath, string contentId,
        Dictionary<string, string> expectedRow, string baselineBookmarks, string baselineWords,
        long baselineContentCount, long baselineBookCount, string journalMode, int expectedDbVersion,
        string? backupPath, out string error)
    {
        error = "";
        try
        {
            using (var connection = _connections.OpenForDiagnostics(device))
            {
                // Schéma attendu + DbVersion explicitement re-vérifiés.
                var report = _inspector.Inspect(connection, device: null);
                var assessment = _schemaAdapter.Assess(report);
                if (assessment.Status != KoboSchemaStatus.Known)
                {
                    error = $"schéma après remplacement non conforme ({assessment.Status} : {assessment.Explanation}).";
                    return false;
                }
                if (report.DbVersion != expectedDbVersion)
                {
                    error = $"DbVersion après remplacement ({report.DbVersion?.ToString() ?? "absente"}) " +
                            $"différente de celle de la cible ({expectedDbVersion}).";
                    return false;
                }
                if (!report.IntegrityOk)
                {
                    error = $"intégrité SQLite en échec après remplacement : {report.IntegrityMessage}";
                    return false;
                }
                if (!string.Equals(report.JournalMode, journalMode, StringComparison.OrdinalIgnoreCase))
                {
                    error = $"mode journal après remplacement ({report.JournalMode}) différent de celui de la cible ({journalMode}).";
                    return false;
                }
                var row = ReadRowState(connection, contentId);
                if (!row.Found || !SameRowValues(expectedRow, row.Values))
                {
                    error = "les colonnes de la cible après remplacement ne correspondent pas à l'état attendu.";
                    return false;
                }
                if (CountContent(connection) != baselineContentCount)
                {
                    error = "le nombre de lignes de content a changé après remplacement.";
                    return false;
                }
                if (CountBookContent(connection) != baselineBookCount)
                {
                    error = "le nombre de livres (ContentType='6') de content a changé après remplacement.";
                    return false;
                }
                if (!string.Equals(DumpTable(connection, "Bookmark"), baselineBookmarks, StringComparison.Ordinal))
                {
                    error = "la table Bookmark a été altérée après remplacement.";
                    return false;
                }
                if (!string.Equals(DumpTable(connection, "WordList"), baselineWords, StringComparison.Ordinal))
                {
                    error = "la table WordList a été altérée après remplacement.";
                    return false;
                }
            }
            if (KoboWindowsFileGuard.SidecarsPresent(targetPath))
            {
                error = "des sidecars -wal/-shm/-journal sont apparus après le diagnostic de remplacement.";
                return false;
            }
            // Re-vérification indépendante de la sauvegarde préopération :
            // fichier + manifeste + empreinte/intégrité, et sauvegarde distincte
            // de la cible. Une sauvegarde devenue invalide rend la
            // post-vérification bloquante (elle est la voie de restauration).
            if (string.IsNullOrWhiteSpace(backupPath) || !File.Exists(backupPath))
            {
                error = "sauvegarde préopération introuvable lors de la vérification après remplacement.";
                return false;
            }
            if (!File.Exists(KoboBackupService.ManifestPathFor(backupPath)))
            {
                error = "manifeste de la sauvegarde préopération absent lors de la vérification après remplacement.";
                return false;
            }
            var verify = _backup.VerifyBackup(backupPath);
            if (!verify.Exists || !verify.ManifestOk || !verify.IntegrityOk)
            {
                error = "sauvegarde préopération non vérifiée après remplacement (manifeste/empreinte/intégrité) : " +
                        verify.Message;
                return false;
            }
            if (string.Equals(Path.GetFullPath(backupPath), Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
            {
                error = "la sauvegarde préopération pointe sur la cible elle-même.";
                return false;
            }
            if (KoboWindowsFileGuard.SidecarsPresent(backupPath))
            {
                error = "des sidecars inattendus sont présents à côté de la sauvegarde préopération.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "vérification après remplacement impossible : " + PremiereLigne(ex.Message);
            return false;
        }
    }

    private static SqliteConnection OpenLocalDiagnostic(string path)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ToString());
        connection.Open();
        return connection;
    }

    private static ContentRowState ReadRowState(SqliteConnection connection, string contentId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT * FROM content WHERE ContentID = $contentId AND ContentType = '6';";
        command.Parameters.AddWithValue("$contentId", contentId);
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return new ContentRowState(false, values);
        for (var i = 0; i < reader.FieldCount; i++)
            values[reader.GetName(i)] = ValueToString(reader.IsDBNull(i) ? null : reader.GetValue(i));
        return new ContentRowState(true, values);
    }

    private static string ValueToString(object? value)
    {
        if (value is null or DBNull) return "";
        if (value is byte[] bytes) return Convert.ToBase64String(bytes);
        return Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
    }

    private static long CountContent(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM content;";
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private static long CountBookContent(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM content WHERE ContentType = '6';";
        return Convert.ToInt64(command.ExecuteScalar() ?? 0L, CultureInfo.InvariantCulture);
    }

    private static string DumpTable(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT * FROM \"{table}\";";
        var rows = new List<string>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var cells = new string[reader.FieldCount];
            for (var i = 0; i < reader.FieldCount; i++)
                cells[i] = reader.IsDBNull(i) ? "<null>" : ValueToString(reader.GetValue(i));
            rows.Add(string.Join("\u0001", cells));
        }
        rows.Sort(StringComparer.Ordinal);
        return string.Join("\u001E", rows);
    }

    private static List<ColumnChange> ComputeChanges(Book book, ContentRowState row)
    {
        var desired = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Title"] = book.Title,
            ["Attribution"] = book.Author,
            ["Series"] = book.Series,
            ["SeriesNumber"] = book.VolumeNumber,
        };
        var changes = new List<ColumnChange>();
        foreach (var column in AllowedColumns)
        {
            if (!desired.TryGetValue(column, out var newValue))
                continue;
            // Une valeur locale vide/placeholder n'efface jamais une valeur de
            // la liseuse (même garde que KoboContentWriter et le plan).
            if (!KoboContentWriter.CanOverwriteDeviceValue(column, newValue))
                continue;
            var oldValue = row.Get(column);
            if (!string.Equals(oldValue, newValue, StringComparison.Ordinal))
                changes.Add(new ColumnChange(column, oldValue, newValue));
        }

        // Colonne dérivée observée sur la vraie base (DbVersion 176) :
        // SeriesNumberFloat est le numéro de série numérique utilisé par
        // Nickel pour l'affichage/le tri des séries (les livres du store ont
        // 32, 4, 3… là où SeriesNumber est le texte « 32 »). Elle n'existe pas
        // dans les schémas synthétiques anciens : mise à jour uniquement si la
        // colonne est présente dans la ligne cible.
        if (row.Values.ContainsKey("SeriesNumberFloat") &&
            KoboContentWriter.CanOverwriteDeviceValue("SeriesNumber", book.VolumeNumber) &&
            TryParseVolumeNumber(book.VolumeNumber, out var desiredFloat))
        {
            var oldText = row.Get("SeriesNumberFloat");
            var same = double.TryParse(oldText, NumberStyles.Float, CultureInfo.InvariantCulture, out var oldFloat)
                       && oldFloat.Equals(desiredFloat);
            if (!same)
                changes.Add(new ColumnChange("SeriesNumberFloat", oldText,
                    desiredFloat.ToString(CultureInfo.InvariantCulture)));
        }

        // SeriesID : identifiant de regroupement de série utilisé par la page
        // « Séries » de Kobo (les livres sideloadés n'ont pas de série lue
        // depuis l'EPUB ; calibre écrit SeriesID = nom de la série, ou réutilise
        // un SeriesID existant pour une même série du store). Observé : NULL
        // pour les livres sideloadés. Uniquement si la colonne existe.
        if (row.Values.ContainsKey("SeriesID") &&
            KoboContentWriter.CanOverwriteDeviceValue("Series", book.Series))
        {
            var desiredSeriesId = book.Series.Trim();
            var oldSeriesId = row.Get("SeriesID");
            if (!string.Equals(oldSeriesId, desiredSeriesId, StringComparison.Ordinal))
                changes.Add(new ColumnChange("SeriesID", oldSeriesId, desiredSeriesId));
        }
        return changes;
    }

    private static bool TryParseVolumeNumber(string? volume, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(volume))
            return false;
        var normalized = volume.Trim().Replace(',', '.');
        return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out value)
               && !double.IsNaN(value) && !double.IsInfinity(value);
    }

    private static bool ChangesEqual(IReadOnlyList<ColumnChange> a, IReadOnlyList<ColumnChange> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
        {
            if (!string.Equals(a[i].Column, b[i].Column, StringComparison.Ordinal) ||
                !string.Equals(a[i].OldValue, b[i].OldValue, StringComparison.Ordinal) ||
                !string.Equals(a[i].NewValue, b[i].NewValue, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static string ExpectedAfterValue(
        Dictionary<string, string> before, string column, IReadOnlyList<ColumnChange> changes)
    {
        foreach (var change in changes)
        {
            if (string.Equals(change.Column, column, StringComparison.OrdinalIgnoreCase))
                return change.NewValue;
        }
        return before.TryGetValue(column, out var value) ? value : "";
    }

    private static bool SameRowValues(Dictionary<string, string> a, Dictionary<string, string> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var pair in a)
        {
            if (!b.TryGetValue(pair.Key, out var value) ||
                !string.Equals(pair.Value, value, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    private static void CleanupWorking(string? workingPath, string targetPath)
    {
        if (string.IsNullOrEmpty(workingPath)) return;
        try
        {
            if (string.Equals(Path.GetFullPath(workingPath),
                    Path.GetFullPath(targetPath), StringComparison.OrdinalIgnoreCase))
                return;
            foreach (var path in new[]
                     {
                         workingPath, workingPath + "-wal", workingPath + "-shm", workingPath + "-journal",
                     })
            {
                try
                {
                    if (File.Exists(path)) File.Delete(path);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            // Chemin invalide : rien à nettoyer.
        }
    }

    private static string Court(string value) =>
        value.Length > 16 ? value[..16] : value;

    private static string PremiereLigne(string? value) =>
        (value ?? "").Replace("\r", "").Replace("\n", " ").Trim();
}
