using System.IO;
using KoboLibrary.Models;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>Résultat d'une opération d'écriture contrôlée (lot A) : succès,
/// identifiant de synchronisation (journal), message français et colonnes
/// réellement modifiées.</summary>
public sealed record KoboWriteOutcome(
    bool Success,
    string SyncId,
    string Message,
    IReadOnlyList<string> ModifiedColumns);

/// <summary>
/// Mécanisme d'écriture du LOT A (métadonnées bibliographiques dans la table
/// content de la liseuse) — DÉVELOPPÉ MAIS NON ACTIVÉ : l'interface ne l'appelle
/// jamais tant que la phase d'écriture n'est pas validée
/// (<c>docs/kobo-rapport-ecriture.md</c>, <c>docs/kobo-rapport-lot-a.md</c> ;
/// <c>DeviceWritesAllowed</c> reste false, <c>KoboMetadataSynchronizer.Push</c>
/// lève toujours <see cref="NotSupportedException"/>).
///
/// <para>Garanties implémentées (relecture technique, points 2 et 3) :</para>
/// <list type="number">
///   <item><description>LISTE BLANCHE de colonnes : seules
///   <see cref="AllowedColumns"/> peuvent être écrites — aucune colonne interne
///   Kobo (___SyncTime, ReadStatus, ___PercentRead, ImageId…) n'est jamais
///   touchée par ce mécanisme.</description></item>
///   <item><description>RE-VÉRIFICATION DU CONTENTID avant toute écriture : la
///   ligne doit exister (ContentType = 6) et, si les deux côtés renseignent un
///   ISBN, il doit correspondre (sinon « édition différente » — refus).</description></item>
///   <item><description>SAUVEGARDE VÉRIFIÉE préalable (<see cref="KoboBackupService"/>) :
///   sans sauvegarde, aucune écriture.</description></item>
///   <item><description>CONTRÔLE D'INTÉGRITÉ avant et après écriture.</description></item>
///   <item><description>NOMBRE DE LIGNES MODIFIÉES vérifié : un UPDATE qui ne
///   modifie exactement qu'une ligne sinon ROLLBACK complet.</description></item>
///   <item><description>TRANSACTION avec rollback sur toute erreur
///   (y compris déconnexion en cours d'opération).</description></item>
///   <item><description>JOURNAL complet (tables locales KoboWriteBatches /
///   KoboWriteJournal, migration v9) : ContentID, anciennes/nouvelles valeurs
///   par colonne, date, version DbVersion, identifiant de synchronisation,
///   résultats des contrôles — base d'une RESTAURATION CIBLÉE
///   (<see cref="RestoreColumns"/>), jamais d'une restauration globale.</description></item>
/// </list>
/// </summary>
public sealed class KoboContentWriter
{
    /// <summary>Colonnes de content autorisées en lot A (métadonnées
    /// bibliographiques uniquement). Toute colonne hors liste est refusée —
    /// les colonnes de lecture, d'images ou internes au firmware sont
    /// hors périmètre.</summary>
    public static readonly IReadOnlyList<string> AllowedColumns =
        ["Title", "Attribution", "Series", "SeriesNumber"];

    private readonly KoboConnectionManager _connections;
    private readonly KoboBackupService _backup;
    private readonly KoboWriteJournalRepository _journal;

    public KoboContentWriter(
        KoboConnectionManager connections,
        KoboBackupService backup,
        KoboWriteJournalRepository journal)
    {
        _connections = connections;
        _backup = backup;
        _journal = journal;
    }

