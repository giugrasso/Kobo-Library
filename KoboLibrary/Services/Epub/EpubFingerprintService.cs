using System.IO;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KoboLibrary.Services.Epub;

/// <summary>Empreintes complémentaires d'un fichier EPUB (calculées en
/// lecture seule, jamais de modification du fichier) :
/// <list type="bullet">
///   <item><description><see cref="BinarySha256"/> : SHA-256 du fichier complet
///   (reconnaît exactement le même fichier).</description></item>
///   <item><description><see cref="StructuralSha256"/> : SHA-256 déterministe
///   de (chemin normalisé + SHA-256 décompressé) de TOUTES les ressources,
///   notamment OPF, images et chapitres — indépendant de l'ordre ZIP, des dates
///   et de la compression.</description></item>
///   <item><description><see cref="StructuralSecondarySha256"/> : même
///   empreinte en excluant uniquement les ressources explicitement variables
///   documentées dans <see cref="EpubFingerprintService.SecondaryExcludedResources"/>
///   (jamais l'OPF, les images ou les chapitres en bloc).</description></item>
///   <item><description><see cref="TextSha256"/> : empreintes des chapitres
///   XHTML/HTML au texte normalisé (espaces, fins de ligne, sérialisation XML)
///   — indice secondaire, jamais une preuve absolue.</description></item>
/// </list></summary>
public sealed record EpubFingerprint(
    string BinarySha256,
    string StructuralSha256,
    string StructuralSecondarySha256,
    string TextSha256,
    int ResourceCount,
    int ChapterCount,
    IReadOnlyList<string> ExcludedSecondaryResources);

/// <summary>Service de calcul des empreintes EPUB (lecture seule).</summary>
public sealed class EpubFingerprintService
{
    /// <summary>Seules ressources explicitement exclues de l'empreinte
    /// structurelle secondaire : artefacts d'acquisition/lecture réputés
    /// variables. L'OPF, les images, les chapitres et toutes les autres
    /// ressources restent TOUJOURS inclus.</summary>
    public static readonly IReadOnlyList<string> SecondaryExcludedResources =
    [
        "META-INF/calibre_bookmarks.txt",
        "iTunesMetadata.plist",
    ];

    // Plafond de capture mémoire pour l'extraction du texte d'un chapitre
    // (16 Mo). Le hachage de la ressource, lui, est fait en flux sans
    // charger le contenu en mémoire : un EPUB aberrant ne provoque plus d'OOM.
    private const int MaxChapterCaptureBytes = 16 * 1024 * 1024;

    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    public EpubFingerprint Compute(string epubPath)
    {
        if (string.IsNullOrWhiteSpace(epubPath) || !File.Exists(epubPath))
            throw new FileNotFoundException("Fichier EPUB introuvable.", epubPath);

        string binarySha;
        try
        {
            using var file = new FileStream(epubPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            binarySha = Hex(SHA256.HashData(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new EpubFormatException($"Lecture du fichier EPUB impossible : {ex.Message}");
        }

        try
        {
            using var stream = new FileStream(epubPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);

            var resources = new List<(string Path, string Hash)>();
            var chapters = new List<(string Path, string Hash)>();
            foreach (var entry in archive.Entries)
            {
                var path = NormalizePath(entry.FullName);
                if (path.Length == 0 || entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                    entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                    continue;

                var isChapter = IsChapter(path);
                using var entryStream = entry.Open();
                var (resourceHash, data) = HashEntry(entryStream, capture: isChapter, MaxChapterCaptureBytes);
                resources.Add((path, resourceHash));

                if (isChapter && data is not null)
                {
                    var text = ExtractNormalizedText(data);
                    chapters.Add((path, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(text)))));
                }
            }

            if (resources.Count == 0)
                throw new EpubFormatException("Archive EPUB vide (aucune ressource).");

            var structural = DigestPairs(resources);
            var secondary = DigestPairs(resources.Where(r =>
                !SecondaryExcludedResources.Any(e => e.Equals(r.Path, StringComparison.OrdinalIgnoreCase))));
            var textDigest = chapters.Count == 0
                ? Hex(SHA256.HashData([]))
                : DigestPairs(chapters);

            return new EpubFingerprint(
                binarySha,
                structural,
                secondary,
                textDigest,
                resources.Count,
                chapters.Count,
                SecondaryExcludedResources);
        }
        catch (EpubFormatException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new EpubFormatException($"Archive EPUB illisible : {ex.Message}");
        }
    }

    /// <summary>Hache une ressource en flux (mémoire constante). Pour un
    /// chapitre, capture aussi les octets jusqu'à <paramref name="maxCapture"/>
    /// — au-delà, la capture est abandonnée (texte non extrait) mais le
    /// hachage reste exact.</summary>
    private static (string Hash, byte[]? Data) HashEntry(Stream stream, bool capture, int maxCapture)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        MemoryStream? memory = capture ? new MemoryStream() : null;
        long total = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            total += read;
            if (memory is null)
                continue;
            if (total > maxCapture)
            {
                memory.Dispose();
                memory = null;
            }
            else
            {
                memory.Write(buffer, 0, read);
            }
        }
        return (Hex(hash.GetHashAndReset()), memory?.ToArray());
    }

    private static string NormalizePath(string raw)
    {
        var path = (raw ?? "").Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        path = path.TrimStart('/');
        return path.Normalize(NormalizationForm.FormC);
    }

    private static bool IsChapter(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".xhtml", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractNormalizedText(byte[] data)
    {
        string raw;
        try
        {
            using var memory = new MemoryStream(data);
            using var reader = XmlReader.Create(memory, SafeXmlSettings);
            var document = XDocument.Load(reader);
            raw = string.Join(" ", document.DescendantNodes()
                .OfType<XText>()
                .Select(t => t.Value));
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
        {
            // XHTML non XML strict : retrait des balises puis décodage des entités.
            raw = WebUtility.HtmlDecode(Regex.Replace(Encoding.UTF8.GetString(data), "<[^>]+>", " "));
        }
        return Regex.Replace(raw, "\\s+", " ").Trim();
    }

    /// <summary>Empreinte déterministe d'une liste (chemin, hash) : tri
    /// ordinal par chemin puis hash, sérialisation UTF-8, SHA-256 hexadécimal
    /// minuscule.</summary>
    private static string DigestPairs(IEnumerable<(string Path, string Hash)> pairs)
    {
        var builder = new StringBuilder();
        foreach (var (path, hash) in pairs
                     .OrderBy(p => p.Path, StringComparer.Ordinal)
                     .ThenBy(p => p.Hash, StringComparer.Ordinal))
        {
            builder.Append(path).Append('\n').Append(hash).Append('\n');
        }
        return Hex(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString())));
    }

    private static string Hex(byte[] hash) => Convert.ToHexString(hash).ToLowerInvariant();
}
