using System.IO;
using System.IO.Compression;
using System.Text;
using KoboLibrary.Services;
using KoboLibrary.Services.Epub;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Tests déterministes du service d'empreintes EPUB (lecture seule,
/// aucune modification des fichiers sources).</summary>
public class EpubFingerprintTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-fingerprint-tests-" + Guid.NewGuid().ToString("N"));
    private readonly EpubFingerprintService _service = new();

    public EpubFingerprintTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    internal static byte[] BuildEpub(
        string title = "Livre test",
        string chapterText = "Bonjour le monde.",
        byte[]? cover = null,
        string? variableFile = null,
        CompressionLevel level = CompressionLevel.Optimal,
        DateTimeOffset? date = null)
    {
        cover ??= [0x89, 0x50, 0x4E, 0x47, 0x01, 0x02, 0x03];
        using var memory = new MemoryStream();
        using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Add(string path, string text)
            {
                var entry = archive.CreateEntry(path, level);
                if (date.HasValue) entry.LastWriteTime = date.Value;
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write(text);
            }
            void AddBytes(string path, byte[] bytes)
            {
                var entry = archive.CreateEntry(path, level);
                if (date.HasValue) entry.LastWriteTime = date.Value;
                using var stream = entry.Open();
                stream.Write(bytes, 0, bytes.Length);
            }

            Add("mimetype", "application/epub+zip");
            Add("META-INF/container.xml", """
                <?xml version="1.0" encoding="UTF-8"?>
                <container xmlns="urn:oasis:names:tc:opendocument:xmlns:container" version="1.0">
                  <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
                </container>
                """);
            Add("OEBPS/content.opf", $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="3.0" unique-identifier="uid">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
                    <dc:identifier id="uid">urn:uuid:test-fingerprint</dc:identifier>
                    <dc:title>{title}</dc:title>
                    <dc:creator>Auteur</dc:creator>
                    <dc:language>fr</dc:language>
                  </metadata>
                  <manifest>
                    <item id="chap1" href="chapter1.xhtml" media-type="application/xhtml+xml"/>
                    <item id="cover" href="cover.png" media-type="image/png" properties="cover-image"/>
                  </manifest>
                  <spine><itemref idref="chap1"/></spine>
                </package>
                """);
            Add("OEBPS/chapter1.xhtml", $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <html xmlns="http://www.w3.org/1999/xhtml"><head><title>Chapitre</title></head>
                <body><h1>Chapitre 1</h1><p>{chapterText}</p></body></html>
                """);
            AddBytes("OEBPS/cover.png", cover);
            if (variableFile is not null)
                Add("META-INF/calibre_bookmarks.txt", variableFile);
        }
        return memory.ToArray();
    }

    internal string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void MemeFichierBinaire_EmpreintesIdentiquesEtDeterministes()
    {
        var path = Write("identique.epub", BuildEpub());
        var shaAvant = LibraryService.ComputeSha256(path);

        var a = _service.Compute(path);
        var b = _service.Compute(path);

        Assert.Equal(a, b);
        Assert.Equal(shaAvant, a.BinarySha256);
        Assert.Equal(shaAvant, LibraryService.ComputeSha256(path)); // original non modifié
        Assert.Equal(64, a.StructuralSha256.Length);
        Assert.Equal(64, a.StructuralSecondarySha256.Length);
        Assert.Equal(64, a.TextSha256.Length);
        Assert.True(a.ResourceCount >= 5);
        Assert.True(a.ChapterCount >= 1);
    }

    [Fact]
    public void CompressionZipDifferente_BinaireDiffe_StructurelIdentique()
    {
        var optimal = _service.Compute(Write("optimal.epub", BuildEpub(level: CompressionLevel.Optimal)));
        var stored = _service.Compute(Write("stored.epub", BuildEpub(level: CompressionLevel.NoCompression)));

        Assert.NotEqual(optimal.BinarySha256, stored.BinarySha256);
        Assert.Equal(optimal.StructuralSha256, stored.StructuralSha256);
        Assert.Equal(optimal.StructuralSecondarySha256, stored.StructuralSecondarySha256);
        Assert.Equal(optimal.TextSha256, stored.TextSha256);
    }

    [Fact]
    public void DatesZipDifferentes_BinaireDiffe_StructurelIdentique()
    {
        var day1 = _service.Compute(Write("date1.epub",
            BuildEpub(date: new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero))));
        var day2 = _service.Compute(Write("date2.epub",
            BuildEpub(date: new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero))));

        Assert.NotEqual(day1.BinarySha256, day2.BinarySha256);
        Assert.Equal(day1.StructuralSha256, day2.StructuralSha256);
        Assert.Equal(day1.StructuralSecondarySha256, day2.StructuralSecondarySha256);
        Assert.Equal(day1.TextSha256, day2.TextSha256);
    }

    [Fact]
    public void MetadonneesOpfDifferentes_StructurelDiffe_TextuelIdentique()
    {
        var a = _service.Compute(Write("opf-a.epub", BuildEpub(title: "Titre A")));
        var b = _service.Compute(Write("opf-b.epub", BuildEpub(title: "Titre B")));

        Assert.NotEqual(a.StructuralSha256, b.StructuralSha256); // OPF toujours inclus
        Assert.NotEqual(a.StructuralSecondarySha256, b.StructuralSecondarySha256);
        Assert.Equal(a.TextSha256, b.TextSha256); // chapitres inchangés
    }

    [Fact]
    public void ChapitresDifferents_EmpreinteTextuelleDifferente()
    {
        var a = _service.Compute(Write("chap-a.epub", BuildEpub(chapterText: "Texte un.")));
        var b = _service.Compute(Write("chap-b.epub", BuildEpub(chapterText: "Texte deux.")));

        Assert.NotEqual(a.TextSha256, b.TextSha256);
        Assert.NotEqual(a.StructuralSha256, b.StructuralSha256);
    }

    [Fact]
    public void CouverturesDifferentes_StructurelDiffe_TextuelIdentique()
    {
        var a = _service.Compute(Write("cover-a.epub", BuildEpub(cover: [1, 2, 3, 4])));
        var b = _service.Compute(Write("cover-b.epub", BuildEpub(cover: [9, 8, 7, 6])));

        Assert.NotEqual(a.StructuralSha256, b.StructuralSha256); // images jamais ignorées
        Assert.NotEqual(a.StructuralSecondarySha256, b.StructuralSecondarySha256);
        Assert.Equal(a.TextSha256, b.TextSha256);
    }

    [Fact]
    public void RessourceVariableDocumentee_SecondaireIdentique_CompleteDifferente()
    {
        var a = _service.Compute(Write("var-a.epub", BuildEpub(variableFile: "bookmark A")));
        var b = _service.Compute(Write("var-b.epub", BuildEpub(variableFile: "bookmark B")));

        Assert.NotEqual(a.StructuralSha256, b.StructuralSha256);
        Assert.Equal(a.StructuralSecondarySha256, b.StructuralSecondarySha256);
        Assert.Equal(a.TextSha256, b.TextSha256);
        Assert.Contains("META-INF/calibre_bookmarks.txt", a.ExcludedSecondaryResources);
    }

    [Fact]
    public void NormalisationTextuelle_IgnoreEspacesFinsDeLigneEtSerialisationXml()
    {
        var a = Write("norm-a.epub", BuildEpub(chapterText: "Bonjour   le\r\nmonde."));
        var b = Write("norm-b.epub", BuildEpub(chapterText: "  Bonjour le monde.  "));

        var fa = _service.Compute(a);
        var fb = _service.Compute(b);

        Assert.Equal(fa.TextSha256, fb.TextSha256);
        Assert.NotEqual(fa.StructuralSha256, fb.StructuralSha256); // le XHTML brut diffère
    }
}