    /// <summary>Écrit les métadonnées bibliographiques d'un ouvrage local vers
    /// la liseuse (colonnes de la liste blanche uniquement). Ne lève jamais :
    /// retourne un <see cref="KoboWriteOutcome"/> détaillé en français.</summary>
    public KoboWriteOutcome PushMetadata(Book book, KoboDeviceInfo device)
    {
        if (string.IsNullOrWhiteSpace(book.KoboContentId))
            return new KoboWriteOutcome(false, "",
                $"« {book.Title} » n'est lié à aucun livre de la liseuse — lien à établir d'abord (synchronisation).",
                []);

        var syncId = Guid.NewGuid().ToString("N");

        try
        {
            _connections.EnsureDevicePresent(device);
            using var connection = _connections.OpenForWrite(device);

            var (integrityBefore, integrityOk) = CheckIntegrityOrFail(connection);
            if (!integrityOk)
            {
                _journal.StartBatch(syncId, device.DisplayLabel, 0);
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Failed,
                    "Contrôle d'intégrité en échec avant écriture — opération refusée.",
                    integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Contrôle d'intégrité en échec ({integrityBefore}) — aucune écriture.", []);
            }

            var dbVersion = ReadDbVersion(connection);
            _journal.StartBatch(syncId, device.DisplayLabel, dbVersion);

            // Re-vérification du ContentID : la ligne doit toujours exister et
            // correspondre au livre attendu (jamais d'UPDATE à l'aveugle).
            var contentId = book.KoboContentId;
            var current = ReadCurrentValues(connection, contentId);
            if (current is null)
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.RolledBack,
                    "ContentID introuvable sur la liseuse — aucune écriture.", integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Le livre « {book.Title} » n'existe plus sur la liseuse " +
                    $"(ContentID {contentId}) — supprimé, déplacé ou renommé. Aucune écriture.", []);
            }

