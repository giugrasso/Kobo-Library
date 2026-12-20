using System.IO;

namespace KoboLibrary.Services.Kobo;

/// <summary>Statut explicite d'une entrée du catalogue Kobo (table content).
/// La classification est prudente : toute situation non démontrable reste
/// <see cref="Unknown"/> (« Indéterminé ») — jamais assimilée à un livre
/// physiquement présent ni à une erreur.</summary>
public enum KoboCatalogItemStatus
{
    /// <summary>Livre (ContentType=6) dont le fichier local référencé existe,
    /// est lisible et porte une extension EPUB/Kepub reconnue.</summary>
    PresentOnDevice,

    /// <summary>Entrée de catalogue (ContentType=6) sans emplacement fichier
    /// local exploitable ; téléchargement/cloud non déterminé.</summary>
    ReferenceWithoutLocalFile,

    /// <summary>Entrée de catalogue sans fichier local et indiquée
    /// explicitement non téléchargée dans la base (IsDownloaded=false).</summary>
    RemoteOrNotDownloaded,

    /// <summary>Référence fichier locale présente, mais le fichier est absent
    /// du volume (ou n'existe plus à cet emplacement).</summary>
    FileMissing,

    /// <summary>Contenu technique/interne (chapitres ContentType=9,
    /// ressources ContentType=899) exclu du catalogue utilisateur.</summary>
    Technical,

    /// <summary>Statut non déterminé (chemin invalide, montage non résolu,
    /// extension inconnue, fichier illisible/vide, ContentType inconnu…).</summary>
    Unknown,
}

/// <summary>Format reconnu du fichier local (seuls EPUB/Kepub sont admis
/// comme livres physiquement présents).</summary>
public enum KoboCatalogFormat
{
    Unknown,
    Epub,
    Kepub,
}

/// <summary>Libellés français des statuts de catalogue (UI, journaux).</summary>
public static class KoboCatalogStatusText
{
    public static string ToFrench(KoboCatalogItemStatus status) => status switch
    {
        KoboCatalogItemStatus.PresentOnDevice => "Présent sur la liseuse",
        KoboCatalogItemStatus.ReferenceWithoutLocalFile => "Référence sans fichier local",
        KoboCatalogItemStatus.RemoteOrNotDownloaded => "Contenu distant ou non téléchargé",
        KoboCatalogItemStatus.FileMissing => "Fichier introuvable",
        KoboCatalogItemStatus.Technical => "Contenu technique",
        _ => "Indéterminé",
    };

    public static string FormatLabel(KoboCatalogFormat format) => format switch
    {
        KoboCatalogFormat.Epub => "EPUB",
        KoboCatalogFormat.Kepub => "Kepub",
        _ => "format inconnu",
    };
}

/// <summary>Nature d'une résolution de ContentID commençant par file://.</summary>
public enum KoboLocalPathKind
{
    /// <summary>Pas une référence fichier (ContentID sans file://).</summary>
    NoFileReference,
    /// <summary>Chemin résolu sous la racine du volume Kobo.</summary>
    Resolved,
    /// <summary>Montage/préfixe non résolu (carte SD, file:// hors /mnt/onboard/).</summary>
    UnsupportedMount,
    /// <summary>Chemin invalide ou dangereux (traversée, caractères interdits…).</summary>
    Invalid,
}

public sealed record KoboLocalPathResolution(
    KoboLocalPathKind Kind,
    string RelativePath,
    string FullPath,
    string Detail);

/// <summary>Résultat de classification d'une entrée de contenu.</summary>
public sealed record KoboClassificationResult(
    KoboCatalogItemStatus Status,
    KoboCatalogFormat Format,
    string LocalRelativePath,
    string LocalFullPath,
    string Detail);

/// <summary>
/// Règles PURES de classification du catalogue Kobo (aucune écriture, aucun
/// SQL). Le préfixe observé <c>file:///mnt/onboard/&lt;chemin relatif&gt;</c>
/// est résolu sous la racine du volume Kobo ; une simple référence SQLite
/// n'est JAMAIS considérée comme une preuve de présence physique : le fichier
/// doit exister, être lisible, non vide et porter une extension EPUB/Kepub.
/// Les entrées sans chemin fichier ne reçoivent jamais de chemin inventé.
/// </summary>
public static class KoboCatalogClassifier
{
    public const string OnboardPrefix = "file:///mnt/onboard/";
    public const string SdPrefix = "file:///mnt/sd/";

