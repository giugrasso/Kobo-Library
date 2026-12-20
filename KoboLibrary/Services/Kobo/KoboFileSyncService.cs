using System.IO;
using KoboLibrary.Models;
using KoboLibrary.Services.Epub;

namespace KoboLibrary.Services.Kobo;

public sealed record KoboFileSyncItemResult(
    Book Book,
    bool Success,
    KoboPlacementKind Kind,
    string Message,
    string? DestinationPath);

public sealed record KoboFileSyncProgress(int Index, int Total, string Title, string Status);

public sealed record KoboFileSyncResult(IReadOnlyList<KoboFileSyncItemResult> Items)
{
    public int SuccessCount => Items.Count(i => i.Success);
    public int FailedCount => Items.Count(i => !i.Success);
    public int CopiedCount => Items.Count(i => i.Success && i.Kind == KoboPlacementKind.NewToSend);
}

/// <summary>
/// Synchronisation PHYSIQUE des EPUB vers le volume Kobo (aucune écriture
/// dans KoboReader.sqlite) : copie des nouveaux livres dans l'arborescence
/// <c>KoboLibrary/Author/[Series/]Book/Book.epub</c>, idempotente (même SHA =
/// déjà présent), jamais d'écrasement, vérification SHA après copie. Nickel
/// importera les nouveaux fichiers au prochain scan USB (mécanisme normal) —
/// l'application ne reconstruit pas les lignes content/chapitres/ressources.
/// Les livres déjà référencés par Nickel ne sont jamais déplacés ici.
/// </summary>
public sealed class KoboFileSyncService
{
    private readonly KoboConnectionManager _connections;
    private readonly EpubService _epub = new();

    public KoboFileSyncService(KoboConnectionManager connections)
    {
        _connections = connections;
    }

    public KoboFileSyncResult Synchronize(
        KoboPlacementPlan plan,
        KoboDeviceInfo device,
        IProgress<KoboFileSyncProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var items = new List<KoboFileSyncItemResult>();

        var executable = plan.Entries
            .Where(e => e.Kind == KoboPlacementKind.NewToSend && e.Executable)
            .ToList();
        var root = KoboPlacement.DeviceRoot(device);

        if (executable.Count == 0)
            return new KoboFileSyncResult(items);

        if (!File.Exists(device.DatabasePath))
        {
            foreach (var entry in executable)
                items.Add(new KoboFileSyncItemResult(entry.Book, false, KoboPlacementKind.Impossible,
                    $"Liseuse « {device.DisplayLabel} » non accessible (base introuvable) — opération interrompue.", null));
            return new KoboFileSyncResult(items);
        }

        var total = executable.Count;
        var index = 0;
        foreach (var entry in executable)
        {
            index++;
            progress?.Report(new KoboFileSyncProgress(index, total, entry.Book.Title, "préparation"));
            if (!File.Exists(device.DatabasePath))
            {
                items.Add(new KoboFileSyncItemResult(entry.Book, false, entry.Kind,
                    "Liseuse déconnectée pendant la synchronisation — opération interrompue.", null));
                continue;
            }
            items.Add(CopyBook(entry, root, progress, index, total));
        }

        // Les entrées non exécutables du plan ne sont pas copiées : elles sont
        // signalées par le plan, pas ici (aucune écriture).
        return new KoboFileSyncResult(items);
    }

    private KoboFileSyncItemResult CopyBook(
        KoboPlacementEntry entry, string root, IProgress<KoboFileSyncProgress>? progress, int index, int total)
    {
        var book = entry.Book;
        var destination = Path.Combine(root, entry.TargetRelativePath);

        if (!File.Exists(book.FilePath))
        {
            progress?.Report(new KoboFileSyncProgress(index, total, book.Title, "source absente"));
            return new KoboFileSyncItemResult(book, false, entry.Kind,
                $"Fichier source introuvable : {book.FilePath}", destination);
        }

        string sourceHash;
        try
        {
            sourceHash = ComputeSha256(book.FilePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new KoboFileSyncItemResult(book, false, entry.Kind,
                $"Lecture du fichier source impossible : {ex.Message}", destination);
        }

        // Valide l'EPUB avant envoi (un fichier corrompu ne doit pas être copié).
        try
        {
            _epub.ReadMetadata(book.FilePath);
        }
        catch (Exception ex) when (ex is EpubFormatException or InvalidDataException or IOException
            or UnauthorizedAccessException)
        {
            return new KoboFileSyncItemResult(book, false, entry.Kind,
                $"EPUB invalide — envoi refusé : {ex.Message}", destination);
        }

        if (File.Exists(destination))
        {
            var existingHash = ComputeSha256(destination);
            if (existingHash == sourceHash)
            {
                progress?.Report(new KoboFileSyncProgress(index, total, book.Title, "déjà présent"));
                return new KoboFileSyncItemResult(book, true, KoboPlacementKind.AlreadyPresentBinary,
                    "Déjà présent (contenu identique) — aucune copie.", destination);
            }
            return new KoboFileSyncItemResult(book, false, KoboPlacementKind.Conflict,
                $"Un fichier différent existe déjà à cet emplacement : {destination}", destination);
        }

        var temp = destination + ".part-" + Guid.NewGuid().ToString("N");
        try
        {
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            progress?.Report(new KoboFileSyncProgress(index, total, book.Title, "copie"));
            File.Copy(book.FilePath, temp);

            var copiedHash = ComputeSha256(temp);
            if (copiedHash != sourceHash)
            {
                TryDelete(temp);
                return new KoboFileSyncItemResult(book, false, entry.Kind,
                    "Vérification SHA-256 de la copie en échec — fichier temporaire supprimé.", destination);
            }

            progress?.Report(new KoboFileSyncProgress(index, total, book.Title, "finalisation"));
            File.Move(temp, destination, overwrite: false);
            return new KoboFileSyncItemResult(book, true, entry.Kind,
                $"Copié vers {entry.TargetRelativePath} (import Nickel au prochain scan USB).", destination);
        }
        catch (IOException ex)
        {
            TryDelete(temp);
            return new KoboFileSyncItemResult(book, false, KoboPlacementKind.Conflict,
                $"Échec de copie (fichier de destination concurrent ou volume plein) : {ex.Message}", destination);
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDelete(temp);
            return new KoboFileSyncItemResult(book, false, entry.Kind,
                $"Accès refusé sur le volume Kobo : {ex.Message}", destination);
        }
        catch (Exception ex)
        {
            TryDelete(temp);
            return new KoboFileSyncItemResult(book, false, entry.Kind,
                $"Échec de copie : {ex.Message}", destination);
        }
    }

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

    private static string ComputeSha256(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
    }
}
