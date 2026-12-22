using System.IO;
using System.Security.Cryptography;
using KoboLibrary.Models;
using KoboLibrary.Services.Epub;

namespace KoboLibrary.Services.Kobo;

/// <summary>Élément du plan de synchronisation métadonnées/couverture pour un
/// livre déjà physiquement présent sur la liseuse.</summary>
public sealed record KoboMetadataUpdatePlanEntry(
    Book Book,
    string ContentId,
    string DeviceFilePath,
    string ImageId,
    bool MetadataDiffers,
    bool EpubDiffers,
    bool CoverDiffers,
    IReadOnlyList<string> Details);

/// <summary>Plan (aucune écriture) des mises à jour métadonnées/couverture.</summary>
public sealed record KoboMetadataUpdatePlan(
    IReadOnlyList<KoboMetadataUpdatePlanEntry> Entries,
    IReadOnlyList<string> Warnings)
{
    public int ActionableCount => Entries.Count;
    public int MetadataUpdateCount => Entries.Count(e => e.MetadataDiffers);
    public int EpubUpdateCount => Entries.Count(e => e.EpubDiffers);
    public int CoverUpdateCount => Entries.Count(e => e.CoverDiffers);
}

public sealed record KoboMetadataSyncProgress(int Index, int Total, string Title, string Status);

public sealed record KoboMetadataBookResult(
    long BookId,
    string Title,
    bool Success,
    bool MetadataUpdated,
    bool EpubUpdated,
    bool CoverUpdated,
    string Message);

public sealed record KoboMetadataSyncResult(IReadOnlyList<KoboMetadataBookResult> Items)
{
    public int SuccessCount => Items.Count(i => i.Success);
    public int FailedCount => Items.Count(i => !i.Success);
    public int MetadataUpdatedCount => Items.Count(i => i.Success && i.MetadataUpdated);
    public int EpubUpdatedCount => Items.Count(i => i.Success && i.EpubUpdated);
    public int CoverUpdatedCount => Items.Count(i => i.Success && i.CoverUpdated);
}

/// <summary>
/// Synchronisation des MÉTADONNÉES et COUVERTURES locales vers la liseuse,
/// y compris pour des livres déjà présents :
/// <list type="bullet">
///   <item><description>métadonnées de la base Kobo (Title, Attribution,
///   Series, SeriesNumber) via <see cref="IKoboReplacementWriter"/> — writer
///   de remplacement contrôlé (sauvegarde vérifiée obligatoire, jamais
///   l'écriture WAL directe) ;</description></item>
///   <item><description>métadonnées + couverture intégrées dans le fichier
///   EPUB de la liseuse (OPF réécrit), original sauvegardé sur le PC avant
///   remplacement atomique ;</description></item>
///   <item><description>caches de couverture Kobo (`.kobo-images`,
///   fichiers JPEG) réécrits aux mêmes dimensions (N3_FULL en niveaux de
///   gris), originaux sauvegardés avant remplacement.</description></item>
/// </list>
/// Ne touche jamais aux données de lecture, annotations, mots ni aux
/// enregistrements de progression.
/// </summary>
public sealed class KoboMetadataCoverSyncService
{
    private readonly KoboConnectionManager _connections;
    private readonly IKoboReplacementWriter _replacementWriter;
    private readonly KoboBackupService _backup;
    private readonly EpubService _epubReader = new();
    private readonly EpubMetadataWriter _epubWriter = new();

    public KoboMetadataCoverSyncService(
        KoboConnectionManager connections,
        IKoboReplacementWriter replacementWriter,
        KoboBackupService backup)
    {
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(replacementWriter);
        ArgumentNullException.ThrowIfNull(backup);
        _connections = connections;
        _replacementWriter = replacementWriter;
        _backup = backup;
    }

    // ---- Plan (lecture seule) -------------------------------------------------

    public KoboMetadataUpdatePlan BuildPlan(
        KoboDeviceInfo device,
        IReadOnlyList<Book> localBooks,
        KoboCatalogReadResult catalog)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(catalog);

        var warnings = new List<string>();
        var entries = new List<KoboMetadataUpdatePlanEntry>();

