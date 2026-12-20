using System.IO;
using KoboLibrary.Models;
using KoboLibrary.Services.Epub;

namespace KoboLibrary.Services.Kobo;

/// <summary>Catégorie d'une entrée dans le plan de synchronisation physique.
/// Seul <see cref="NewToSend"/> est copié sur la liseuse (aucune écriture dans
/// KoboReader.sqlite ; Nickel importe au prochain scan USB). Les livres déjà
/// présents restent à leur emplacement actuel — aucune réorganisation.</summary>
public enum KoboPlacementKind
{
    /// <summary>Aucun candidat de contenu/métadonnée : nouveau livre à envoyer.</summary>
    NewToSend,

    /// <summary>SHA-256 binaire identique à un fichier déjà présent : même
    /// fichier avec certitude.</summary>
    AlreadyPresentBinary,

    /// <summary>Empreinte structurelle complète identique (contenu EPUB
    /// identique malgré un conteneur ZIP différent) : très forte confiance.</summary>
    AlreadyPresentStructural,

    /// <summary>Empreinte structurelle secondaire ou textuelle identique :
    /// correspondance forte ou probable, à examiner — pas une certitude.</summary>
    ProbableMatch,

    /// <summary>Plusieurs candidats de même niveau, ou candidat uniquement
    /// métadonnées/lien sans empreinte de contenu concordante.</summary>
    Ambiguous,

    /// <summary>Collision de chemin/cible ou destination déjà occupée par un
    /// contenu différent : jamais d'écrasement.</summary>
    Conflict,

    /// <summary>Opération impossible (volume inaccessible, EPUB local
    /// invalide/illisible…).</summary>
    Impossible,
}

public sealed record KoboPlacementEntry(
    Book Book,
    string? DeviceContentId,
    KoboPlacementKind Kind,
    string Summary,
    string TargetRelativePath,
    string TargetFullPath,
    IReadOnlyList<string> Details,
    bool Executable);

public sealed record KoboPlacementPlan(IReadOnlyList<KoboPlacementEntry> Entries)
{
    public int NewCount => Entries.Count(e => e.Kind == KoboPlacementKind.NewToSend);
    public int AlreadyPresentBinaryCount => Entries.Count(e => e.Kind == KoboPlacementKind.AlreadyPresentBinary);
    public int AlreadyPresentStructuralCount => Entries.Count(e => e.Kind == KoboPlacementKind.AlreadyPresentStructural);
    public int AlreadyPresentCount => AlreadyPresentBinaryCount + AlreadyPresentStructuralCount;
    public int ProbableMatchCount => Entries.Count(e => e.Kind == KoboPlacementKind.ProbableMatch);
    public int AmbiguousCount => Entries.Count(e => e.Kind == KoboPlacementKind.Ambiguous);
    public int ConflictCount => Entries.Count(e => e.Kind == KoboPlacementKind.Conflict);
    public int ImpossibleCount => Entries.Count(e => e.Kind == KoboPlacementKind.Impossible);
    public int ExecutableCount => Entries.Count(e => e.Executable);
}

/// <summary>
/// Chemin physique des NOUVEAUX livres sur la liseuse et rapprochement par
/// empreintes EPUB. Structure cible (noms de dossiers en anglais, métadonnées
/// dans leur langue d'origine) : <c>KoboLibrary/Author/[Series/]Book/Book.epub</c>.
///
/// <para>Ordre de rapprochement (le contenu prime toujours sur les
/// métadonnées) : 1) SHA-256 binaire identique → « Déjà présent » ;
/// 2) empreinte structurelle complète identique → « Déjà présent — contenu
/// identique » ; 3) empreinte structurelle secondaire identique → « Correspondance
/// probable » ; 4) empreinte textuelle identique → « Correspondance probable »
/// (non certaine) ; 5) métadonnées/lien Kobo → candidat « Ambigu » uniquement.
/// Plusieurs candidats de même niveau = « Ambigu ». Aucun candidat = « Nouveau ».
/// Les livres déjà présents ne sont JAMAIS déplacés ni supprimés.</para>
/// </summary>
public static class KoboPlacement
{
    public const string LibraryFolder = "KoboLibrary";
    public const string UnknownAuthor = "Auteur inconnu";

