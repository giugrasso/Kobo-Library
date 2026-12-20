using System.IO;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Kobo;

/// <summary>Catégorie d'une entrée dans le plan de placement physique sur la
/// liseuse. Seul <see cref="NewToSend"/> est exécutable sans écriture dans
/// KoboReader.sqlite.</summary>
public enum KoboPlacementKind
{
    /// <summary>Livre local à copier (aucune correspondance physique sur la
    /// liseuse) : exécutable, Nickel l'importera au prochain scan USB.</summary>
    NewToSend,

    /// <summary>Déjà présent et correctement rangé sous KoboLibrary.</summary>
    AlreadyPresent,

    /// <summary>Présent sur la liseuse mais hors de l'arborescence KoboLibrary :
    /// réorganisation bloquée (déplacer le fichier sans mise à jour de la base
    /// Kobo casserait la progression/les associations Nickel).</summary>
    Reorganize,

    /// <summary>Correspondance incertaine (plusieurs candidats ou lien vers une
    /// entrée non physique) : intervention manuelle requise, jamais de copie
    /// automatique.</summary>
    Ambiguous,

    /// <summary>Collision de chemin/cible ou fichier de destination déjà
    /// présent avec un contenu différent : jamais d'écrasement.</summary>
    Conflict,

    /// <summary>Opération impossible (volume inaccessible, source absente…).</summary>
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
    public int AlreadyPresentCount => Entries.Count(e => e.Kind == KoboPlacementKind.AlreadyPresent);
    public int ReorganizeCount => Entries.Count(e => e.Kind == KoboPlacementKind.Reorganize);
    public int AmbiguousCount => Entries.Count(e => e.Kind == KoboPlacementKind.Ambiguous);
    public int ConflictCount => Entries.Count(e => e.Kind == KoboPlacementKind.Conflict);
    public int ImpossibleCount => Entries.Count(e => e.Kind == KoboPlacementKind.Impossible);
    public int ExecutableCount => Entries.Count(e => e.Executable);
}

