using System.IO.Compression;
using System.Text;

namespace KoboLibrary.Tests;

/// <summary>
/// Construit des EPUB fictifs en mémoire pour tester EpubService
/// sans dépendre de fichiers binaires de test.
/// </summary>
internal static class EpubBuilder
{
    public const string DefaultOpfPath = "OEBPS/content.opf";

    public static string ContainerXml(string opfFullPath) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0">
          <rootfiles>
            <rootfile full-path="{opfFullPath}" media-type="application/oebps-package+xml"/>
          </rootfiles>
        </container>
        """;

    public static string DefaultOpf => """
        <?xml version="1.0" encoding="UTF-8"?>
        <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
          <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
            <dc:identifier id="uid">urn:uuid:11111111-2222-3333-4444-555555555555</dc:identifier>
            <dc:title>Titre de test</dc:title>
            <dc:creator>Auteur Un</dc:creator>
            <dc:language>fr</dc:language>
          </metadata>
          <manifest>
            <item id="nav" href="nav.xhtml" media-type="application/xhtml+xml" properties="nav"/>
            <item id="coverimage" href="cover.jpg" media-type="image/jpeg" properties="cover-image"/>
          </manifest>
          <spine/>
        </package>
        """;

    /// <summary>
    /// Assemble une archive EPUB. Les entrées supplémentaires (couverture, chapitres…)
    /// sont ajoutées via <paramref name="extraEntries"/>.
    /// </summary>
    public static byte[] Build(
        string opfPath = DefaultOpfPath,
        string? opfContent = null,
        bool includeContainer = true,
        string? containerOpfFullPath = null,
        Action<ZipArchive>? extraEntries = null)
    {
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (includeContainer)
                AddEntry(archive, "META-INF/container.xml", ContainerXml(containerOpfFullPath ?? opfPath));

            AddEntry(archive, opfPath, opfContent ?? DefaultOpf);
            extraEntries?.Invoke(archive);
        }
        return memory.ToArray();
    }

    /// <summary>EPUB avec titre et identifiant propres : chaque appel produit un
    /// contenu unique (utile pour tester l'import et la détection de doublons).</summary>
    public static byte[] BuildBook(string title, string uid)
    {
        var opf = DefaultOpf
            .Replace("urn:uuid:11111111-2222-3333-4444-555555555555", $"urn:uuid:{uid}")
            .Replace("<dc:title>Titre de test</dc:title>", $"<dc:title>{title}</dc:title>");
        return Build(opfContent: opf);
    }

    public static void AddEntry(ZipArchive archive, string entryPath, string content)
    {
        var entry = archive.CreateEntry(entryPath);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    public static void AddBinaryEntry(ZipArchive archive, string entryPath, byte[] content)
    {
        var entry = archive.CreateEntry(entryPath);
        using var stream = entry.Open();
        stream.Write(content);
    }
}