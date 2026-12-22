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
    /// <summary>Aucun candidat crédible : nouveau livre à envoyer.</summary>
    NewToSend,

    /// <summary>SHA-256 binaire identique à un fichier physique présent : même
    /// fichier avec certitude.</summary>
    AlreadyPresentBinary,

    /// <summary>Empreinte structurelle complète identique (contenu EPUB
    /// identique malgré un conteneur ZIP différent).</summary>
    AlreadyPresentStructural,

    /// <summary>Correspondance forte mais non certaine (empreinte secondaire,
    /// textuelle, ISBN+auteur ou titre+auteur compatible) — jamais assimilée
    /// automatiquement à une présence physique.</summary>
    ProbableMatch,

    /// <summary>Plusieurs candidats crédibles de même niveau.</summary>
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
/// empreintes EPUB. Structure cible : <c>KoboLibrary/Author/[Series/]Book/Book.epub</c>.
///
/// <para>Le rapprochement porte UNIQUEMENT sur les fichiers physiques réels du
/// volume (jamais sur les références distantes UUID ni sur les entrées SQL
/// orphelines sans fichier). Priorités : 1) SHA-256 binaire ; 2) empreinte
/// structurelle complète ; 3) empreinte textuelle ; 4) ISBN identique + auteur
/// compatible ; 5) titre normalisé/proche + auteur compatible ; 6) plusieurs
/// candidats crédibles = ambigu ; 7) aucun = nouveau. Les correspondances
/// 3/4/5 sont « Correspondance probable » et ne sont jamais assimilées à une
/// présence physique ni copiées.</para>
/// </summary>
public static class KoboPlacement
{
    public const string LibraryFolder = "KoboLibrary";
    public const string UnknownAuthor = "Auteur inconnu";

    private sealed record Candidate(
        string FullPath,
        string RelativePath,
        string Title,
        string Author,
        string? Isbn,
        string? ContentId,
        EpubFingerprint Fingerprint);

