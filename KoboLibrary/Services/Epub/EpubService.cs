using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Epub;

/// <summary>
/// Lit les métadonnées d'un EPUB : container.xml → fichier OPF → champs Dublin Core,
/// série (OPF 3 « belongs-to-collection » ou « calibre:series ») et couverture déclarée.
/// Ne modifie jamais le fichier source.
/// </summary>
public sealed class EpubService
{
    private static readonly XNamespace ContainerNs = "urn:oasis:names:tc:opendocument:xmlns:container";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";

    /// <summary>Plafond de la couverture extraite (16 Mo) : au-delà, la
    /// couverture est ignorée plutôt que de charger un fichier aberrant en
    /// mémoire.</summary>
    private const int MaxCoverBytes = 16 * 1024 * 1024;

    // DTD interdite (anti « billion laughs ») et résolveur désactivé.
    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
        IgnoreComments = true,
    };

    private static XDocument LoadXml(Stream stream) =>
        XDocument.Load(XmlReader.Create(stream, SafeXmlSettings));

    public EpubMetadata ReadMetadata(string epubPath)
    {
        if (!File.Exists(epubPath))
            throw new FileNotFoundException("Le fichier EPUB est introuvable.", epubPath);

        using var fileStream = File.Open(epubPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(fileStream, ZipArchiveMode.Read);
        }
        catch (InvalidDataException ex)
        {
            throw new EpubFormatException(
                $"« {Path.GetFileName(epubPath)} » n'est pas une archive EPUB valide (ZIP illisible).", ex);
        }

        using (archive)
        {
            var opfEntry = ResolveOpfEntry(archive, epubPath);
            XDocument opfDocument;
            try
            {
                using var opfStream = opfEntry.Open();
                opfDocument = LoadXml(opfStream);
            }
            catch (XmlException ex)
            {
                throw new EpubFormatException(
                    $"Le fichier de package OPF de « {Path.GetFileName(epubPath)} » est XML invalide.", ex);
            }

            return ParseOpf(opfDocument, archive, opfEntry.FullName);
        }
    }

    private static byte[]? ReadLimited(Stream stream, int maxBytes)
    {
        using var memory = new MemoryStream();
        var buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (memory.Length + read > maxBytes)
                return null; // au-delà du plafond : ressource ignorée
            memory.Write(buffer, 0, read);
        }
        return memory.ToArray();
    }

    private static ZipArchiveEntry ResolveOpfEntry(ZipArchive archive, string epubPath)
    {
        var containerEntry = FindEntry(archive, "META-INF/container.xml")
            ?? throw new EpubFormatException(
                $"« {Path.GetFileName(epubPath)} » : META-INF/container.xml absent, ce fichier n'est pas un EPUB exploitable.");

        XDocument container;
        try
        {
            using var containerStream = containerEntry.Open();
            container = LoadXml(containerStream);
        }
        catch (XmlException ex)
        {
            throw new EpubFormatException(
                $"« {Path.GetFileName(epubPath)} » : container.xml est XML invalide.", ex);
        }

        var rootFilePaths = container.Root?
            .Elements(ContainerNs + "rootfiles")
            .Elements(ContainerNs + "rootfile")
            .Attributes("full-path")
            .Select(a => (string)a)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToList() ?? [];

        foreach (var candidate in rootFilePaths)
        {
            var entry = FindEntry(archive, NormalizeEntryPath(candidate));
            if (entry is not null)
                return entry;
        }

        throw new EpubFormatException(rootFilePaths.Count == 0
            ? $"« {Path.GetFileName(epubPath)} » : container.xml ne déclare aucun fichier OPF."
            : $"« {Path.GetFileName(epubPath)} » : le fichier OPF déclaré ({rootFilePaths[0]}) est absent de l'archive.");
    }

    private static EpubMetadata ParseOpf(XDocument opf, ZipArchive archive, string opfEntryPath)
    {
        var package = opf.Root;
        if (package is null)
            throw new EpubFormatException("Le fichier OPF est vide ou invalide (élément racine absent).");

        var metadata = package.Element(OpfNs + "metadata") ?? package.Element("metadata");
        var manifest = package.Element(OpfNs + "manifest") ?? package.Element("manifest");

        var title = FirstText(metadata, "title");
        // Certains OPF déclarent le même auteur plusieurs fois : dédupliquer en
        // préservant l'ordre (comparaison exacte, "McFadden, Freida" ≠ "Freida McFadden").
        var authors = metadata?.Elements(DcNs + "creator")
            .Select(e => (e.Value ?? "").Trim())
            .Where(v => v.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList() ?? [];
        var language = FirstText(metadata, "language");
        var publisher = FirstText(metadata, "publisher");
        var publishedDate = FirstText(metadata, "date");
        var description = FirstText(metadata, "description");

        var (series, volume) = ReadSeries(metadata);
        var identifier = ReadIdentifier(package, metadata);
        var isbn = ReadIsbn(metadata);

        byte[]? coverImage = null;
        string? coverMimeType = null;
        if (manifest is not null)
        {
            var coverItem = FindCoverItem(manifest, metadata);
            if (coverItem is not null)
            {
                var href = coverItem.Attribute("href")?.Value;
                if (!string.IsNullOrWhiteSpace(href))
                {
                    // Les href du manifeste sont relatifs à l'emplacement du fichier OPF.
                    var opfDir = Path.GetDirectoryName(opfEntryPath) ?? "";
                    var entryPath = ResolveManifestHref(opfDir, href!);
                    var entry = FindEntry(archive, entryPath);
                    if (entry is not null)
                    {
                        using var stream = entry.Open();
                        coverImage = ReadLimited(stream, MaxCoverBytes);
                        coverMimeType = coverItem.Attribute("media-type")?.Value;
                    }
                }
            }
        }

        return new EpubMetadata
        {
            Title = NullIfEmpty(title),
            Authors = authors,
            Series = NullIfEmpty(series),
            VolumeNumber = NullIfEmpty(volume),
            Identifier = NullIfEmpty(identifier),
            Isbn = NullIfEmpty(isbn),
            Language = NullIfEmpty(language),
            Publisher = NullIfEmpty(publisher),
            PublishedDate = NullIfEmpty(publishedDate),
            Description = NullIfEmpty(description),
            CoverImage = coverImage,
            CoverMimeType = coverMimeType
        };
    }

    private static (string? Series, string? Volume) ReadSeries(XElement? metadata)
    {
        if (metadata is null) return (null, null);

        // EPUB 3 : <meta property="belongs-to-collection" id="x">Série</meta>
        //           <meta refines="#x" property="group-position">2</meta>
        var collection = metadata.Elements(OpfNs + "meta")
            .Concat(metadata.Elements("meta"))
            .FirstOrDefault(m => (string?)m.Attribute("property") == "belongs-to-collection");
        if (collection is not null)
        {
            var collectionId = collection.Attribute("id")?.Value;
            var position = string.IsNullOrWhiteSpace(collectionId) ? null : metadata.Elements(OpfNs + "meta")
                .Concat(metadata.Elements("meta"))
                .FirstOrDefault(m => (string?)m.Attribute("refines") == $"#{collectionId}"
                    && (string?)m.Attribute("property") == "group-position");
            return ((string?)collection.Value.Trim(), NullIfEmpty((string?)position?.Value?.Trim()));
        }

        // Variante fréquente (Calibre) : <meta name="calibre:series" content="…"/>
        // (attribut « content », forme utilisée dans les OPF Calibre réels) ou
        // forme à valeur d'élément <meta name="calibre:series">…</meta>.
        var metas = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta")).ToList();
        var calibreSeries = metas.FirstOrDefault(m => (string?)m.Attribute("name") == "calibre:series");
        if (calibreSeries is not null)
        {
            var calibreIndex = metas.FirstOrDefault(m => (string?)m.Attribute("name") == "calibre:series_index");
            return (MetaValue(calibreSeries), calibreIndex is null ? null : MetaValue(calibreIndex));
        }

        return (null, null);

        static string? MetaValue(XElement meta) =>
            NullIfEmpty(meta.Attribute("content")?.Value?.Trim() ?? meta.Value?.Trim());
    }

    private static string? ReadIdentifier(XElement package, XElement? metadata)
    {
        if (metadata is null) return null;

        var identifiers = metadata.Elements(DcNs + "identifier").ToList();
        if (identifiers.Count == 0) return null;

        var uniqueId = package.Attribute("unique-identifier")?.Value;
        if (!string.IsNullOrWhiteSpace(uniqueId))
        {
            var unique = identifiers.FirstOrDefault(i => i.Attribute("id")?.Value == uniqueId);
            if (unique is not null) return NullIfEmpty(unique.Value?.Trim());
        }

        return NullIfEmpty(identifiers[0].Value?.Trim());
    }

    private static XElement? FindCoverItem(XElement manifest, XElement? metadata)
    {
        var items = manifest.Elements(OpfNs + "item").Concat(manifest.Elements("item")).ToList();

        // EPUB 3 : properties="cover-image"
        var byProperty = items.FirstOrDefault(i =>
            (i.Attribute("properties")?.Value ?? "")
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Contains("cover-image", StringComparer.OrdinalIgnoreCase));
        if (byProperty is not null) return byProperty;

        // EPUB 2 : <meta name="cover" content="id-de-l-item">
        var metaCover = metadata?.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
            .FirstOrDefault(m => (string?)m.Attribute("name") == "cover");
        var coverId = metaCover?.Attribute("content")?.Value;
        if (!string.IsNullOrWhiteSpace(coverId))
        {
            var byMeta = items.FirstOrDefault(i =>
                string.Equals(i.Attribute("id")?.Value, coverId, StringComparison.OrdinalIgnoreCase));
            if (byMeta is not null) return byMeta;
        }

        // Convention EPUB 2 : id="cover"
        return items.FirstOrDefault(i =>
            string.Equals(i.Attribute("id")?.Value, "cover", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ISBN : premier dc:identifier dont le scheme (attribut « scheme » EPUB 3
    /// ou « opf:scheme » EPUB 2) mentionne ISBN. Aucune déviation par motif
    /// dans le texte : un ISBN non explicitement déclaré reste à saisir à la main.
    /// </summary>
    private static string? ReadIsbn(XElement? metadata)
    {
        if (metadata is null) return null;

        foreach (var identifier in metadata.Elements(DcNs + "identifier"))
        {
            var scheme = identifier.Attribute("scheme")?.Value
                ?? identifier.Attribute(OpfNs + "scheme")?.Value;
            if (scheme?.Contains("isbn", StringComparison.OrdinalIgnoreCase) != true)
                continue;

            var value = identifier.Value?.Trim();
            if (!string.IsNullOrEmpty(value))
                return value;
        }

        return null;
    }

    private static string? FirstText(XElement? parent, string localName)
    {
        var value = parent?.Elements(DcNs + localName).FirstOrDefault()?.Value?.Trim();
        if (string.IsNullOrWhiteSpace(value))
            value = parent?.Elements(localName).FirstOrDefault()?.Value?.Trim();
        return NullIfEmpty(value);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>
    ///Résout un href du manifeste : décodage URL, chemin relatif au dossier de l'OPF,
    /// puis recherche dans l'archive en ignorant la casse (certaines archives varient).
    /// </summary>
    private static string ResolveManifestHref(string opfDirectory, string href)
    {
        var decoded = Uri.UnescapeDataString(href).Replace('\\', '/');
        var combined = string.IsNullOrEmpty(opfDirectory)
            ? decoded
            : $"{opfDirectory.TrimEnd('/')}/{decoded.TrimStart('/')}";
        return NormalizeEntryPath(combined);
    }

    private static string NormalizeEntryPath(string path)
    {
        var segments = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>();
        foreach (var segment in segments)
        {
            if (segment == ".") continue;
            if (segment == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(segment);
        }
        return string.Join('/', stack);
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string path)
    {
        var direct = archive.GetEntry(path);
        if (direct is not null) return direct;

        foreach (var entry in archive.Entries)
        {
            if (string.Equals(entry.FullName.Replace('\\', '/'), path, StringComparison.OrdinalIgnoreCase))
                return entry;
        }
        return null;
    }
}