    /// <summary>Racine du volume Kobo (normalisée pour un lecteur « D: »).</summary>
    public static string DeviceRoot(KoboDeviceInfo device)
    {
        var root = device?.DrivePath ?? "";
        root = root.Trim();
        if (root.Length == 2 && root[1] == ':')
            root += Path.DirectorySeparatorChar;
        return string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root);
    }

    /// <summary>Chemin relatif cible pour un livre local (sans la racine du
    /// volume). Extension conservée ; auteur/série/titre nettoyés pour
    /// Windows/FAT32 sans jamais traduire les métadonnées.</summary>
    public static string BuildRelativePath(Book book)
    {
        var author = SanitizeSegment(string.IsNullOrWhiteSpace(book.Author) ? UnknownAuthor : book.Author);
        var title = SanitizeSegment(string.IsNullOrWhiteSpace(book.Title) ? "Sans titre" : book.Title);
        var extension = BookExtension(book.FilePath);

        var segments = new List<string> { LibraryFolder, author };
        if (!string.IsNullOrWhiteSpace(book.Series))
            segments.Add(SanitizeSegment(book.Series));
        segments.Add(title);
        segments.Add(title + extension);
        return Path.Combine(segments.ToArray());
    }

    /// <summary>Extension conservée d'un fichier EPUB local : reconnaît la
    /// double extension Kobo « .kepub.epub » avant « .epub », sinon l'extension
    /// du chemin, avec repli « .epub ».</summary>
    public static string BookExtension(string filePath)
    {
        var name = Path.GetFileName(filePath ?? "");
        if (name.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase))
            return ".kepub.epub";
        var extension = Path.GetExtension(filePath);
        if (string.IsNullOrWhiteSpace(extension) || extension.Length > 10)
            return ".epub";
        return extension;
    }

    /// <summary>Nettoie un nom de dossier/fichier pour Windows et FAT32 :
    /// caractères interdits remplacés, points/espaces de fin retirés, longueur
    /// bornée. Ne traduit jamais le contenu.</summary>
    public static string SanitizeSegment(string value)
    {
        var sanitized = (value ?? "").Trim();
        foreach (var c in Path.GetInvalidFileNameChars())
            sanitized = sanitized.Replace(c, '-');
        foreach (var c in new[] { '"', '*', ':', '<', '>', '?', '\\', '/', '|' })
            sanitized = sanitized.Replace(c, '-');
        while (sanitized.Contains("--"))
            sanitized = sanitized.Replace("--", "-");
        sanitized = sanitized.Trim().TrimEnd('.', ' ');
        if (sanitized.Length == 0)
            sanitized = "Sans nom";
        if (sanitized.Length > 120)
            sanitized = sanitized[..120].TrimEnd('.', ' ');
        return sanitized;
    }

    /// <summary>Construit le plan de synchronisation (empreintes calculées en
    /// lecture seule ; aucune écriture).</summary>
    public static KoboPlacementPlan Build(
        IReadOnlyList<Book> localBooks,
        IReadOnlyList<KoboCatalogBook> catalog,
        KoboDeviceInfo device,
        EpubFingerprintService? fingerprintService = null)
    {
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(device);
        var fingerprints = fingerprintService ?? new EpubFingerprintService();

        var root = DeviceRoot(device);
        var cache = new Dictionary<string, EpubFingerprint?>(StringComparer.OrdinalIgnoreCase);
        EpubFingerprint? Fingerprint(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;
            if (cache.TryGetValue(path, out var cached))
                return cached;
            EpubFingerprint? result;
            try
            {
                result = fingerprints.Compute(path);
            }
            catch (EpubFormatException)
            {
                result = null;
            }
            cache[path] = result;
            return result;
        }

        var deviceById = new Dictionary<string, KoboCatalogBook>(StringComparer.Ordinal);
        foreach (var entry in catalog)
            deviceById.TryAdd(entry.ContentId, entry);

        // Livres physiquement présents sur la liseuse, avec empreintes calculées
        // sur les fichiers réels (lecture seule).
        var present = new List<(KoboCatalogBook Entry, EpubFingerprint Fingerprint)>();
        foreach (var entry in catalog.Where(c => c.Status == KoboCatalogItemStatus.PresentOnDevice))
        {
            var fp = Fingerprint(entry.LocalFullPath);
            if (fp is not null)
                present.Add((entry, fp));
        }
        var allDeviceBooks = catalog
            .Select(c => new DeviceBook(c.ContentId, c.Title, c.Author, c.Isbn))
            .ToList();

        var byTarget = new Dictionary<string, List<Book>>(StringComparer.OrdinalIgnoreCase);
        foreach (var book in localBooks)
        {
            var rel = BuildRelativePath(book);
            if (!byTarget.TryGetValue(rel, out var list))
                byTarget[rel] = list = [];
            list.Add(book);
        }
        var collidingTargets = byTarget
            .Where(kv => kv.Value.Count > 1)
            .Select(kv => kv.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var entries = new List<KoboPlacementEntry>();
        foreach (var book in localBooks)
        {
            var rel = BuildRelativePath(book);
            var full = string.IsNullOrEmpty(root) ? "" : Path.Combine(root, rel);

            if (string.IsNullOrEmpty(root))
            {
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Impossible,
                    "Impossible", rel, "",
                    ["Volume de la liseuse non accessible."], false));
                continue;
            }

            if (collidingTargets.Contains(rel))
            {
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Conflict,
                    "Conflit", rel, full,
                    [$"Collision de nom avec un autre livre local : {rel}"], false));
                continue;
            }

            var localFp = Fingerprint(book.FilePath);
            if (localFp is null)
            {
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Impossible,
                    "Impossible", rel, full,
                    [$"Fichier local introuvable ou EPUB invalide : {book.FilePath}"], false));
                continue;
            }

            // 0) Destination déjà occupée (idempotence même avant scan Nickel,
            //    ou collision avec un fichier différent → jamais d'écrasement).
            if (File.Exists(full))
            {
                var targetFp = Fingerprint(full);
                if (targetFp is not null && targetFp.BinarySha256 == localFp.BinarySha256)
                {
                    entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.AlreadyPresentBinary,
                        "Déjà présent", rel, full,
                        [$"Fichier identique déjà présent à la destination : {rel}"], false));
                    continue;
                }
                if (targetFp is not null && targetFp.StructuralSha256 == localFp.StructuralSha256)
                {
                    entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.AlreadyPresentStructural,
                        "Déjà présent — contenu identique", rel, full,
                        [$"Contenu identique déjà présent à la destination (conteneur ZIP différent) : {rel}"], false));
                    continue;
                }
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Conflict,
                    "Conflit", rel, full,
                    [$"Un fichier différent occupe déjà la destination : {rel}"], false));
                continue;
            }

            // 1) SHA-256 binaire identique.
            var binaryMatches = present.Where(p => p.Fingerprint.BinarySha256 == localFp.BinarySha256).ToList();
            if (binaryMatches.Count > 0)
            {
                AddMatch(entries, book, rel, full, binaryMatches, localFp, KoboPlacementKind.AlreadyPresentBinary,
                    "Déjà présent", "SHA-256 binaire identique");
                continue;
            }

            // 2) Empreinte structurelle complète identique.
            var structuralMatches = present
                .Where(p => p.Fingerprint.StructuralSha256 == localFp.StructuralSha256)
                .ToList();
            if (structuralMatches.Count > 0)
            {
                AddMatch(entries, book, rel, full, structuralMatches, localFp, KoboPlacementKind.AlreadyPresentStructural,
                    "Déjà présent — contenu identique", "empreinte structurelle complète identique (conteneur ZIP différent)");
                continue;
            }

            // 3) Empreinte structurelle secondaire identique (exclusions documentées).
            var secondaryMatches = present
                .Where(p => p.Fingerprint.StructuralSecondarySha256 == localFp.StructuralSecondarySha256)
                .ToList();
            if (secondaryMatches.Count > 0)
            {
                AddMatch(entries, book, rel, full, secondaryMatches, localFp, KoboPlacementKind.ProbableMatch,
                    "Correspondance probable", "empreinte structurelle secondaire identique (exclusions documentées : " +
                    string.Join(", ", EpubFingerprintService.SecondaryExcludedResources) + ") — correspondance forte à examiner");
                continue;
            }

            // 4) Empreinte textuelle identique (indice secondaire, jamais certain).
            var textMatches = localFp.ChapterCount > 0
                ? present.Where(p => p.Fingerprint.ChapterCount > 0 &&
                                     p.Fingerprint.TextSha256 == localFp.TextSha256).ToList()
                : [];
            if (textMatches.Count > 0)
            {
                AddMatch(entries, book, rel, full, textMatches, localFp, KoboPlacementKind.ProbableMatch,
                    "Correspondance probable", "empreinte textuelle identique — correspondance probable, non certaine");
                continue;
            }

            // 5) Métadonnées / lien Kobo : critères complémentaires uniquement,
            //    jamais une fusion automatique → candidat ambigu à examiner.
            var metadataCandidates = FindMetadataCandidates(book, present, deviceById, allDeviceBooks);
            if (metadataCandidates.Count > 0)
            {
                entries.Add(new KoboPlacementEntry(book, metadataCandidates[0].ContentId, KoboPlacementKind.Ambiguous,
                    "Ambigu", rel, full,
                    [
                        $"Aucune empreinte de contenu concordante ; {metadataCandidates.Count} candidat(s) métadonnées/lien :",
                        .. metadataCandidates.Select(c => $"  • « {c.Title} » ({c.ContentId})"),
                        "Aucune fusion ni copie automatique — intervention manuelle requise.",
                    ], false));
                continue;
            }

            entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.NewToSend,
                "Nouveau", rel, full,
                ["Nouveau livre à copier dans KoboLibrary ; Nickel l'importera au prochain scan USB (aucune écriture dans KoboReader.sqlite)."], true));
        }

        return new KoboPlacementPlan(entries);
    }

    private static void AddMatch(
        List<KoboPlacementEntry> entries, Book book, string rel, string full,
        List<(KoboCatalogBook Entry, EpubFingerprint Fingerprint)> matches,
        EpubFingerprint localFp, KoboPlacementKind singleKind, string singleSummary, string reason)
    {
        if (matches.Count > 1)
        {
            entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Ambiguous,
                "Ambigu", rel, full,
                [
                    $"{matches.Count} correspondances de même niveau ({reason}) :",
                    .. matches.Select(m => $"  • « {m.Entry.Title} » ({m.Entry.ContentId}) — {m.Entry.LocalRelativePath}"),
                    "Aucune fusion ni copie automatique — intervention manuelle requise.",
                ], false));
            return;
        }

        var match = matches[0];
        entries.Add(new KoboPlacementEntry(book, match.Entry.ContentId, singleKind, singleSummary, rel, full,
            [
                $"{reason} avec « {match.Entry.Title} » ({match.Entry.ContentId})",
                $"Fichier existant : {match.Entry.LocalRelativePath}",
                "Le livre existant reste à son emplacement actuel (aucun déplacement ni suppression).",
            ], false));
    }

    private static List<DeviceBook> FindMetadataCandidates(
        Book book,
        IReadOnlyList<(KoboCatalogBook Entry, EpubFingerprint Fingerprint)> present,
        IReadOnlyDictionary<string, KoboCatalogBook> deviceById,
        IReadOnlyList<DeviceBook> allDeviceBooks)
    {
        var candidates = new List<DeviceBook>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Add(string id, string title, string author, string? isbn)
        {
            if (seen.Add(id))
                candidates.Add(new DeviceBook(id, title, author, isbn));
        }

        // Lien Kobo connu (association existante), même si le contenu diffère.
        if (!string.IsNullOrWhiteSpace(book.KoboContentId) &&
            deviceById.TryGetValue(book.KoboContentId, out var linked))
            Add(linked.ContentId, linked.Title, linked.Author, linked.Isbn);

        // Correspondances de métadonnées fiables (score > 40, hors « édition
        // différente » ; le titre seul/score 50 n'est pas retenu comme preuve).
        var (autoLinks, suggestions) = KoboBookMatcher.Match([book], allDeviceBooks);
        if (autoLinks.TryGetValue(book.Id, out var autoId))
        {
            var entry = deviceById[autoId];
            Add(entry.ContentId, entry.Title, entry.Author, entry.Isbn);
        }
        foreach (var s in suggestions.Where(s => s.Score > 40))
        {
            if (deviceById.TryGetValue(s.DeviceContentId, out var entry))
                Add(entry.ContentId, entry.Title, entry.Author, entry.Isbn);
        }

        var presentEntries = present.Select(p => p.Entry).ToList();
        var fuzzy = KoboSimilarity.FindFuzzyCandidate(book, presentEntries);
        if (fuzzy is not null && deviceById.TryGetValue(fuzzy.DeviceContentId, out var fuzzyEntry))
            Add(fuzzyEntry.ContentId, fuzzyEntry.Title, fuzzyEntry.Author, fuzzyEntry.Isbn);

        return candidates;
    }
}