    public static string DeviceRoot(KoboDeviceInfo device)
    {
        var root = device?.DrivePath ?? "";
        root = root.Trim();
        if (root.Length == 2 && root[1] == ':')
            root += Path.DirectorySeparatorChar;
        return string.IsNullOrWhiteSpace(root) ? "" : Path.GetFullPath(root);
    }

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
        if (IsReservedWindowsName(sanitized))
            sanitized = "_" + sanitized;
        return sanitized;
    }

    /// <summary>Noms de périphériques réservés par Windows (CON, PRN, AUX, NUL,
    /// COM1-9, LPT1-9) — interdits même en FAT32 côté Windows ; testés aussi
    /// avec extension (« CON.epub ») car Windows réserve la base du nom.</summary>
    private static bool IsReservedWindowsName(string segment)
    {
        var baseName = segment.Split('.')[0].Trim();
        if (baseName.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return true;
        if (baseName.Length == 4 &&
            (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            baseName[3] is >= '1' and <= '9')
            return true;
        return false;
    }

    /// <summary>Plan de synchronisation à partir du catalogue physique réel
    /// (recommandé : utilisé par l'application).</summary>
    public static KoboPlacementPlan Build(
        IReadOnlyList<Book> localBooks,
        KoboCatalogReadResult catalog,
        KoboDeviceInfo device,
        EpubFingerprintService? fingerprintService = null)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        var dbByPath = new Dictionary<string, KoboCatalogBook>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in catalog.MatchedBooks)
            dbByPath.TryAdd(Path.GetFullPath(match.PhysicalBook.FullPath), match.DatabaseBook);

        var service = fingerprintService ?? new EpubFingerprintService();
        var candidates = new List<Candidate>();
        foreach (var physical in catalog.PhysicalBooks)
        {
            var fp = physical.Fingerprint;
            if (fp is null)
            {
                try { fp = service.Compute(physical.FullPath); }
                catch (EpubFormatException) { continue; }
            }
            dbByPath.TryGetValue(Path.GetFullPath(physical.FullPath), out var dbBook);
            candidates.Add(new Candidate(
                physical.FullPath,
                physical.RelativePath,
                dbBook?.Title ?? "",
                dbBook?.Author ?? "",
                dbBook?.Isbn,
                dbBook?.ContentId,
                fp));
        }
        return BuildCore(localBooks, candidates, device, service);
    }

    /// <summary>Plan de synchronisation à partir des entrées de base classées
    /// (compatibilité ; seules les entrées physiquement présentes avec un
    /// fichier réel sont considérées — les références distantes/orphelines ne
    /// bloquent jamais).</summary>
    public static KoboPlacementPlan Build(
        IReadOnlyList<Book> localBooks,
        IReadOnlyList<KoboCatalogBook> catalog,
        KoboDeviceInfo device,
        EpubFingerprintService? fingerprintService = null)
    {
        var service = fingerprintService ?? new EpubFingerprintService();
        var candidates = new List<Candidate>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in catalog.Where(e =>
                     e.Status == KoboCatalogItemStatus.PresentOnDevice &&
                     !string.IsNullOrWhiteSpace(e.LocalFullPath) && File.Exists(e.LocalFullPath)))
        {
            // Plusieurs entrées de base peuvent pointer vers le même fichier :
            // un fichier physique = un seul candidat (aucun double comptage).
            if (!seenPaths.Add(Path.GetFullPath(entry.LocalFullPath)))
                continue;
            EpubFingerprint fp;
            try { fp = service.Compute(entry.LocalFullPath); }
            catch (EpubFormatException) { continue; }
            candidates.Add(new Candidate(entry.LocalFullPath, entry.LocalRelativePath,
                entry.Title, entry.Author, entry.Isbn, entry.ContentId, fp));
        }
        return BuildCore(localBooks, candidates, device, service);
    }

    private static KoboPlacementPlan BuildCore(
        IReadOnlyList<Book> localBooks,
        List<Candidate> candidates,
        KoboDeviceInfo device,
        EpubFingerprintService fingerprints)
    {
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(device);
        var root = DeviceRoot(device);
        var cache = new Dictionary<string, EpubFingerprint?>(StringComparer.OrdinalIgnoreCase);
        EpubFingerprint? Fingerprint(string? path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return null;
            if (cache.TryGetValue(path, out var cached))
                return cached;
            EpubFingerprint? result;
            try { result = fingerprints.Compute(path); }
            catch (EpubFormatException) { result = null; }
            cache[path] = result;
            return result;
        }

        var byTarget = new Dictionary<string, List<Book>>(StringComparer.OrdinalIgnoreCase);
        foreach (var book in localBooks)
        {
            var rel = BuildRelativePath(book);
            if (!byTarget.TryGetValue(rel, out var list))
                byTarget[rel] = list = [];
            list.Add(book);
        }
        var collidingTargets = byTarget.Where(kv => kv.Value.Count > 1)
            .Select(kv => kv.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var entries = new List<KoboPlacementEntry>();
        foreach (var book in localBooks)
        {
            var rel = BuildRelativePath(book);
            var full = string.IsNullOrEmpty(root) ? "" : Path.Combine(root, rel);

            if (string.IsNullOrEmpty(root))
            {
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Impossible,
                    "Impossible", rel, "", ["Volume de la liseuse non accessible."], false));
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

            // Destination déjà occupée : idempotence (même contenu) ou conflit
            // (contenu différent) — jamais d'écrasement.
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
                // Même contenu de lecture (empreinte textuelle des chapitres
                // identique) alors que le fichier de la liseuse diffère : c'est
                // le cas normal après une synchronisation métadonnées/couverture
                // (OPF/couverture réécrits par KoboLibrary, chapitres inchangés).
                // Ce n'est PAS un conflit : le livre est déjà présent et ses
                // métadonnées sont traitées par la synchronisation dédiée.
                if (targetFp is not null && localFp.ChapterCount > 0 &&
                    targetFp.ChapterCount == localFp.ChapterCount &&
                    targetFp.TextSha256 == localFp.TextSha256)
                {
                    entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.AlreadyPresentStructural,
                        "Déjà présent — contenu identique", rel, full,
                        [$"Même contenu de lecture déjà présent à la destination (métadonnées/couverture locales intégrées dans le fichier de la liseuse) : {rel}"], false));
                    continue;
                }
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Conflict,
                    "Conflit", rel, full,
                    [$"Un fichier différent occupe déjà la destination : {rel}"], false));
                continue;
            }

            // 1) SHA-256 binaire identique.
            var binary = candidates.Where(c => c.Fingerprint.BinarySha256 == localFp.BinarySha256).ToList();
            if (binary.Count > 0)
            {
                AddFingerprintMatch(entries, book, rel, full, binary, KoboPlacementKind.AlreadyPresentBinary,
                    "Déjà présent", "SHA-256 binaire identique");
                continue;
            }

            // 2) Structurel complet identique.
            var structural = candidates.Where(c => c.Fingerprint.StructuralSha256 == localFp.StructuralSha256).ToList();
            if (structural.Count > 0)
            {
                AddFingerprintMatch(entries, book, rel, full, structural, KoboPlacementKind.AlreadyPresentStructural,
                    "Déjà présent — contenu identique", "empreinte structurelle complète identique (conteneur ZIP différent)");
                continue;
            }

            // 3) Textuel identique (forte indication de même ouvrage, non certain).
            var textual = localFp.ChapterCount > 0
                ? candidates.Where(c => c.Fingerprint.ChapterCount > 0 &&
                                        c.Fingerprint.TextSha256 == localFp.TextSha256).ToList()
                : [];
            if (textual.Count > 0)
            {
                AddFingerprintMatch(entries, book, rel, full, textual, KoboPlacementKind.ProbableMatch,
                    "Correspondance probable", "empreinte textuelle identique — forte indication, non certaine");
                continue;
            }

            // 3bis) Structurel secondaire (exclusions documentées) — entre
            // textuel et métadonnées.
            var secondary = candidates
                .Where(c => c.Fingerprint.StructuralSecondarySha256 == localFp.StructuralSecondarySha256)
                .ToList();
            if (secondary.Count > 0)
            {
                AddFingerprintMatch(entries, book, rel, full, secondary, KoboPlacementKind.ProbableMatch,
                    "Correspondance probable", "empreinte structurelle secondaire identique (exclusions documentées)");
                continue;
            }

            // 4–6) Métadonnées : uniquement sur les fichiers physiques réellement
            //      présents (jamais les références distantes/orphelines SQL).
            var credible = new List<(Candidate Cand, int Score, string Reason)>();
            foreach (var c in candidates.Where(c => !string.IsNullOrWhiteSpace(c.Title)))
            {
                var (score, reason) = MetadataCredibility(book, c);
                if (score > 0)
                    credible.Add((c, score, reason));
            }
            if (credible.Count > 0)
            {
                var bestScore = credible.Max(x => x.Score);
                var best = credible.Where(x => x.Score == bestScore).ToList();
                if (best.Count > 1)
                {
                    entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Ambiguous,
                        "Ambigu", rel, full,
                        [
                            $"{best.Count} candidats crédibles de même niveau (score {bestScore}) :",
                            .. best.Select(x => $"  • « {x.Cand.Title} » ({x.Cand.ContentId ?? x.Cand.FullPath}) — {x.Reason}"),
                            "Intervention manuelle requise — aucune copie automatique.",
                        ], false));
                }
                else
                {
                    var chosen = best[0];
                    entries.Add(new KoboPlacementEntry(book, chosen.Cand.ContentId, KoboPlacementKind.ProbableMatch,
                        "Correspondance probable", rel, full,
                        [
                            $"{chosen.Reason} avec « {chosen.Cand.Title} » ({chosen.Cand.ContentId ?? chosen.Cand.FullPath})",
                            "Correspondance probable NON assimilée à une présence physique — aucun envoi automatique.",
                        ], false));
                }
                continue;
            }

            entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.NewToSend,
                "Nouveau", rel, full,
                ["Nouveau livre à copier dans KoboLibrary ; Nickel l'importera au prochain scan USB (aucune écriture dans KoboReader.sqlite)."], true));
        }

        return new KoboPlacementPlan(entries);
    }

    private static void AddFingerprintMatch(
        List<KoboPlacementEntry> entries, Book book, string rel, string full,
        List<Candidate> matches, KoboPlacementKind singleKind, string singleSummary, string reason)
    {
        if (matches.Count > 1)
        {
            entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Ambiguous,
                "Ambigu", rel, full,
                [
                    $"{matches.Count} correspondances de même niveau ({reason}) :",
                    .. matches.Select(m => $"  • « {(string.IsNullOrEmpty(m.Title) ? Path.GetFileName(m.FullPath) : m.Title)} » — {m.RelativePath}"),
                    "Intervention manuelle requise — aucune copie automatique.",
                ], false));
            return;
        }
        var match = matches[0];
        var label = string.IsNullOrEmpty(match.Title) ? Path.GetFileName(match.FullPath) : match.Title;
        entries.Add(new KoboPlacementEntry(book, match.ContentId, singleKind, singleSummary, rel, full,
            [
                $"{reason} avec « {label} »" + (match.ContentId is null ? "" : $" ({match.ContentId})"),
                $"Fichier existant : {match.RelativePath} (laissé à son emplacement actuel).",
            ], false));
    }

    private static (int Score, string Reason) MetadataCredibility(Book local, Candidate candidate)
    {
        // Lien Kobo déjà connu et relié à un fichier PHYSIQUE présent : indice
        // fort (les liens vers des entrées orphelines/distantes n'ont pas de
        // candidat et ne bloquent donc jamais l'envoi).
        if (!string.IsNullOrWhiteSpace(local.KoboContentId) &&
            !string.IsNullOrWhiteSpace(candidate.ContentId) &&
            string.Equals(local.KoboContentId, candidate.ContentId, StringComparison.Ordinal))
            return (85, "identifiant Kobo connu relié à un fichier physique présent");

        var authorsOk = AuthorsCompatible(local.Author, candidate.Author);
        var localIsbn = KoboBookMatcher.IsbnKey(local.Isbn);
        var deviceIsbn = KoboBookMatcher.IsbnKey(candidate.Isbn);
        if (localIsbn.Length > 0 && deviceIsbn.Length > 0)
        {
            if (localIsbn == deviceIsbn && authorsOk)
                return (80, "ISBN identique et auteur compatible");
            // Deux ISBN distincts = deux éditions distinctes : jamais une
            // correspondance par le seul titre (règle projet existante).
            return (0, "");
        }

        var localTitle = KoboBookMatcher.Normalize(local.Title);
        var deviceTitle = KoboBookMatcher.Normalize(candidate.Title);
        if (localTitle.Length == 0 || deviceTitle.Length == 0 || !authorsOk)
            return (0, "");
        if (localTitle == deviceTitle)
            return (70, "titre normalisé et auteur compatible");
        if (TitleClosish(localTitle, deviceTitle))
            return (60, "titre proche et auteur compatible");
        return (0, "");
    }

    private static bool TitleClosish(string a, string b)
    {
        if (a == b) return true;
        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length <= b.Length ? b : a;
        if (shorter.Length < 8) return false;
        if (longer.StartsWith(shorter, StringComparison.Ordinal))
            return longer.Length == shorter.Length || longer[shorter.Length] == ' ';
        return longer.Contains(" " + shorter + " ", StringComparison.Ordinal)
            || longer.EndsWith(" " + shorter, StringComparison.Ordinal);
    }

    private static bool AuthorsCompatible(string? localAuthor, string? deviceAuthor)
    {
        var a = KoboBookMatcher.Normalize(localAuthor ?? "");
        var b = KoboBookMatcher.Normalize(deviceAuthor ?? "");
        if (a.Length < 3 || b.Length < 3)
            return false;
        if (a == b) return true;
        var shorter = a.Length <= b.Length ? a : b;
        var longer = a.Length <= b.Length ? b : a;
        return longer.StartsWith(shorter + " ", StringComparison.Ordinal)
            || longer.EndsWith(" " + shorter, StringComparison.Ordinal)
            || longer.Contains(" " + shorter + " ", StringComparison.Ordinal);
    }
}
