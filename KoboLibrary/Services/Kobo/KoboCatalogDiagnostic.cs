using System.IO;
using System.Text;

namespace KoboLibrary.Services.Kobo;

/// <summary>Génère un rapport texte lisible comparant trois sources :
/// fichiers physiques réels du volume, entrées ContentType=6 de
/// KoboReader.sqlite, et intégration Nickel (entrées indexées vs fichiers non
/// indexés). Lecture seule, aucune modification de la liseuse.</summary>
public static class KoboCatalogDiagnostic
{
    public static string BuildReport(KoboDeviceInfo device, KoboCatalogReadResult catalog)
    {
        var sb = new StringBuilder();
        sb.AppendLine("RAPPORT DE DIAGNOSTIC DU CATALOGUE KOBO (lecture seule)");
        sb.AppendLine($"Périphérique : {device.DisplayLabel}" +
                      (string.IsNullOrWhiteSpace(device.SerialNumber) ? "" : $" · série {device.SerialNumber}") +
                      (string.IsNullOrWhiteSpace(device.FirmwareLabel) ? "" : $" · firmware {device.FirmwareLabel}"));
        sb.AppendLine($"Base : {device.DatabasePath}");
        sb.AppendLine();
        var matchedPhysicalCount = catalog.MatchedBooks
            .Select(m => m.PhysicalBook.FullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        var duplicateMatchedPhysicalCount = catalog.MatchedBooks
            .GroupBy(m => m.PhysicalBook.FullPath, StringComparer.OrdinalIgnoreCase)
            .Count(g => g.Count() > 1);

        sb.AppendLine("=== SYNTHÈSE ===");
        sb.AppendLine($"Fichiers physiques réels (hors .kobo) : {catalog.PhysicalCount}  ← SEULE SOURCE DU COMPTAGE DES LIVRES PHYSIQUES");
        sb.AppendLine($"Entrées ContentType=6 dans la base : {catalog.Books.Count}");
        sb.AppendLine($"  · entrées reliées à un fichier physique (indexées Nickel) : {catalog.MatchedCount}" +
                      $" ({matchedPhysicalCount} fichier(s) distinct(s)" +
                      (duplicateMatchedPhysicalCount > 0 ? $", {duplicateMatchedPhysicalCount} doublon(s) de base" : "") + ")");
        sb.AppendLine($"  · entrées orphelines (chemin sans fichier physique) : {catalog.OrphanedCount}");
        sb.AppendLine($"  · références distantes/sans chemin (UUID) : {catalog.RemoteCount}");
        sb.AppendLine($"  · fichiers physiques non indexés dans la base : {catalog.UnindexedCount}");
        sb.AppendLine($"Contenus techniques exclus (ContentType 9/899/autres) : {catalog.Technical.Count}");
        sb.AppendLine();
        sb.AppendLine("=== COMPARAISON NICKEL ===");
        sb.AppendLine("Nickel affiche les fichiers physiques de son volume ; leur reconnaissance dans KoboReader.sqlite");
        sb.AppendLine("est visible via la colonne « indexé Nickel » ci-dessous (entrée ContentType=6 correspondante).");
        sb.AppendLine($"Fichiers physiques visibles par Nickel (présents dans le catalogue Kobo) : {catalog.PhysicalCount}");
        sb.AppendLine($"Fichiers reconnus/indexés par Nickel dans KoboReader.sqlite : {matchedPhysicalCount} fichier(s) " +
                      $"({catalog.MatchedCount} entrée(s))");
        sb.AppendLine($"Fichiers présents mais PAS encore indexés (copiés en attente de scan USB) : {catalog.UnindexedCount}");
        sb.AppendLine($"Entrées de base obsolètes/orphelines (ne comptent JAMAIS comme livres physiques) : {catalog.OrphanedCount}");
        sb.AppendLine();
        sb.AppendLine("=== A. FICHIERS PHYSIQUES RÉELS (source du comptage physique) ===");
        if (catalog.PhysicalBooks.Count == 0)
        {
            sb.AppendLine("(aucun fichier EPUB/KEPUB sur le volume hors .kobo)");
        }
        else
        {
            var matchedByPath = new Dictionary<string, List<KoboMatchedCatalogBook>>(StringComparer.OrdinalIgnoreCase);
            foreach (var m in catalog.MatchedBooks)
                matchedByPath[m.PhysicalBook.FullPath] = matchedByPath.TryGetValue(m.PhysicalBook.FullPath, out var l) ? [.. l, m] : [m];

            var index = 0;
            foreach (var p in catalog.PhysicalBooks)
            {
                index++;
                matchedByPath.TryGetValue(p.FullPath, out var matches);
                var dbRefs = matches is null || matches.Count == 0
                    ? "NON INDEXÉ dans la base (pas encore reconnu par Nickel)"
                    : "indexé Nickel : " + string.Join(" ; ", matches.Select(m => $"{m.DatabaseBook.ContentId} — « {m.DatabaseBook.Title} »"));
                sb.AppendLine($"{index}. {p.FullPath}");
                sb.AppendLine($"   nom={p.FileName} | extension={p.Extension} | taille={p.SizeBytes} o | lisible={p.Readable}");
                sb.AppendLine($"   SHA256 binaire={p.BinarySha256}");
                sb.AppendLine(p.Fingerprint is null
                    ? "   empreinte EPUB : indisponible (fichier illisible/non EPUB)"
                    : $"   empreinte structurelle={p.Fingerprint.StructuralSha256} | secondaire={p.Fingerprint.StructuralSecondarySha256} | textuelle={p.Fingerprint.TextSha256} (chapitres {p.Fingerprint.ChapterCount}, ressources {p.Fingerprint.ResourceCount})");
                sb.AppendLine($"   base Kobo : {dbRefs}");
                if (matches is not null && matches.Count > 1)
                    sb.AppendLine($"   ⚠ DOUBLON BASE : {matches.Count} entrées SQL pointent sur ce même fichier.");
            }
        }
        sb.AppendLine();
        sb.AppendLine("=== B. ENTRÉES BASE KOBO (ContentType=6) ===");
        if (catalog.Books.Count == 0)
        {
            sb.AppendLine("(aucune entrée ContentType=6)");
        }
        else
        {
            var index = 0;
            foreach (var b in catalog.Books.OrderBy(b => b.ContentId, StringComparer.OrdinalIgnoreCase))
            {
                index++;
                var resolved = KoboCatalogClassifier.ResolveLocalPath(device.DrivePath, b.ContentId);
                var pathText = resolved.Kind == KoboLocalPathKind.Resolved
                    ? resolved.RelativePath
                    : resolved.Kind == KoboLocalPathKind.NoFileReference ? "(aucun chemin fichier)" : $"(chemin non résolu : {resolved.Detail})";
                var existsText = resolved.Kind == KoboLocalPathKind.Resolved
                    ? (File.Exists(resolved.FullPath) ? "fichier PRÉSENT" : "fichier ABSENT → entrée orpheline/obsolète")
                    : (b.ContentId.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ? "fichier ABSENT" : "référence distante (non comptée physiquement)");
                sb.AppendLine($"{index}. ContentID={b.ContentId}");
                sb.AppendLine($"   Title=« {b.Title} » | Attribution=« {b.Author} » | ISBN=« {b.Isbn ?? ""} » | MimeType=« {b.MimeType} » | IsDownloaded={(b.IsDownloaded?.ToString().ToLowerInvariant() ?? "null")}");
                sb.AppendLine($"   chemin extrait={pathText} | {existsText} | statut={b.StatusLabel}");
            }
        }
        sb.AppendLine();
        sb.AppendLine("=== C. RÉCAPITULATIF PAR CATÉGORIE ===");
        sb.AppendLine($"Livres physiquement présents (fichiers) : {catalog.PhysicalCount}");
        sb.AppendLine($"Fichiers indexés par Nickel (matche base) : {catalog.MatchedCount}");
        sb.AppendLine($"Fichiers non indexés (pas encore reconnus) : {catalog.UnindexedCount}");
        sb.AppendLine($"Entrées orphelines (sans fichier) : {catalog.OrphanedCount}");
        sb.AppendLine($"Références distantes (UUID) : {catalog.RemoteCount}");
        sb.AppendLine($"Contenus techniques exclus : {catalog.Technical.Count}");
        return sb.ToString();
    }
}