            var localIsbn = KoboBookMatcher.IsbnKey(book.Isbn);
            var deviceIsbn = KoboBookMatcher.IsbnKey(current.Isbn);
            if (localIsbn.Length > 0 && deviceIsbn.Length > 0 && localIsbn != deviceIsbn)
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.RolledBack,
                    "ISBN différents — édition différente, écriture refusée.", integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"« {book.Title} » : ISBN local et ISBN de la liseuse différents — " +
                    "deux éditions distinctes. Écriture refusée.", []);
            }

            // Diff sur la liste blanche uniquement : seules les colonnes qui
            // diffèrent réellement sont écrites.
            var changes = ComputeChanges(book, current);
            if (changes.Count == 0)
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Success,
                    "Aucune modification nécessaire — valeurs déjà identiques.", integrityBefore, "");
                return new KoboWriteOutcome(true, syncId,
                    $"« {book.Title} » : aucune modification nécessaire.", []);
            }

            // Sauvegarde vérifiée OBLIGATOIRE avant toute écriture.
            var backup = _backup.CreateVerifiedBackup(device);
            if (!backup.Success)
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Failed,
                    $"Sauvegarde impossible — écriture refusée : {backup.Message}",
                    integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Sauvegarde vérifiée impossible ({backup.Message}) — aucune écriture.", []);
            }

            // UPDATE en transaction, en une seule instruction ; le nombre de
            // lignes modifiées doit être exactement 1, sinon rollback.
            using var transaction = connection.BeginTransaction();
            int changed;
            try
            {
                var setClauses = string.Join(", ", changes.Select(c => $"\"{c.Column}\" = ${c.Column}"));
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    $"UPDATE content SET {setClauses} WHERE ContentID = $contentId AND ContentType = '6';";
                command.Parameters.AddWithValue("$contentId", contentId);
                foreach (var change in changes)
                    command.Parameters.AddWithValue($"${change.Column}", change.NewValue);
                changed = command.ExecuteNonQuery();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }

            if (changed != 1)
            {
                transaction.Rollback();
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.RolledBack,
                    $"Nombre de lignes modifiées inattendu ({changed} au lieu de 1) — rollback.",
                    integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Écriture annulée : {changed} ligne(s) modifiée(s) au lieu d'une — " +
                    "le contenu de la liseuse a changé entre la vérification et l'UPDATE.", []);
            }

            transaction.Commit();

            // Journal local APRÈS le COMMIT appareil : une entrée par colonne.
            var journalWarning = "";
            try
            {
                foreach (var change in changes)
                {
                    _journal.AddEntry(syncId, contentId, change.Column,
                        change.OldValue, change.NewValue, dbVersion,
                        $"intégrité avant : {integrityBefore}");
                }
            }
            catch (Exception ex)
            {
                journalWarning = $" — AVIS : journalisation locale incomplète ({ex.Message}).";
            }

            // Tout ce qui suit le COMMIT est indicatif : une déconnexion ou une
            // erreur ici ne doit PAS faire marquer le lot en « échec » alors que
            // l'écriture est déjà appliquée sur la liseuse.
            var integrityAfter = "";
            var afterOk = false;
            var postCommitWarning = "";
            try
            {
                (integrityAfter, afterOk) = CheckIntegrityOrFail(connection);
                _connections.EnsureDevicePresent(device);
            }
            catch (Exception ex) when (ex is KoboDeviceDisconnectedException or KoboDeviceAccessException
                or SqliteException)
            {
                postCommitWarning = $" — AVIS : contrôle après COMMIT interrompu ({ex.Message}) ; " +
                                    "l'écriture est déjà appliquée sur la liseuse.";
            }

            var message = $"« {book.Title} » : {changes.Count} colonne(s) mise(s) à jour " +
                $"({string.Join(", ", changes.Select(c => c.Column))}) — sauvegarde " +
                $"{Path.GetFileName(backup.BackupPath ?? "")}.{journalWarning}";
            if (!afterOk && postCommitWarning.Length == 0)
                message += $" — AVIS : contrôle d'intégrité APRÈS écriture en échec ({integrityAfter}) ; " +
                    "restauration ciblée possible via le journal.";
            message += postCommitWarning;

            try
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Success, message,
                    integrityBefore, integrityAfter);
            }
            catch (Exception ex)
            {
                message += $" — AVIS : clôture du lot local impossible ({ex.Message}) ; " +
                           "l'écriture a bien été committée sur la liseuse.";
            }
            return new KoboWriteOutcome(true, syncId, message, changes.Select(c => c.Column).ToList());
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            return FailBatch(syncId, device, "Liseuse déconnectée pendant l'opération — transaction annulée.", ex.Message);
        }
        catch (KoboDeviceAccessException ex)
        {
            return FailBatch(syncId, device, "Accès à la base de la liseuse impossible — opération interrompue.", ex.Message);
        }
        catch (SqliteException ex)
        {
            return FailBatch(syncId, device, "Échec SQLite pendant l'écriture — transaction annulée.", ex.Message);
        }
        catch (Exception ex)
        {
            return FailBatch(syncId, device, "Échec inattendu pendant l'écriture — transaction annulée.", ex.Message);
        }
    }

    /// <summary>Restauration CIBLÉE : remet dans la liseuse les valeurs
    /// d'AVANT des colonnes modifiées par KoboLibrary (journal local), pour un
    /// contenu donné. Conservateur : une colonne dont la valeur actuelle sur la
    /// liseuse diffère de la valeur que KoboLibrary y avait écrite est REFUSÉE
    /// (quelque chose d'autre l'a modifiée — à vérifier, jamais écrasé).
    /// Même procédure que <see cref="PushMetadata"/> : re-vérification,
    /// sauvegarde vérifiée, transaction, contrôle du nombre de lignes,
    /// intégrité avant/après, journal.</summary>
    public KoboWriteOutcome RestoreColumns(
        string contentId, IReadOnlyCollection<string> columns, KoboDeviceInfo device)
    {
        var syncId = Guid.NewGuid().ToString("N");

        try
        {
            _connections.EnsureDevicePresent(device);
            using var connection = _connections.OpenForWrite(device);

            var (integrityBefore, integrityOk) = CheckIntegrityOrFail(connection);
            if (!integrityOk)
            {
                _journal.StartBatch(syncId, device.DisplayLabel, 0);
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Failed,
                    "Contrôle d'intégrité en échec avant restauration — opération refusée.",
                    integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Contrôle d'intégrité en échec ({integrityBefore}) — aucune restauration.", []);
            }

            var dbVersion = ReadDbVersion(connection);
            _journal.StartBatch(syncId, device.DisplayLabel, dbVersion);

            var current = ReadCurrentValues(connection, contentId);
            if (current is null)
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.RolledBack,
                    "ContentID introuvable sur la liseuse — aucune restauration.", integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Contenu {contentId} introuvable sur la liseuse — restauration impossible.", []);
            }

            var entries = _journal.GetEntries(contentId);
            var changes = new List<ColumnChange>();
            var refusals = new List<string>();

            foreach (var column in columns.Distinct(StringComparer.Ordinal))
            {
                if (!AllowedColumns.Contains(column))
                {
                    refusals.Add($"{column} : colonne hors périmètre du lot A");
                    continue;
                }

                if (!entries.Any(e => string.Equals(e.ColumnName, column, StringComparison.Ordinal)))
                {
                    refusals.Add($"{column} : aucune modification journalisée par KoboLibrary");
                    continue;
                }

                var actual = GetColumnValue(current, column);

                // Entrée la PLUS RÉCENTE dont la valeur écrite correspond à la
                // valeur actuelle de la liseuse. Si aucune ne correspond, la
                // colonne a été modifiée depuis (par la liseuse, l'utilisateur
                // ou un autre outil) : refus conservateur, jamais d'écrasement.
                var entry = entries.FirstOrDefault(e =>
                    string.Equals(e.ColumnName, column, StringComparison.Ordinal) &&
                    string.Equals(e.NewValue, actual, StringComparison.Ordinal));
                if (entry is null)
                {
                    refusals.Add($"{column} : valeur actuelle différente de celle écrite par " +
                        $"KoboLibrary (modifiée depuis — restauration refusée, à vérifier)");
                    continue;
                }

                // Parcours du journal du plus récent au plus ancien pour
                // remonter jusqu'à la valeur d'AVANT que KoboLibrary ait touché
                // la colonne : chaque entrée renvoie à l'écriture précédente
                // via sa OldValue. Les entrées de restauration sont traversées
                // de la même manière (sinon une seconde restauration écrirait
                // la valeur intermédiaire au lieu de la valeur d'origine).
                var target = entry.OldValue;
                var visited = new HashSet<long>();
                while (visited.Add(entry.Id))
                {
                    var previous = entries.FirstOrDefault(e =>
                        string.Equals(e.ColumnName, column, StringComparison.Ordinal) &&
                        e.Id < entry.Id &&
                        string.Equals(e.NewValue, entry.OldValue, StringComparison.Ordinal));
                    if (previous is null)
                        break;
                    entry = previous;
                    target = entry.OldValue;
                }

                if (string.Equals(actual, target, StringComparison.Ordinal))
                    continue; // déjà la valeur d'origine

                // On écrit target (la valeur d'avant KoboLibrary) :
                // ColumnChange(colonne, valeur actuelle, valeur à écrire).
                changes.Add(new ColumnChange(column, actual, target));
            }

            if (changes.Count == 0)
            {
                var nothing = refusals.Count > 0
                    ? "Rien à restaurer — " + string.Join(" ; ", refusals)
                    : "Aucune colonne à restaurer (valeurs déjà d'origine).";
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Success, nothing,
                    integrityBefore, "");
                return new KoboWriteOutcome(true, syncId, nothing, []);
            }

            var backup = _backup.CreateVerifiedBackup(device);
            if (!backup.Success)
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Failed,
                    $"Sauvegarde impossible — restauration refusée : {backup.Message}",
                    integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Sauvegarde vérifiée impossible ({backup.Message}) — aucune restauration.", []);
            }

            using var transaction = connection.BeginTransaction();
            int changed;
            try
            {
                var setClauses = string.Join(", ", changes.Select(c => $"\"{c.Column}\" = ${c.Column}"));
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText =
                    $"UPDATE content SET {setClauses} WHERE ContentID = $contentId AND ContentType = '6';";
                command.Parameters.AddWithValue("$contentId", contentId);
                foreach (var change in changes)
                    command.Parameters.AddWithValue($"${change.Column}", change.NewValue);
                changed = command.ExecuteNonQuery();
            }
            catch
            {
                transaction.Rollback();
                throw;
            }

            if (changed != 1)
            {
                transaction.Rollback();
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.RolledBack,
                    $"Nombre de lignes modifiées inattendu ({changed} au lieu de 1) — rollback.",
                    integrityBefore, "");
                return new KoboWriteOutcome(false, syncId,
                    $"Restauration annulée : {changed} ligne(s) modifiée(s) au lieu d'une.", []);
            }

            transaction.Commit();

            try
            {
                foreach (var change in changes)
                {
                    // Journal de la restauration : oldValue = valeur présente
                    // avant la restauration, newValue = valeur d'origine
                    // rétablie (trace complète, dans les deux sens).
                    _journal.AddEntry(syncId, contentId, change.Column,
                        change.OldValue, change.NewValue, dbVersion,
                        $"restauration ciblée — intégrité avant : {integrityBefore}");
                }
            }
            catch (Exception ex)
            {
                refusals.Add($"journalisation incomplète ({ex.Message})");
            }

            // Idem PushMetadata : tout ce qui suit le COMMIT est indicatif.
            var integrityAfter = "";
            var afterOk = false;
            var postCommitWarning = "";
            try
            {
                (integrityAfter, afterOk) = CheckIntegrityOrFail(connection);
                _connections.EnsureDevicePresent(device);
            }
            catch (Exception ex) when (ex is KoboDeviceDisconnectedException or KoboDeviceAccessException
                or SqliteException)
            {
                postCommitWarning = $" — AVIS : contrôle après COMMIT interrompu ({ex.Message}) ; " +
                                    "la restauration est déjà appliquée sur la liseuse.";
            }

            var message = $"Restauration ciblée : {changes.Count} colonne(s) " +
                $"({string.Join(", ", changes.Select(c => c.Column))}).";
            if (refusals.Count > 0)
                message += " Refus : " + string.Join(" ; ", refusals) + ".";
            if (!afterOk && postCommitWarning.Length == 0)
                message += $" — AVIS : contrôle d'intégrité APRÈS en échec ({integrityAfter}).";
            message += postCommitWarning;

            try
            {
                _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Success, message,
                    integrityBefore, integrityAfter);
            }
            catch (Exception ex)
            {
                message += $" — AVIS : clôture du lot local impossible ({ex.Message}) ; " +
                           "la restauration a bien été committée sur la liseuse.";
            }
            return new KoboWriteOutcome(true, syncId, message, changes.Select(c => c.Column).ToList());
        }
        catch (KoboDeviceDisconnectedException ex)
        {
            return FailBatch(syncId, device, "Liseuse déconnectée pendant la restauration — transaction annulée.", ex.Message);
        }
        catch (KoboDeviceAccessException ex)
        {
            return FailBatch(syncId, device, "Accès à la base de la liseuse impossible — opération interrompue.", ex.Message);
        }
        catch (SqliteException ex)
        {
            return FailBatch(syncId, device, "Échec SQLite pendant la restauration — transaction annulée.", ex.Message);
        }
        catch (Exception ex)
        {
            return FailBatch(syncId, device, "Échec inattendu pendant la restauration — transaction annulée.", ex.Message);
        }
    }

    private KoboWriteOutcome FailBatch(string syncId, KoboDeviceInfo device, string statusMessage, string detail)
    {
        try
        {
            // Ligne d'audit garantie : un échec survenant avant l'ouverture du
            // lot (liseuse absente, base verrouillée, ouverture impossible) ne
            // doit pas disparaître sans trace. StartBatch est idempotent
            // (INSERT OR IGNORE) : un lot déjà ouvert n'est pas écrasé.
            _journal.StartBatch(syncId, device.DisplayLabel, 0);
            _journal.CompleteBatch(syncId, KoboWriteBatchStatuses.Failed,
                $"{statusMessage} ({detail})", "", "");
        }
        catch (Exception)
        {
            // Le journal local est lui-même indisponible : le message
            // d'échec retourne à l'appelant, c'est le seul signal possible.
        }
        return new KoboWriteOutcome(false, syncId, $"{statusMessage} ({detail})", []);
    }

    /// <summary>Valeurs actuelles de la liseuse pour les colonnes du journal
    /// (re-vérification + base de la restauration ciblée).</summary>
    private sealed record CurrentValues(string Isbn, string Title, string Attribution, string Series, string SeriesNumber);

    private static CurrentValues? ReadCurrentValues(SqliteConnection connection, string contentId)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT ISBN, Title, Attribution, Series, SeriesNumber
            FROM content WHERE ContentID = $contentId AND ContentType = '6';
            """;
        command.Parameters.AddWithValue("$contentId", contentId);
        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        return new CurrentValues(
            reader.IsDBNull(0) ? "" : reader.GetString(0),
            reader.IsDBNull(1) ? "" : reader.GetString(1),
            reader.IsDBNull(2) ? "" : reader.GetString(2),
            reader.IsDBNull(3) ? "" : reader.GetString(3),
            reader.IsDBNull(4) ? "" : reader.GetString(4));
    }

    private static string GetColumnValue(CurrentValues values, string column) => column switch
    {
        "Title" => values.Title,
        "Attribution" => values.Attribution,
        "Series" => values.Series,
        "SeriesNumber" => values.SeriesNumber,
        _ => "",
    };

    private sealed record ColumnChange(string Column, string OldValue, string NewValue);

    /// <summary>Diff local ↔ liseuse sur la liste blanche uniquement.
    /// Une valeur locale vide ou un placeholder n'efface JAMAIS une valeur de
    /// la liseuse (même garde que le plan de transfert) : on n'écrit que les
    /// valeurs locales réellement renseignées.</summary>
    private static List<ColumnChange> ComputeChanges(Book book, CurrentValues current)
    {
        var changes = new List<ColumnChange>();

        void AddIfDifferent(string column, string localValue)
        {
            if (!CanOverwriteDeviceValue(column, localValue))
                return;
            var deviceValue = GetColumnValue(current, column);
            if (!string.Equals(localValue, deviceValue, StringComparison.Ordinal))
                changes.Add(new ColumnChange(column, deviceValue, localValue));
        }

        AddIfDifferent("Title", book.Title);
        AddIfDifferent("Attribution", book.Author);
        AddIfDifferent("Series", book.Series);
        AddIfDifferent("SeriesNumber", book.VolumeNumber);
        return changes;
    }

    /// <summary>Une valeur locale vide/placeholder ne doit jamais écraser une
    /// valeur de la liseuse.</summary>
    internal static bool CanOverwriteDeviceValue(string column, string? localValue)
    {
        if (string.IsNullOrWhiteSpace(localValue))
            return false;
        if (column.Equals("Attribution", StringComparison.OrdinalIgnoreCase) &&
            (localValue == Book.PlaceholderAuthor || localValue == "Auteur inconnu"))
            return false;
        if (column.Equals("Title", StringComparison.OrdinalIgnoreCase) &&
            localValue == "Titre inconnu")
            return false;
        return true;
    }

    private static (string Message, bool Ok) CheckIntegrityOrFail(SqliteConnection connection)
    {
        var (ok, message) = KoboConnectionManager.CheckIntegrity(connection);
        return (message, ok);
    }

    private static int ReadDbVersion(SqliteConnection connection)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT version FROM DbVersion LIMIT 1;";
            var value = command.ExecuteScalar();
            return value is null ? 0 : Convert.ToInt32(value);
        }
        catch (SqliteException)
        {
            return 0; // table absente : version inconnue, jamais bloquant
        }
    }
}