        var byContentId = new Dictionary<string, KoboMatchedCatalogBook>(StringComparer.Ordinal);
        var byBinarySha = new Dictionary<string, KoboMatchedCatalogBook?>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in catalog.MatchedBooks)
        {
            if (match.DatabaseBook.Status != KoboCatalogItemStatus.PresentOnDevice)
                continue;
            byContentId.TryAdd(match.DatabaseBook.ContentId, match);
            var sha = match.PhysicalBook.BinarySha256;
            if (string.IsNullOrWhiteSpace(sha))
                continue;
            if (byBinarySha.ContainsKey(sha))
                byBinarySha[sha] = null; // plusieurs fichiers identiques : ambigu
            else
                byBinarySha[sha] = match;
        }

        var auxByContentId = ReadDeviceAux(device);

        foreach (var book in localBooks)
        {
            KoboMatchedCatalogBook? match = null;
            if (!string.IsNullOrWhiteSpace(book.KoboContentId))
                byContentId.TryGetValue(book.KoboContentId, out match);
            if (match is null && !string.IsNullOrWhiteSpace(book.FilePath) && File.Exists(book.FilePath))
            {
                try
                {
                    var sha = LibraryService.ComputeSha256(book.FilePath);
                    if (byBinarySha.TryGetValue(sha, out var bySha))
                        match = bySha;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Fichier local illisible : pas d'association possible par contenu.
                }
            }
            if (match is null)
                continue;

            var contentId = match.DatabaseBook.ContentId;
            var deviceFile = match.PhysicalBook.FullPath;
            auxByContentId.TryGetValue(contentId, out var aux);
            var imageId = aux?.ImageId ?? "";
            var details = new List<string>();

            var db = match.DatabaseBook;
            var seriesFloatDiffers = SeriesNumberFloatDiffers(book, aux?.SeriesNumberFloat);
            var seriesIdDiffers = SeriesIdDiffers(book, aux?.SeriesID);
            var metadataDiffers = DbMetadataDiffers(book, db) || seriesFloatDiffers || seriesIdDiffers;
            if (metadataDiffers)
            {
                var dbDiff = DescribeDbDiff(book, db);
                if (seriesFloatDiffers)
                    dbDiff += (dbDiff.Length == 0 ? "" : ", ") + "SeriesNumberFloat";
                if (seriesIdDiffers)
                    dbDiff += (dbDiff.Length == 0 ? "" : ", ") + "SeriesID";
                details.Add("métadonnées base Kobo différentes" + (dbDiff.Length == 0 ? "" : $" ({dbDiff})"));
            }

            EpubMetadata? current;
            try
            {
                current = _epubReader.ReadMetadata(deviceFile);
            }
            catch (Exception ex) when (ex is EpubFormatException or IOException or UnauthorizedAccessException
                or InvalidDataException)
            {
                warnings.Add($"« {book.Title} » : EPUB de la liseuse illisible ({ex.Message}) — ignoré.");
                continue;
            }

            var coverBytes = ReadLocalCover(book);
            if (coverBytes is not null && current.CoverImage is { Length: > 0 } existingCover &&
                !IsHigherOrEqualResolution(coverBytes, existingCover))
            {
                details.Add("couverture locale moins résolue que celle de l'EPUB — couverture existante conservée");
                warnings.Add($"« {book.Title} » : couverture locale moins résolue que celle de l'EPUB — couverture existante conservée.");
            }
            var desiredCover = ComputeDesiredCover(book, current.CoverImage);
            var embeddedMetadataDiffers = EpubMetadataDiffers(current, book, out var epubDiff);
            var embeddedCoverDiffers = desiredCover is not null && CoverBytesDiffer(current.CoverImage, desiredCover);
            var epubDiffers = embeddedMetadataDiffers || embeddedCoverDiffers;
            var coverDiffers = embeddedCoverDiffers;

            if (epubDiff.Length > 0)
                details.Add("EPUB : " + epubDiff);
            if (embeddedCoverDiffers)
                details.Add("couverture intégrée différente ou à normaliser au format Kobo (recadrage centré)");

            if (!metadataDiffers && !epubDiffers && !coverDiffers)
                continue;

            entries.Add(new KoboMetadataUpdatePlanEntry(
                book, contentId, deviceFile, imageId, metadataDiffers, epubDiffers, coverDiffers, details));
        }

        return new KoboMetadataUpdatePlan(entries, warnings);
    }

    // ---- Application ----------------------------------------------------------

    public KoboMetadataSyncResult Apply(
        KoboDeviceInfo device,
        KoboMetadataUpdatePlan plan,
        IProgress<KoboMetadataSyncProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(plan);

        var results = new List<KoboMetadataBookResult>();
        var total = plan.Entries.Count;
        var index = 0;
        foreach (var entry in plan.Entries)
        {
            index++;
            progress?.Report(new KoboMetadataSyncProgress(index, total, entry.Book.Title, "mise à jour"));
            results.Add(ApplyEntry(device, entry));
        }
        return new KoboMetadataSyncResult(results);
    }

    private KoboMetadataBookResult ApplyEntry(KoboDeviceInfo device, KoboMetadataUpdatePlanEntry entry)
    {
        var notes = new List<string>();
        var metadataUpdated = false;
        var epubUpdated = false;
        var coverUpdated = false;
        var success = true;
        var book = entry.Book;
        var coverBytes = ReadLocalCover(book);
        byte[]? desiredCover = null;
        if (entry.CoverDiffers || entry.EpubDiffers)
        {
            try
            {
                var currentMeta = _epubReader.ReadMetadata(entry.DeviceFilePath);
                desiredCover = ComputeDesiredCover(book, currentMeta.CoverImage);
            }
            catch (Exception ex) when (ex is EpubFormatException or IOException or UnauthorizedAccessException
                or InvalidDataException)
            {
                desiredCover = coverBytes; // repli : couverture locale brute
            }
        }

        // 1 — Fichier EPUB de la liseuse : métadonnées OPF + couverture
        // normalisée (recadrage centré au format Kobo) uniquement si elle a été
        // retenue (jamais dégrader avec une couverture locale moins résolue).
        var coverToWrite = entry.CoverDiffers ? (desiredCover ?? coverBytes) : null;
        if (entry.EpubDiffers)
        {
            var error = ReplaceDeviceEpub(entry.DeviceFilePath, book, coverToWrite);
            if (error is null)
            {
                epubUpdated = true;
                notes.Add("EPUB mis à jour (métadonnées/couverture intégrées)");
            }
            else
            {
                success = false;
                notes.Add("EPUB non mis à jour : " + error);
            }
        }

        // 2 — Caches de couverture Kobo (JPEG). Même si l'EPUB a échoué, une
        // couverture disponible peut encore rafraîchir l'affichage.
        if (coverToWrite is not null && entry.CoverDiffers && !string.IsNullOrEmpty(entry.ImageId))
        {
            var cacheError = UpdateCoverCache(device, entry.ImageId, coverToWrite, out var cacheCount);
            if (cacheError is null && cacheCount > 0)
            {
                coverUpdated = true;
                notes.Add($"{cacheCount} cache(s) de couverture mis à jour");
            }
            else if (cacheError is not null)
            {
                notes.Add("cache de couverture non mis à jour : " + cacheError);
            }
            else
            {
                notes.Add("aucun cache de couverture trouvé pour ce livre");
            }
        }
        else if (coverToWrite is not null && entry.CoverDiffers && string.IsNullOrEmpty(entry.ImageId))
        {
            notes.Add("cache de couverture non mis à jour : ImageId inconnu");
        }

        // 3 — Métadonnées bibliographiques de la base Kobo via le writer de
        // remplacement contrôlé (sauvegarde vérifiée obligatoire).
        if (entry.MetadataDiffers)
        {
            var outcome = _replacementWriter.ReplaceMetadata(
                new KoboReplacementRequest(WithContentId(book, entry.ContentId), device));
            if (outcome.Success)
            {
                if (outcome.ModifiedColumns.Count > 0)
                {
                    metadataUpdated = true;
                    notes.Add($"métadonnées base mises à jour ({string.Join(", ", outcome.ModifiedColumns)})");
                }
                else
                {
                    notes.Add("métadonnées base déjà à jour");
                }
            }
            else
            {
                success = false;
                notes.Add("métadonnées base non mises à jour : " + outcome.Message);
            }
        }

        var message = notes.Count == 0 ? "aucune modification" : string.Join(" ; ", notes);
        return new KoboMetadataBookResult(
            book.Id, book.Title, success, metadataUpdated, epubUpdated, coverUpdated, message);
    }

    /// <summary>Pour un EPUB nouvellement copié (pas encore indexé par Nickel) :
    /// intègre les métadonnées locales et la couverture dans le fichier de la
    /// liseuse avant le prochain scan USB. Aucune écriture base/cache.</summary>
    public KoboMetadataSyncResult EmbedInNewFiles(IReadOnlyList<KoboFileSyncItemResult> copiedItems)
    {
        var results = new List<KoboMetadataBookResult>();
        foreach (var item in copiedItems)
        {
            if (!item.CopiedToDevice || string.IsNullOrWhiteSpace(item.DestinationPath) ||
                !File.Exists(item.DestinationPath))
                continue;
            var notes = new List<string>();
            var epubUpdated = false;
            var success = true;
            try
            {
                var current = _epubReader.ReadMetadata(item.DestinationPath);
                var metadataDiffers = EpubMetadataDiffers(current, item.Book, out var diff);
                var desiredCover = ComputeDesiredCover(item.Book, current.CoverImage);
                var coverDiffers = desiredCover is not null && CoverBytesDiffer(current.CoverImage, desiredCover);
                var coverToWrite = coverDiffers ? desiredCover : null;
                if (metadataDiffers || coverDiffers)
                {
                    var error = ReplaceNewEpub(item.DestinationPath, item.Book, coverToWrite);
                    if (error is null)
                    {
                        epubUpdated = true;
                        notes.Add("métadonnées/couverture intégrées dans le nouvel EPUB");
                    }
                    else
                    {
                        success = false;
                        notes.Add("intégration impossible : " + error);
                    }
                }
                else
                {
                    notes.Add("EPUB déjà conforme");
                }
            }
            catch (Exception ex) when (ex is EpubFormatException or IOException or UnauthorizedAccessException
                or InvalidDataException)
            {
                success = false;
                notes.Add("lecture impossible : " + ex.Message);
            }
            results.Add(new KoboMetadataBookResult(
                item.Book.Id, item.Book.Title, success, false, epubUpdated, false,
                string.Join(" ; ", notes)));
        }
        return new KoboMetadataSyncResult(results);
    }

    // ---- Fichiers EPUB --------------------------------------------------------

    private string? ReplaceDeviceEpub(string deviceFilePath, Book book, byte[]? coverBytes)
    {
        var backup = BackupFile(deviceFilePath, "EpubOriginals");
        if (backup is null)
            return "sauvegarde de l'original impossible — fichier non modifié";

        var temp = deviceFilePath + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            _epubWriter.Rewrite(deviceFilePath, temp, book, coverBytes);
            var verifyError = VerifyRewrittenEpub(temp, book, coverBytes);
            if (verifyError is not null)
            {
                TryDelete(temp);
                return "vérification du nouvel EPUB en échec : " + verifyError;
            }
            var expectedSha = ComputeSha256(temp);
            var expectedSize = new FileInfo(temp).Length;
            File.Move(temp, deviceFilePath, overwrite: true);
            if (!File.Exists(deviceFilePath) || new FileInfo(deviceFilePath).Length != expectedSize ||
                ComputeSha256(deviceFilePath) != expectedSha)
                return "vérification après remplacement en échec (taille/SHA-256)";
            return null;
        }
        catch (Exception ex) when (ex is EpubFormatException or IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            TryDelete(temp);
            return ex.Message;
        }
    }

    private string? ReplaceNewEpub(string destinationPath, Book book, byte[]? coverBytes)
    {
        var temp = destinationPath + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            _epubWriter.Rewrite(destinationPath, temp, book, coverBytes);
            var verifyError = VerifyRewrittenEpub(temp, book, coverBytes);
            if (verifyError is not null)
            {
                TryDelete(temp);
                return "vérification en échec : " + verifyError;
            }
            var expectedSha = ComputeSha256(temp);
            var expectedSize = new FileInfo(temp).Length;
            File.Move(temp, destinationPath, overwrite: true);
            if (!File.Exists(destinationPath) || new FileInfo(destinationPath).Length != expectedSize ||
                ComputeSha256(destinationPath) != expectedSha)
                return "vérification après remplacement en échec";
            return null;
        }
        catch (Exception ex) when (ex is EpubFormatException or IOException or UnauthorizedAccessException
            or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            TryDelete(temp);
            return ex.Message;
        }
    }

    private string? VerifyRewrittenEpub(string path, Book book, byte[]? coverBytes)
    {
        var meta = _epubReader.ReadMetadata(path);
        if (!string.IsNullOrWhiteSpace(book.Title) &&
            !string.Equals(meta.Title?.Trim(), book.Title.Trim(), StringComparison.Ordinal))
            return $"titre relu « {meta.Title} » différent de « {book.Title} »";
        if (coverBytes is not null && CoverBytesDiffer(meta.CoverImage, coverBytes))
            return "couverture relue différente de la couverture locale";
        return null;
    }

    // ---- Caches de couverture Kobo -------------------------------------------

    /// <summary>La couverture locale ne remplace celle de l'EPUB que si sa
    /// résolution (aire en pixels) est au moins égale : les couvertures
    /// téléchargées de certains fournisseurs sont de petites miniatures
    /// (ex. 128×198) qui dégraderaient la couverture d'origine haute
    /// résolution.</summary>
    private static bool IsHigherOrEqualResolution(byte[] candidate, byte[] existing)
    {
        try
        {
            var (candidateWidth, candidateHeight) = KoboCoverImageRenderer.ReadDimensions(candidate);
            var (existingWidth, existingHeight) = KoboCoverImageRenderer.ReadDimensions(existing);
            return (long)candidateWidth * candidateHeight >= (long)existingWidth * existingHeight;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
        {
            return false;
        }
    }

    /// <summary>Couverture à intégrer sur la liseuse : la couverture locale si
    /// sa résolution est au moins égale à la couverture existante (sinon la
    /// couverture existante conservée), puis normalisée au rapport du cadre
    /// Kobo (355×479, recadrage centré) pour qu'elle remplisse la vignette sans
    /// bandes noires. Retourne null si aucune couverture n'est disponible.
    /// Les images de moins de 32 px (tests, miniatures) ne sont pas
    /// retraitées.</summary>
    private static byte[]? ComputeDesiredCover(Book book, byte[]? existingCover)
    {
        var local = ReadLocalCover(book);
        byte[]? chosen = null;
        if (local is not null)
        {
            if (existingCover is null || existingCover.Length == 0 ||
                IsHigherOrEqualResolution(local, existingCover))
                chosen = local;
        }
        chosen ??= existingCover;
        if (chosen is null || chosen.Length == 0)
            return null;

        try
        {
            var (width, height) = KoboCoverImageRenderer.ReadDimensions(chosen);
            if (width < 32 || height < 32)
                return chosen;
            var aspectOk = KoboCoverImageRenderer.IsAspectRatio(chosen, 355, 479, 0.005);
            var bigEnough = width >= KoboCoverImageRenderer.MinNormalizedWidth &&
                            height >= KoboCoverImageRenderer.MinNormalizedHeight;
            if (aspectOk && bigEnough)
                return chosen;
            return KoboCoverImageRenderer.NormalizeToFrame(chosen);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or NotSupportedException or InvalidOperationException or ArgumentException or FormatException)
        {
            return chosen;
        }
    }

    private static bool SeriesNumberFloatDiffers(Book book, string? deviceFloatText)
    {
        if (!KoboContentWriter.CanOverwriteDeviceValue("SeriesNumber", book.VolumeNumber))
            return false;
        var normalized = book.VolumeNumber.Trim().Replace(',', '.');
        if (!double.TryParse(normalized, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var desired) ||
            double.IsNaN(desired) || double.IsInfinity(desired))
            return false;
        if (string.IsNullOrWhiteSpace(deviceFloatText))
            return true;
        return !double.TryParse(deviceFloatText, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var current) ||
               !current.Equals(desired);
    }

    private static bool SeriesIdDiffers(Book book, string? deviceSeriesId)
    {
        if (!KoboContentWriter.CanOverwriteDeviceValue("Series", book.Series))
            return false;
        return !string.Equals((deviceSeriesId ?? "").Trim(), book.Series.Trim(), StringComparison.Ordinal);
    }

    private string? UpdateCoverCache(KoboDeviceInfo device, string imageId, byte[] coverBytes, out int updated)
    {
        updated = 0;
        var files = FindCoverCacheFiles(device, imageId);
        if (files.Count == 0)
            return null;
        foreach (var file in files)
        {
            var backup = BackupFile(file, "CoverCacheOriginals");
            if (backup is null)
                return "sauvegarde du cache impossible — " + Path.GetFileName(file);
            var temp = file + ".part-" + Guid.NewGuid().ToString("N");
            try
            {
                var existing = File.ReadAllBytes(file);
                var (width, height) = KoboCoverImageRenderer.ReadDimensions(existing);
                var rendered = KoboCoverImageRenderer.RenderJpeg(
                    coverBytes, width, height, IsFullScreenCache(file));
                File.WriteAllBytes(temp, rendered);
                if (ComputeSha256(temp) != ComputeSha256Bytes(rendered))
                {
                    TryDelete(temp);
                    return "vérification du cache temporaire en échec";
                }
                File.Move(temp, file, overwrite: true);
                if (!File.Exists(file) || ComputeSha256(file) != ComputeSha256Bytes(rendered))
                    return "vérification du cache après remplacement en échec";
                updated++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or NotSupportedException or InvalidOperationException)
            {
                TryDelete(temp);
                return ex.Message;
            }
        }
        return null;
    }

    private static bool IsFullScreenCache(string path) =>
        Path.GetFileName(path).EndsWith(" - N3_FULL.parsed", StringComparison.OrdinalIgnoreCase);

    private static List<string> FindCoverCacheFiles(KoboDeviceInfo device, string imageId)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(imageId))
            return result;
        var root = Path.Combine(KoboPlacement.DeviceRoot(device), ".kobo-images");
        if (!Directory.Exists(root))
            return result;
        try
        {
            var prefix = imageId + " - ";
            foreach (var file in Directory.EnumerateFiles(root, "*.parsed", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    result.Add(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Racine de cache illisible : aucun cache mis à jour.
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    // ---- Base Kobo (lecture seule pour le plan / ImageId) ---------------------

    private sealed record DeviceAux(string ImageId, string SeriesNumberFloat, string SeriesID);

    private Dictionary<string, DeviceAux> ReadDeviceAux(KoboDeviceInfo device)
    {
        var result = new Dictionary<string, DeviceAux>(StringComparer.Ordinal);
        try
        {
            using var connection = _connections.OpenForDiagnostics(device);
            var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var pragma = connection.CreateCommand())
            {
                pragma.CommandText = "PRAGMA table_info(content);";
                using var reader = pragma.ExecuteReader();
                while (reader.Read())
                    columns.Add(reader.GetString(1));
            }
            if (!columns.Contains("ContentID"))
                return result;
            var imageExpr = columns.Contains("ImageId") ? "ImageId" : "NULL";
            var floatExpr = columns.Contains("SeriesNumberFloat") ? "SeriesNumberFloat" : "NULL";
            var seriesIdExpr = columns.Contains("SeriesID") ? "SeriesID" : "NULL";
            using var command = connection.CreateCommand();
            command.CommandText =
                $"SELECT ContentID, {imageExpr}, {floatExpr}, {seriesIdExpr} FROM content " +
                "WHERE TRIM(COALESCE(ContentType, '')) = '6';";
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                var id = rows.IsDBNull(0) ? "" : rows.GetValue(0)?.ToString() ?? "";
                var imageId = rows.IsDBNull(1) ? "" : rows.GetValue(1)?.ToString() ?? "";
                var seriesFloat = rows.IsDBNull(2) ? "" : rows.GetValue(2)?.ToString() ?? "";
                var seriesId = rows.IsDBNull(3) ? "" : rows.GetValue(3)?.ToString() ?? "";
                if (id.Length > 0)
                    result[id] = new DeviceAux(imageId, seriesFloat, seriesId);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or KoboDeviceAccessException
            or KoboDeviceDisconnectedException)
        {
            // Colonnes auxiliaires indisponibles : métadonnées/EPUB traités, caches ignorés.
        }
        return result;
    }

    private string? BackupFile(string sourcePath, string category)
    {
        try
        {
            var folder = Path.Combine(_backup.BackupFolder, category,
                DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(folder);
            var destination = Path.Combine(folder, Path.GetFileName(sourcePath));
            var originalSize = new FileInfo(sourcePath).Length;
            var originalSha = ComputeSha256(sourcePath);
            File.Copy(sourcePath, destination, overwrite: false);
            if (new FileInfo(destination).Length != originalSize || ComputeSha256(destination) != originalSha)
            {
                TryDelete(destination);
                return null;
            }
            return destination;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // ---- Comparaisons ---------------------------------------------------------

    private static bool DbMetadataDiffers(Book book, KoboCatalogBook db)
    {
        return WritableDiffers("Title", book.Title, db.Title)
            || WritableDiffers("Attribution", book.Author, db.Author)
            || WritableDiffers("Series", book.Series, db.Series)
            || WritableDiffers("SeriesNumber", book.VolumeNumber, db.SeriesNumber);

        static bool WritableDiffers(string column, string? local, string current) =>
            KoboContentWriter.CanOverwriteDeviceValue(column, local) &&
            !string.Equals(local, current, StringComparison.Ordinal);
    }

    private static string DescribeDbDiff(Book book, KoboCatalogBook db)
    {
        var parts = new List<string>();
        if (KoboContentWriter.CanOverwriteDeviceValue("Title", book.Title) && book.Title != db.Title)
            parts.Add("titre");
        if (KoboContentWriter.CanOverwriteDeviceValue("Attribution", book.Author) && book.Author != db.Author)
            parts.Add("auteur");
        if (KoboContentWriter.CanOverwriteDeviceValue("Series", book.Series) && book.Series != db.Series)
            parts.Add("série");
        if (KoboContentWriter.CanOverwriteDeviceValue("SeriesNumber", book.VolumeNumber) &&
            book.VolumeNumber != db.SeriesNumber)
            parts.Add("tome");
        return parts.Count == 0 ? "" : " (" + string.Join(", ", parts) + ")";
    }

    private static bool EpubMetadataDiffers(EpubMetadata current, Book book, out string detail)
    {
        var diffs = new List<string>();
        if (!string.IsNullOrWhiteSpace(book.Title) && !Same(current.Title, book.Title))
            diffs.Add("titre");
        var author = book.Author?.Trim() ?? "";
        if (!string.IsNullOrWhiteSpace(author) && author != Book.PlaceholderAuthor &&
            author != "Auteur inconnu")
        {
            var currentAuthors = string.Join(", ", current.Authors.Select(a => a.Trim()));
            if (!Same(currentAuthors, author))
                diffs.Add("auteur");
        }
        if (!string.IsNullOrWhiteSpace(book.Series))
        {
            if (!Same(current.Series, book.Series))
                diffs.Add("série");
            if (!string.IsNullOrWhiteSpace(book.VolumeNumber) && !Same(current.VolumeNumber, book.VolumeNumber))
                diffs.Add("tome");
        }
        if (!string.IsNullOrWhiteSpace(book.Isbn) && !Same(current.Isbn, book.Isbn))
            diffs.Add("ISBN");
        if (!string.IsNullOrWhiteSpace(book.Language) && !Same(current.Language, book.Language))
            diffs.Add("langue");
        if (!string.IsNullOrWhiteSpace(book.Publisher) && !Same(current.Publisher, book.Publisher))
            diffs.Add("éditeur");
        if (!string.IsNullOrWhiteSpace(book.PublishedDate) && !Same(current.PublishedDate, book.PublishedDate))
            diffs.Add("date");
        if (!string.IsNullOrWhiteSpace(book.Description) && !Same(current.Description, book.Description))
            diffs.Add("description");
        detail = diffs.Count == 0 ? "" : string.Join(", ", diffs) + " différent(s) dans l'EPUB";
        return diffs.Count > 0;

        static bool Same(string? a, string? b) =>
            string.Equals(a?.Trim() ?? "", b?.Trim() ?? "", StringComparison.Ordinal);
    }

    private static bool CoverBytesDiffer(byte[]? current, byte[] local) =>
        current is null || !current.AsSpan().SequenceEqual(local);

    private static byte[]? ReadLocalCover(Book book)
    {
        if (string.IsNullOrWhiteSpace(book.CoverPath) || !File.Exists(book.CoverPath))
            return null;
        try
        {
            var bytes = File.ReadAllBytes(book.CoverPath);
            return bytes.Length == 0 ? null : bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Book WithContentId(Book book, string contentId) => new()
    {
        Id = book.Id,
        Title = book.Title,
        Author = book.Author,
        Series = book.Series,
        VolumeNumber = book.VolumeNumber,
        Isbn = book.Isbn,
        KoboContentId = contentId,
    };

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string ComputeSha256Bytes(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