    /// <summary>Résout un ContentID <c>file://</c> vers le volume Kobo.
    /// Fonction pure : aucune existence de fichier n'est testée ici.</summary>
    public static KoboLocalPathResolution ResolveLocalPath(string? volumeRoot, string? contentId)
    {
        var id = contentId?.Trim() ?? "";
        if (!id.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
            return new KoboLocalPathResolution(KoboLocalPathKind.NoFileReference, "", "", "");

        string rawRelative;
        if (id.StartsWith(OnboardPrefix, StringComparison.OrdinalIgnoreCase))
        {
            rawRelative = id[OnboardPrefix.Length..];
        }
        else if (id.StartsWith(SdPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return new KoboLocalPathResolution(KoboLocalPathKind.UnsupportedMount, "", "",
                "référence sur carte SD externe (/mnt/sd/) non résolue par cette application");
        }
        else
        {
            return new KoboLocalPathResolution(KoboLocalPathKind.UnsupportedMount, "", "",
                "référence file:// hors /mnt/onboard/ non prise en charge");
        }

        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(rawRelative);
        }
        catch (UriFormatException)
        {
            return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                "chemin file:// mal encodé");
        }

        if (string.IsNullOrWhiteSpace(decoded) || decoded.Contains('\0'))
            return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                "chemin local vide ou invalide");
        if (decoded[0] == '/' || decoded[0] == '\\')
            return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                "chemin local absolu inattendu après /mnt/onboard/");

        var segments = decoded.Split(['/', '\\'], StringSplitOptions.None);
        var cleanSegments = new List<string>();
        foreach (var segment in segments)
        {
            if (segment.Length == 0)
                continue; // double séparateur toléré
            if (segment is "." or "..")
                return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                    "chemin local ambigu (segment . ou ..)");
            if (segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                segment.EndsWith('.') || segment.EndsWith(' '))
            {
                return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                    "segment de chemin invalide pour Windows : « " + segment + " »");
            }
            cleanSegments.Add(segment);
        }
        if (cleanSegments.Count == 0)
            return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                "chemin local sans nom de fichier");

        if (string.IsNullOrWhiteSpace(volumeRoot))
            return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                "racine du volume Kobo inconnue");

        try
        {
            var root = volumeRoot.Trim();
            if (root.Length == 2 && root[1] == ':')
                root += Path.DirectorySeparatorChar;
            var fullRoot = Path.GetFullPath(root);
            if (!fullRoot.EndsWith(Path.DirectorySeparatorChar))
                fullRoot += Path.DirectorySeparatorChar;

            var relative = string.Join(Path.DirectorySeparatorChar, cleanSegments);
            var fullPath = Path.GetFullPath(Path.Combine(fullRoot, relative));
            if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
                return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                    "le chemin résolu sortirait de la racine du volume Kobo");
            return new KoboLocalPathResolution(KoboLocalPathKind.Resolved, relative, fullPath, "");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return new KoboLocalPathResolution(KoboLocalPathKind.Invalid, "", "",
                "chemin local invalide : " + ex.Message);
        }
    }

    /// <summary>Classifie une entrée de livre (ContentType=6). Le fichier est
    /// réellement sondé sur le volume (existence, type fichier, lisibilité,
    /// taille, extension).</summary>
    public static KoboClassificationResult ClassifyBook(
        string? contentId,
        string? mimeType,
        bool? isDownloaded,
        string? volumeRoot)
    {
        var id = contentId?.Trim() ?? "";
        if (id.Length == 0)
        {
            return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                "", "", "ContentID vide — statut indéterminé");
        }

        // ContentID sans référence fichier : aucun chemin n'est inventé.
        if (!id.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            if (isDownloaded == false)
            {
                return new KoboClassificationResult(
                    KoboCatalogItemStatus.RemoteOrNotDownloaded, KoboCatalogFormat.Unknown, "", "",
                    "Aucun emplacement fichier local ; IsDownloaded=false dans la base " +
                    "(non téléchargé — distant/archivé non distingué sans autre preuve)");
            }
            return new KoboClassificationResult(
                KoboCatalogItemStatus.ReferenceWithoutLocalFile, KoboCatalogFormat.Unknown, "", "",
                isDownloaded == true
                    ? "Entrée de catalogue sans emplacement fichier local (IsDownloaded=true mais aucun chemin exploitable)"
                    : "Entrée de catalogue sans emplacement fichier local (téléchargement/cloud non déterminé)");
        }

        var resolution = ResolveLocalPath(volumeRoot, id);
        if (resolution.Kind != KoboLocalPathKind.Resolved)
        {
            return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                resolution.RelativePath, resolution.FullPath,
                "Référence fichier non résolue : " + resolution.Detail);
        }

        var fullPath = resolution.FullPath;
        try
        {
            if (Directory.Exists(fullPath))
            {
                return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                    resolution.RelativePath, "",
                    "Le chemin référencé est un dossier, pas un fichier : " + resolution.RelativePath);
            }
            if (!File.Exists(fullPath))
            {
                return new KoboClassificationResult(KoboCatalogItemStatus.FileMissing, KoboCatalogFormat.Unknown,
                    resolution.RelativePath, fullPath,
                    "Référence fichier présente mais fichier introuvable sur le volume : " + resolution.RelativePath);
            }

            var format = DetectFormat(fullPath);
            if (format == KoboCatalogFormat.Unknown)
            {
                var extension = Path.GetExtension(fullPath);
                return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                    resolution.RelativePath, fullPath,
                    "Fichier présent mais extension non reconnue " +
                    (string.IsNullOrEmpty(extension) ? "(aucune extension)" : $"({extension})") +
                    " : " + resolution.RelativePath);
            }

            var probe = ProbeFile(fullPath);
            if (!probe.Readable)
            {
                return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                    resolution.RelativePath, fullPath,
                    "Fichier présent mais illisible (" + probe.Error + ") : " + resolution.RelativePath);
            }
            if (probe.Size == 0)
            {
                return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                    resolution.RelativePath, fullPath,
                    "Fichier présent mais vide : " + resolution.RelativePath);
            }

            var detail = $"Fichier local confirmé ({KoboCatalogStatusText.FormatLabel(format)}, {probe.Size} octets) : " +
                         resolution.RelativePath;
            if (isDownloaded == false)
                detail += " · IsDownloaded=false dans la base, mais le fichier physique fait foi";
            if (!string.IsNullOrWhiteSpace(mimeType) &&
                !mimeType.Contains("epub", StringComparison.OrdinalIgnoreCase))
                detail += $" · MimeType déclaré : {mimeType}";
            return new KoboClassificationResult(KoboCatalogItemStatus.PresentOnDevice, format,
                resolution.RelativePath, fullPath, detail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new KoboClassificationResult(KoboCatalogItemStatus.Unknown, KoboCatalogFormat.Unknown,
                resolution.RelativePath, fullPath,
                "Vérification physique impossible : " + ex.Message);
        }
    }

    /// <summary>Classifie un contenu non-livre d'après son ContentType
    /// observé : 9 = chapitre interne, 899 = ressource technique ; tout autre
    /// type non observé reste Indéterminé (aucune signification inventée).</summary>
    public static (KoboCatalogItemStatus Status, string Detail) ClassifyNonBookContentType(
        string? contentType, string? mimeType)
    {
        var ct = (contentType ?? "").Trim();
        return ct switch
        {
            "9" => (KoboCatalogItemStatus.Technical,
                "Chapitre interne (ContentType=9) — exclu du catalogue utilisateur"),
            "899" => (KoboCatalogItemStatus.Technical,
                "Ressource technique interne (ContentType=899) — exclue du catalogue utilisateur"),
            _ => (KoboCatalogItemStatus.Unknown,
                $"ContentType « {(ct.Length == 0 ? "<vide>" : ct)} » non observé/reconnu — classement indéterminé"),
        };
    }

    /// <summary>Seuls <c>.epub</c> et <c>.kepub.epub</c>/<c>.kepub</c> sont
    /// reconnus comme formats de livre ; toute autre extension reste inconnue.</summary>
    public static KoboCatalogFormat DetectFormat(string path)
    {
        if (path.EndsWith(".kepub.epub", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".kepub", StringComparison.OrdinalIgnoreCase))
            return KoboCatalogFormat.Kepub;
        if (path.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
            return KoboCatalogFormat.Epub;
        return KoboCatalogFormat.Unknown;
    }

    private static (bool Readable, long Size, string Error) ProbeFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            return (true, stream.Length, "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, 0, ex.Message.Replace("\r", "").Replace("\n", " ").Trim());
        }
    }
}