/// <summary>
/// Chemin physique des livres sur la liseuse et catégorisation du plan de
/// synchronisation. Structure cible (noms de dossiers en anglais, métadonnées
/// conservées dans leur langue d'origine) :
/// <c>KoboLibrary/Author/[Series/]Book/Book.epub</c>. Fonctions PURES pour le
/// nommage (testables), et construction du plan à partir du catalogue classifié.
/// Aucune écriture : le déplacement d'un livre déjà référencé par Nickel est
/// toujours signalé comme à réorganiser, jamais exécuté automatiquement.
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
        // FAT32 : guillemets, étoile, deux-points, chevrons, point d'interrogation,
        // barres et pipe (déjà couverts par GetInvalidFileNameChars sur Windows,
        // réaffirmés ici pour un volume FAT32 monté).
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

    /// <summary>Construit le plan de placement (PUR, aucune E/S) à partir des
    /// livres locaux et du catalogue classifié de la liseuse.</summary>
    public static KoboPlacementPlan Build(
        IReadOnlyList<Book> localBooks,
        IReadOnlyList<KoboCatalogBook> catalog,
        KoboDeviceInfo device)
    {
        ArgumentNullException.ThrowIfNull(localBooks);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(device);

        var root = DeviceRoot(device);
        var deviceById = new Dictionary<string, KoboCatalogBook>(StringComparer.Ordinal);
        foreach (var entry in catalog)
            deviceById.TryAdd(entry.ContentId, entry);

        var present = catalog.Where(c => c.Status == KoboCatalogItemStatus.PresentOnDevice).ToList();
        var presentDeviceBooks = present
            .Select(c => new DeviceBook(c.ContentId, c.Title, c.Author, c.Isbn))
            .ToList();

        // Collisions de chemins entre livres locaux : deux livres qui
        // produiraient la même cible = conflit (jamais d'écrasement silencieux).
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
                    "Volume de la liseuse non accessible", rel, "",
                    ["Impossible de résoudre la racine du volume Kobo."], false));
                continue;
            }

            if (collidingTargets.Contains(rel))
            {
                entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.Conflict,
                    "Collision de nom avec un autre livre local", rel, full,
                    [$"Chemin cible identique : {rel}", "Renommez l'un des ouvrages ou sa série pour lever l'ambiguïté."], false));
                continue;
            }

            var hasLink = !string.IsNullOrWhiteSpace(book.KoboContentId) &&
                          deviceById.TryGetValue(book.KoboContentId, out var linked);
            if (hasLink)
            {
                var linkedBook = deviceById[book.KoboContentId];
                if (linkedBook.Status == KoboCatalogItemStatus.PresentOnDevice)
                {
                    var correctlyPlaced = linkedBook.LocalRelativePath.Length > 0 &&
                        linkedBook.LocalRelativePath.Replace('\\', '/')
                            .StartsWith(LibraryFolder + "/", StringComparison.OrdinalIgnoreCase);
                    if (correctlyPlaced)
                    {
                        entries.Add(new KoboPlacementEntry(book, linkedBook.ContentId,
                            KoboPlacementKind.AlreadyPresent,
                            "Déjà présent et correctement rangé", rel, full,
                            [$"Chemin actuel : {linkedBook.LocalRelativePath}"], false));
                    }
                    else
                    {
                        entries.Add(new KoboPlacementEntry(book, linkedBook.ContentId,
                            KoboPlacementKind.Reorganize,
                            "Présent sur la liseuse hors arborescence KoboLibrary — réorganisation bloquée", rel, full,
                            [
                                $"Chemin actuel : {linkedBook.LocalRelativePath}",
                                "Déplacer ce fichier exigerait une écriture dans KoboReader.sqlite pour préserver la progression et les associations Nickel ; ce mécanisme n'est pas validé.",
                            ], false));
                    }
                }
                else
                {
                    entries.Add(new KoboPlacementEntry(book, linkedBook.ContentId,
                        KoboPlacementKind.Ambiguous,
                        "Lié à une entrée Kobo non physique — association à vérifier", rel, full,
                        [$"Statut liseuse : {linkedBook.StatusLabel} — {linkedBook.StatusDetail}"], false));
                }
                continue;
            }

            // Aucun lien : détecter une correspondance possible avec un livre
            // déjà physiquement présent (pour éviter un doublon).
            var (autoLinks, suggestions) = KoboBookMatcher.Match([book], presentDeviceBooks);
            var presentCandidate = autoLinks.ContainsKey(book.Id)
                || suggestions.Any(s => s.Score > 40 && s.DeviceContentId.Length > 0);
            var fuzzyCandidate = KoboSimilarity.FindFuzzyCandidate(book, present);
            if (presentCandidate || fuzzyCandidate is not null)
            {
                var candidate = fuzzyCandidate
                    ?? suggestions.FirstOrDefault(s => s.Score > 40);
                entries.Add(new KoboPlacementEntry(book, candidate?.DeviceContentId,
                    KoboPlacementKind.Ambiguous,
                    "Correspondance possible avec un livre déjà présent sur la liseuse", rel, full,
                    [
                        candidate is null ? "" : $"Candidat : « {candidate.DeviceTitle} » ({candidate.DeviceContentId}) — score {candidate.Score}",
                        "Aucune copie automatique : confirmer l'association manuellement pour éviter un doublon.",
                    ], false));
                continue;
            }

            entries.Add(new KoboPlacementEntry(book, null, KoboPlacementKind.NewToSend,
                "Nouveau livre à envoyer", rel, full,
                ["Le fichier sera copié dans l'arborescence KoboLibrary ; Nickel l'importera au prochain scan USB (aucune écriture dans KoboReader.sqlite)."], true));
        }

        return new KoboPlacementPlan(entries);
    }
}
