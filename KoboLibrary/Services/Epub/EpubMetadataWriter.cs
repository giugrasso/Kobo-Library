using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Epub;

/// <summary>
/// Réécrit un EPUB dans une copie de destination avec les métadonnées locales
/// de l'ouvrage (OPF : titre, auteurs, ISBN, série/tome, langue, éditeur,
/// date, description) et, si fournie, la couverture locale.
/// Ne modifie JAMAIS le fichier source : lit l'archive, produit une nouvelle
/// archive valide (mimetype en premier, non compressé) et l'écrit à
/// <c>destinationPath</c>. Les règles « ne pas effacer avec une valeur vide »
/// sont appliquées : un champ local vide ou un placeholder est ignoré.
/// </summary>
public sealed class EpubMetadataWriter
{
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";
    private static readonly XNamespace ContainerNs = "urn:oasis:names:tc:opendocument:xmlns:container";

    private static readonly XmlReaderSettings SafeXmlSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    public void Rewrite(string sourceEpubPath, string destinationEpubPath, Book book, byte[]? coverData)
    {
        ArgumentNullException.ThrowIfNull(book);
        if (string.IsNullOrWhiteSpace(sourceEpubPath) || !File.Exists(sourceEpubPath))
            throw new FileNotFoundException("Fichier EPUB source introuvable.", sourceEpubPath);
        if (string.Equals(Path.GetFullPath(sourceEpubPath), Path.GetFullPath(destinationEpubPath),
                StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("La destination doit être distincte de la source.", nameof(destinationEpubPath));

        ImageType? coverType = null;
        if (coverData is { Length: > 0 })
        {
            coverType = DetectImageType(coverData)
                ?? throw new ArgumentException("Couverture locale non reconnue (JPEG, PNG, GIF, WebP ou SVG attendu).",
                    nameof(coverData));
        }
        else
        {
            coverData = null;
        }

        var replacements = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        string opfPath;
        using var sourceStream = new FileStream(sourceEpubPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var source = new ZipArchive(sourceStream, ZipArchiveMode.Read);
        {
            var containerEntry = FindEntry(source, "META-INF/container.xml")
                ?? throw new EpubFormatException("META-INF/container.xml absent : EPUB non exploitable.");
            XDocument container;
            using (var stream = containerEntry.Open())
            using (var reader = XmlReader.Create(stream, SafeXmlSettings))
                container = XDocument.Load(reader);

            var rootFiles = container.Root?
                .Elements(ContainerNs + "rootfiles")
                .Elements(ContainerNs + "rootfile")
                .Attributes("full-path")
                .Select(a => (string)a)
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .ToList() ?? [];
            opfPath = rootFiles.FirstOrDefault(p => FindEntry(source, NormalizePath(p)) is not null)!
                ?? throw new EpubFormatException("Aucun fichier OPF déclaré n'est présent dans l'archive.");
            opfPath = FindEntry(source, NormalizePath(opfPath))!.FullName;

            var opfEntry = FindEntry(source, opfPath)!;
            XDocument opf;
            using (var stream = opfEntry.Open())
            using (var reader = XmlReader.Create(stream, SafeXmlSettings))
                opf = XDocument.Load(reader);

            var package = opf.Root ?? throw new EpubFormatException("Fichier OPF vide ou invalide.");
            var metadata = package.Element(OpfNs + "metadata") ?? package.Element("metadata");
            if (metadata is null)
            {
                metadata = new XElement(OpfNs + "metadata");
                package.Add(metadata);
            }
            var manifest = package.Element(OpfNs + "manifest") ?? package.Element("manifest");
            var version = package.Attribute("version")?.Value ?? "2.0";
            var isEpub3 = version.StartsWith("3", StringComparison.Ordinal);

            var opfDirectory = Path.GetDirectoryName(opfPath.Replace('/', Path.DirectorySeparatorChar))?
                .Replace(Path.DirectorySeparatorChar, '/') ?? "";

            ApplyMetadata(metadata, book, isEpub3);

            if (coverData is not null && coverType is not null)
            {
                if (manifest is null)
                {
                    manifest = new XElement(OpfNs + "manifest");
                    package.Add(manifest);
                }
                var coverEntryPath = ApplyCover(manifest, metadata, source, opfDirectory, coverData, coverType, isEpub3);
                replacements[coverEntryPath] = coverData;
            }

            byte[] opfBytes;
            using (var ms = new MemoryStream())
            {
                using (var writer = XmlWriter.Create(ms, new XmlWriterSettings
                       {
                           Encoding = new UTF8Encoding(false),
                           Indent = false,
                           NewLineHandling = NewLineHandling.None,
                       }))
                    opf.Save(writer);
                // Le sérialiseur choisit parfois le préfixe « opf: » pour les
                // éléments du namespace OPF dès que xmlns:opf est déclaré (pour
                // les attributs opf:role/opf:scheme). Nickel attend le format
                // standard sans préfixe sur ces éléments : on retire « opf: »
                // des balises uniquement (jamais des attributs).
                var xml = Encoding.UTF8.GetString(ms.ToArray());
                xml = Regex.Replace(xml, "<(/?)opf:", "<$1");
                opfBytes = Encoding.UTF8.GetBytes(xml);
            }
            replacements[opfPath] = opfBytes;

            var directory = Path.GetDirectoryName(destinationEpubPath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            using var output = new FileStream(destinationEpubPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            using var target = new ZipArchive(output, ZipArchiveMode.Create);
            var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Le mimetype doit être la première entrée, non compressée.
            var mimeBytes = Encoding.ASCII.GetBytes("application/epub+zip");
            var mimeEntry = target.CreateEntry("mimetype", CompressionLevel.NoCompression);
            using (var ms = mimeEntry.Open())
                ms.Write(mimeBytes, 0, mimeBytes.Length);
            written.Add("mimetype");

            foreach (var entry in source.Entries)
            {
                var normalized = entry.FullName.Replace('\\', '/');
                if (normalized.Equals("mimetype", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!written.Add(normalized))
                    continue;

                if (entry.FullName.EndsWith("/", StringComparison.Ordinal))
                {
                    target.CreateEntry(normalized);
                    continue;
                }

                var newEntry = target.CreateEntry(normalized, CompressionLevel.Optimal);
                using var outStream = newEntry.Open();
                if (replacements.TryGetValue(normalized, out var replacement))
                {
                    outStream.Write(replacement, 0, replacement.Length);
                }
                else
                {
                    using var inStream = entry.Open();
                    inStream.CopyTo(outStream);
                }
            }

            // Nouvelles entrées (couverture ajoutée absente de l'archive source).
            foreach (var (path, data) in replacements)
            {
                if (written.Contains(path))
                    continue;
                written.Add(path);
                var newEntry = target.CreateEntry(path, CompressionLevel.Optimal);
                using var outStream = newEntry.Open();
                outStream.Write(data, 0, data.Length);
            }
        }
    }

    private static void ApplyMetadata(XElement metadata, Book book, bool isEpub3)
    {
        // Titre
        if (!string.IsNullOrWhiteSpace(book.Title))
            SetDcElement(metadata, "title", book.Title.Trim(), keepFirst: true);

        // Auteur(s) : un dc:creator par auteur (« A, B » tel que stocké dans Book).
        if (!string.IsNullOrWhiteSpace(book.Author) && book.Author != Book.PlaceholderAuthor &&
            book.Author != "Auteur inconnu")
        {
            var authors = book.Author.Split(",", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (authors.Length > 0)
            {
                foreach (var existing in metadata.Elements(DcNs + "creator").ToList())
                    existing.Remove();
                foreach (var author in authors)
                    metadata.Add(new XElement(DcNs + "creator", author));
            }
        }

        if (!string.IsNullOrWhiteSpace(book.Language))
            SetDcElement(metadata, "language", book.Language.Trim(), keepFirst: true);
        if (!string.IsNullOrWhiteSpace(book.Publisher))
            SetDcElement(metadata, "publisher", book.Publisher.Trim(), keepFirst: true);
        if (!string.IsNullOrWhiteSpace(book.PublishedDate))
            SetDcElement(metadata, "date", book.PublishedDate.Trim(), keepFirst: true);
        if (!string.IsNullOrWhiteSpace(book.Description))
            SetDcElement(metadata, "description", book.Description.Trim(), keepFirst: true);

        if (!string.IsNullOrWhiteSpace(book.Isbn))
        {
            var isbn = book.Isbn.Trim();
            var identifier = metadata.Elements(DcNs + "identifier").FirstOrDefault(i =>
                (i.Attribute("scheme")?.Value ?? i.Attribute(OpfNs + "scheme")?.Value ?? "")
                    .Contains("isbn", StringComparison.OrdinalIgnoreCase));
            if (identifier is not null)
            {
                identifier.Value = isbn;
            }
            else
            {
                metadata.Add(new XElement(DcNs + "identifier",
                    new XAttribute("id", "kobolibrary-isbn"),
                    new XAttribute("scheme", "ISBN"),
                    isbn));
            }
        }

        if (!string.IsNullOrWhiteSpace(book.Series))
        {
            var series = book.Series.Trim();
            var volume = book.VolumeNumber?.Trim() ?? "";

            // EPUB 3 : belongs-to-collection + collection-type + group-position.
            var collection = metadata.Elements(OpfNs + "meta")
                .Concat(metadata.Elements("meta"))
                .FirstOrDefault(m => (string?)m.Attribute("property") == "belongs-to-collection");
            string collectionId;
            if (collection is not null)
            {
                collection.Value = series;
                collectionId = collection.Attribute("id")?.Value ?? "kobolibrary-series";
                collection.SetAttributeValue("id", collectionId);
            }
            else
            {
                collectionId = "kobolibrary-series";
                metadata.Add(new XElement(OpfNs + "meta",
                    new XAttribute("property", "belongs-to-collection"),
                    new XAttribute("id", collectionId),
                    series));
            }
            var typeMeta = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
                .FirstOrDefault(m => (string?)m.Attribute("refines") == $"#{collectionId}" &&
                                     (string?)m.Attribute("property") == "collection-type");
            if (typeMeta is null)
                metadata.Add(new XElement(OpfNs + "meta",
                    new XAttribute("refines", $"#{collectionId}"),
                    new XAttribute("property", "collection-type"), "series"));
            else
                typeMeta.Value = "series";
            var positionMeta = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
                .FirstOrDefault(m => (string?)m.Attribute("refines") == $"#{collectionId}" &&
                                     (string?)m.Attribute("property") == "group-position");
            if (!string.IsNullOrWhiteSpace(volume))
            {
                if (positionMeta is null)
                    metadata.Add(new XElement(OpfNs + "meta",
                        new XAttribute("refines", $"#{collectionId}"),
                        new XAttribute("property", "group-position"), volume));
                else
                    positionMeta.Value = volume;
            }

            // Variante Calibre (lue en priorité par de nombreux firmwares Kobo).
            var calibreSeries = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
                .FirstOrDefault(m => (string?)m.Attribute("name") == "calibre:series");
            if (calibreSeries is null)
                metadata.Add(new XElement(OpfNs + "meta",
                    new XAttribute("name", "calibre:series"), new XAttribute("content", series)));
            else
                calibreSeries.SetAttributeValue("content", series);
            if (!string.IsNullOrWhiteSpace(volume))
            {
                var calibreIndex = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
                    .FirstOrDefault(m => (string?)m.Attribute("name") == "calibre:series_index");
                if (calibreIndex is null)
                    metadata.Add(new XElement(OpfNs + "meta",
                        new XAttribute("name", "calibre:series_index"), new XAttribute("content", volume)));
                else
                    calibreIndex.SetAttributeValue("content", volume);
            }
        }
    }

    private static void SetDcElement(XElement metadata, string localName, string value, bool keepFirst)
    {
        var elements = metadata.Elements(DcNs + localName).ToList();
        if (elements.Count == 0)
        {
            metadata.Add(new XElement(DcNs + localName, value));
            return;
        }
        elements[0].Value = value;
        if (keepFirst)
        {
            for (var i = 1; i < elements.Count; i++)
                elements[i].Remove();
        }
    }

    private static string ApplyCover(
        XElement manifest, XElement metadata, ZipArchive archive, string opfDirectory,
        byte[] coverData, ImageType coverType, bool isEpub3)
    {
        var items = manifest.Elements(OpfNs + "item").Concat(manifest.Elements("item")).ToList();
        var metaCover = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
            .FirstOrDefault(m => (string?)m.Attribute("name") == "cover");
        var metaCoverId = (string?)metaCover?.Attribute("content");
        var coverItem = items.FirstOrDefault(i =>
                (i.Attribute("properties")?.Value ?? "")
                    .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains("cover-image", StringComparer.OrdinalIgnoreCase))
            ?? items.FirstOrDefault(i =>
                !string.IsNullOrWhiteSpace(metaCoverId) &&
                string.Equals((string?)i.Attribute("id"), metaCoverId, StringComparison.OrdinalIgnoreCase))
            ?? items.FirstOrDefault(i =>
                string.Equals((string?)i.Attribute("id"), "cover", StringComparison.OrdinalIgnoreCase));

        if (coverItem is not null)
        {
            var href = coverItem.Attribute("href")?.Value;
            var id = coverItem.Attribute("id")?.Value;
            if (string.IsNullOrWhiteSpace(href))
            {
                id = string.IsNullOrWhiteSpace(id) ? "kobolibrary-cover" : id;
                var coverFile = EnsureFileNameFree(archive, opfDirectory, id + coverType.Extension);
                coverItem.SetAttributeValue("id", id);
                coverItem.SetAttributeValue("href", coverFile);
                coverItem.SetAttributeValue("media-type", coverType.MimeType);
                SetCoverProperties(coverItem, isEpub3);
                EnsureCoverMeta(metadata, id);
                return ResolveManifestHref(opfDirectory, coverFile);
            }
            if (string.IsNullOrWhiteSpace(id))
            {
                id = "kobolibrary-cover";
                coverItem.SetAttributeValue("id", id);
            }

            var path = ResolveManifestHref(opfDirectory, href!);
            coverItem.SetAttributeValue("media-type", coverType.MimeType);
            SetCoverProperties(coverItem, isEpub3);
            EnsureCoverMeta(metadata, id);
            return path;
        }

        // Aucune couverture déclarée : ajouter un nouvel item de manifeste.
        const string newId = "kobolibrary-cover";
        var newFile = EnsureFileNameFree(archive, opfDirectory, newId + coverType.Extension);
        manifest.Add(new XElement(OpfNs + "item",
            new XAttribute("id", newId),
            new XAttribute("href", newFile),
            new XAttribute("media-type", coverType.MimeType),
            new XAttribute("properties", "cover-image")));
        EnsureCoverMeta(metadata, newId);
        return ResolveManifestHref(opfDirectory, newFile);
    }

    private static string EnsureFileNameFree(ZipArchive archive, string opfDirectory, string fileName)
    {
        var candidate = fileName;
        var index = 2;
        while (FindEntry(archive, ResolveManifestHref(opfDirectory, candidate)) is not null)
        {
            var ext = Path.GetExtension(fileName);
            candidate = $"{Path.GetFileNameWithoutExtension(fileName)}-{index++}{ext}";
        }
        return candidate;
    }

    private static void SetCoverProperties(XElement item, bool isEpub3)
    {
        if (!isEpub3)
            return;
        var props = (item.Attribute("properties")?.Value ?? "")
            .Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (!props.Contains("cover-image", StringComparer.OrdinalIgnoreCase))
            props.Add("cover-image");
        item.SetAttributeValue("properties", string.Join(' ', props));
    }

    private static void EnsureCoverMeta(XElement metadata, string coverItemId)
    {
        var meta = metadata.Elements(OpfNs + "meta").Concat(metadata.Elements("meta"))
            .FirstOrDefault(m => (string?)m.Attribute("name") == "cover");
        if (meta is null)
            metadata.Add(new XElement(OpfNs + "meta",
                new XAttribute("name", "cover"), new XAttribute("content", coverItemId)));
        else
            meta.SetAttributeValue("content", coverItemId);
    }

    private static string ResolveManifestHref(string opfDirectory, string href)
    {
        var decoded = Uri.UnescapeDataString(href).Replace('\\', '/');
        var combined = string.IsNullOrEmpty(opfDirectory)
            ? decoded
            : $"{opfDirectory.TrimEnd('/')}/{decoded.TrimStart('/')}";
        var segments = combined.Split('/', StringSplitOptions.RemoveEmptyEntries);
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

    private static string NormalizePath(string path)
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

    private sealed record ImageType(string MimeType, string Extension);

    private static ImageType? DetectImageType(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF)
            return new ImageType("image/jpeg", ".jpg");
        if (data.Length >= 8 && data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
            return new ImageType("image/png", ".png");
        if (data.Length >= 6 && data[0] == 'G' && data[1] == 'I' && data[2] == 'F')
            return new ImageType("image/gif", ".gif");
        if (data.Length >= 12 && data[0] == 'R' && data[1] == 'I' && data[2] == 'F' && data[3] == 'F' &&
            data[8] == 'W' && data[9] == 'E' && data[10] == 'B' && data[11] == 'P')
            return new ImageType("image/webp", ".webp");
        var text = Encoding.UTF8.GetString(data.AsSpan(0, Math.Min(data.Length, 512))).TrimStart();
        if (text.StartsWith("<svg", StringComparison.OrdinalIgnoreCase) ||
            (text.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) &&
             text.Contains("<svg", StringComparison.OrdinalIgnoreCase)))
            return new ImageType("image/svg+xml", ".svg");
        return null;
    }
}
