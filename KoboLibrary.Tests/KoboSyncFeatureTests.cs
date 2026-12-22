using System.IO;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Tests de l'état de lecture (filtres/tri/libellé) et de la
/// synchronisation physique des EPUB (plan de placement + envoi de fichiers,
/// aucune écriture dans KoboReader.sqlite). Bases et volumes synthétiques
/// uniquement — aucune Kobo réelle.</summary>
public class KoboSyncFeatureTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-sync-feature-" + Guid.NewGuid().ToString("N"));

    public KoboSyncFeatureTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    private static Book Local(string title, string author, string series = "",
        string volume = "", string fileName = "livre.epub", long id = 1, string? koboContentId = null,
        string? isbn = null) => new()
    {
        Id = id,
        Title = title,
        Author = author,
        Series = series,
        VolumeNumber = volume,
        Isbn = isbn,
        FilePath = Path.Combine("bibliotheque", fileName),
        KoboContentId = koboContentId ?? "",
    };

    private static KoboCatalogBook Entry(string id, string title, string author,
        KoboCatalogItemStatus status, string? isbn = null, string relative = "", string fullPath = "") => new(
        id, title, author, isbn, "", "", 0, 0, "", 0, 0,
        id.StartsWith("file://", StringComparison.OrdinalIgnoreCase),
        "6", "", relative, fullPath, status, KoboCatalogFormat.Kepub, "", null, "");

    private static KoboDeviceInfo Device(string root) => new(root, "KOBO-test", Path.Combine(root, ".kobo", "KoboReader.sqlite"));

    private KoboDeviceInfo MakeDevice()
    {
        var dir = Path.Combine(_root, "device-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".kobo"));
        File.WriteAllText(Path.Combine(dir, ".kobo", "KoboReader.sqlite"), "");
        return Device(dir);
    }

    // ---- État de lecture (filtres / tri / libellé) ---------------------------

    [Fact]
    public void Book_LibelleEtatDeLectureRespecteLesDonnees()
    {
        var nonLu = new Book { ReadingPercentRead = -1 };
        var nonLuZero = new Book { ReadingPercentRead = 0, ReadingReadStatus = 0 };
        var enCours = new Book { ReadingPercentRead = 37, ReadingReadStatus = 1 };
        var commenceZero = new Book { ReadingPercentRead = 0, ReadingDateLastRead = "2026-12-18T18:56:43Z" };
        var termine = new Book { ReadingPercentRead = 100, ReadingReadStatus = 2 };

        Assert.Equal("Non lu — 0 %", nonLu.ReadingStatusLabel);
        Assert.Equal("Non lu — 0 %", nonLuZero.ReadingStatusLabel);
        Assert.Equal("En cours — 37 %", enCours.ReadingStatusLabel);
        Assert.Equal("En cours — 0 %", commenceZero.ReadingStatusLabel);
        Assert.Equal("Terminé — 100 %", termine.ReadingStatusLabel);
        Assert.False(nonLu.HasReadingData);
        Assert.Equal(0, nonLu.ReadingProgressValue);
        Assert.Equal(37, enCours.ReadingProgressValue);
        Assert.Equal(100, termine.ReadingProgressValue);
    }

    [Fact]
    public void BookQuery_FiltreEtTriParEtatDeLecture()
    {
        var nonLu = Local("Z non lu", "Auteur"); nonLu.ReadingPercentRead = -1;
        var enCours = Local("B en cours", "Auteur"); enCours.ReadingPercentRead = 42; enCours.ReadingReadStatus = 1;
        var termine = Local("A terminé", "Auteur"); termine.ReadingPercentRead = 100; termine.ReadingReadStatus = 2;
        var books = new[] { nonLu, enCours, termine };

        Assert.Equal(["A terminé"], BookQuery.FilterByReading(books, BookReadFilter.Finished).Select(b => b.Title));
        Assert.Equal(["B en cours"], BookQuery.FilterByReading(books, BookReadFilter.InProgress).Select(b => b.Title));
        Assert.Equal(["Z non lu"], BookQuery.FilterByReading(books, BookReadFilter.Unread).Select(b => b.Title));

        var sorted = BookQuery.Sort(books, BookSort.ReadingStatus).Select(b => b.Title).ToList();
        Assert.Equal(["B en cours", "A terminé", "Z non lu"], sorted);
    }

    // ---- Placement / nommage --------------------------------------------------

    [Fact]
    public void FichierLiseuseAuxMetadonneesReecrites_NApparaitPlusEnConflit()
    {
        // Après une synchronisation métadonnées/couverture, le fichier de la
        // liseuse n'est plus identique octet pour octet au fichier local
        // (OPF/couverture réécrits) mais les chapitres sont identiques :
        // ce n'est pas un conflit.
        var localPath = Path.Combine(_root, "local.epub");
        var opfLocal = EpubBuilder.DefaultOpf.Replace("<dc:title>Titre de test</dc:title><dc:creator>Auteur Un</dc:creator>", "<dc:title>Titre local</dc:title><dc:creator>Auteur Local</dc:creator>");
        var opfDevice = EpubBuilder.DefaultOpf.Replace("<dc:title>Titre de test</dc:title>", "<dc:title>Titre local</dc:title>");
        File.WriteAllBytes(localPath, BuildWithChapter(opfLocal));
        var book = new Book { Id = 1, Title = "Titre local", Author = "Auteur Local", FilePath = localPath };

        var device = MakeDevice();
        var destination = Path.Combine(KoboPlacement.DeviceRoot(device), KoboPlacement.BuildRelativePath(book));
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.WriteAllBytes(destination, BuildWithChapter(opfDevice));

        var plan = KoboPlacement.Build([book], [], device);

        var entry = Assert.Single(plan.Entries);
        Assert.Equal(KoboPlacementKind.AlreadyPresentStructural, entry.Kind);
        Assert.Equal(0, plan.ConflictCount);
        Assert.Contains("Même contenu de lecture", string.Join(" ", entry.Details));
    }

    private static byte[] BuildWithChapter(string opf) =>
        EpubBuilder.Build(opfContent: opf, extraEntries: zip =>
            EpubBuilder.AddEntry(zip, "OEBPS/chapter.xhtml",
                "<html xmlns=\"http://www.w3.org/1999/xhtml\"><body>Chapitre identique</body></html>"));

    [Fact]
    public void KoboPlacement_SanitizeEtCheminRelatif()
    {
        Assert.Equal("KoboLibrary", KoboPlacement.LibraryFolder);
        Assert.Equal("Auteur- Test", KoboPlacement.SanitizeSegment("Auteur: Test"));
        Assert.Equal("Livre", KoboPlacement.SanitizeSegment("Livre.  ")); // points/espaces de fin retirés
        // Noms réservés Windows (même sur FAT32 côté Windows) : préfixés.
        Assert.Equal("_CON", KoboPlacement.SanitizeSegment("CON"));
        Assert.Equal("_nul.epub", KoboPlacement.SanitizeSegment("nul.epub"));
        Assert.Equal("_com1", KoboPlacement.SanitizeSegment("com1"));

        var avecSerie = Local("Le Livre", "Auteur & Co", series: "Saga: Tome", fileName: "livre.epub");
        var sansSerie = Local("Seul", "Auteur", fileName: "seul.kepub.epub");

        Assert.Equal(
            Path.Combine("KoboLibrary", "Auteur & Co", "Saga- Tome", "Le Livre", "Le Livre.epub"),
            KoboPlacement.BuildRelativePath(avecSerie));
        Assert.Equal(
            Path.Combine("KoboLibrary", "Auteur", "Seul", "Seul.kepub.epub"),
            KoboPlacement.BuildRelativePath(sansSerie));
    }

    private (Book Local, string SourcePath) WriteLocalEpub(string name, byte[] bytes, string author = "Auteur",
        string? title = null, long id = 1, string? koboContentId = null)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, bytes);
        var book = Local(title ?? Path.GetFileNameWithoutExtension(name), author, fileName: name, id: id, koboContentId: koboContentId);
        book.FilePath = path;
        return (book, path);
    }

    private (KoboCatalogBook Entry, string Path) WriteDeviceEpub(KoboDeviceInfo device, string id, string rel,
        byte[] bytes, string title = "Livre Kobo", string author = "Auteur")
    {
        var full = Path.Combine(KoboPlacement.DeviceRoot(device), rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        var entry = Entry(id, title, author, KoboCatalogItemStatus.PresentOnDevice, relative: rel, fullPath: full);
        return (entry, full);
    }

    [Fact]
    public void KoboPlacement_ReconnaitParEmpreintesBinaireStructurelleTextuelleEtAmbigue()
    {
        var device = MakeDevice();

        // 1) SHA binaire identique malgré un titre Kobo différent.
        var sameBytes = EpubBuilder.BuildBook("Livre binaire", "uid-bin");
        var (binLocal, _) = WriteLocalEpub("bin.epub", sameBytes, title: "Titre local différent", id: 1);
        var (binEntry, _) = WriteDeviceEpub(device, "file:///mnt/onboard/A/Livre binaire.kepub.epub",
            "A/Livre binaire.kepub.epub", sameBytes, title: "Titre Kobo totalement différent");

        // 2) Contenu identique avec compression ZIP différente (structurel complet).
        var optimal = EpubFingerprintTests.BuildEpub(title: "Livre structurel", level: System.IO.Compression.CompressionLevel.Optimal);
        var stored = EpubFingerprintTests.BuildEpub(title: "Livre structurel", level: System.IO.Compression.CompressionLevel.NoCompression);
        Assert.NotEqual(LibraryService.ComputeSha256(WriteLocalEpub("tmp-o.epub", optimal).SourcePath),
            LibraryService.ComputeSha256(WriteLocalEpub("tmp-s.epub", stored).SourcePath));
        var (structLocal, _) = WriteLocalEpub("struct.epub", optimal, title: "Livre structurel", id: 2);
        var (structEntry, _) = WriteDeviceEpub(device, "file:///mnt/onboard/B/structurel.kepub.epub",
            "B/structurel.kepub.epub", stored, title: "Titre Kobo autre");

        // 3) OPF différent, chapitre identique → empreinte textuelle identique (probable).
        var opfLocal = EpubFingerprintTests.BuildEpub(title: "Titre local", chapterText: "Même chapitre.");
        var opfDevice = EpubFingerprintTests.BuildEpub(title: "Titre Kobo", chapterText: "Même chapitre.");
        var (textLocal, _) = WriteLocalEpub("text.epub", opfLocal, title: "Titre local", id: 3);
        var (textEntry, _) = WriteDeviceEpub(device, "file:///mnt/onboard/C/texte.kepub.epub",
            "C/texte.kepub.epub", opfDevice, title: "Titre Kobo");

        // 4) Plusieurs exemplaires identiques → ambigu.
        var multiBytes = EpubBuilder.BuildBook("Livre multiple", "uid-multi");
        var (multiLocal, _) = WriteLocalEpub("multi.epub", multiBytes, title: "Livre multiple", id: 4);
        var (multiEntry1, _) = WriteDeviceEpub(device, "file:///mnt/onboard/D/M1.kepub.epub",
            "D/M1.kepub.epub", multiBytes, title: "Exemplaire 1");
        var (multiEntry2, _) = WriteDeviceEpub(device, "file:///mnt/onboard/D/M2.kepub.epub",
            "D/M2.kepub.epub", multiBytes, title: "Exemplaire 2");

        // 5) Métadonnées fortes uniques (titre + auteur) sans empreinte
        //    concordante → correspondance probable (jamais assimilée à une
        //    présence physique, aucune copie automatique).
        var (metaLocal, _) = WriteLocalEpub("meta.epub", EpubBuilder.BuildBook("Livre métadonnées", "uid-meta"),
            title: "Livre métadonnées", author: "Auteur Meta", id: 5);
        var metaDeviceBytes = EpubFingerprintTests.BuildEpub(title: "Livre métadonnées", chapterText: "Contenu totalement autre");
        var (metaEntry, _) = WriteDeviceEpub(device, "file:///mnt/onboard/E/meta.kepub.epub",
            "E/meta.kepub.epub", metaDeviceBytes, title: "Livre métadonnées", author: "Auteur Meta");

        // 6) Aucun candidat → nouveau.
        var (newLocal, _) = WriteLocalEpub("nouveau.epub", EpubBuilder.BuildBook("Livre tout nouveau", "uid-new"),
            title: "Livre tout nouveau", author: "Auteur Neuf", id: 6);

        var catalog = new[] { binEntry, structEntry, textEntry, multiEntry1, multiEntry2, metaEntry };
        var plan = KoboPlacement.Build(
            [binLocal, structLocal, textLocal, multiLocal, metaLocal, newLocal], catalog, device);

        Assert.Equal(KoboPlacementKind.AlreadyPresentBinary, plan.Entries.Single(e => e.Book.Id == 1).Kind);
        Assert.Equal(KoboPlacementKind.AlreadyPresentStructural, plan.Entries.Single(e => e.Book.Id == 2).Kind);
        Assert.Equal(KoboPlacementKind.ProbableMatch, plan.Entries.Single(e => e.Book.Id == 3).Kind);
        Assert.Equal(KoboPlacementKind.Ambiguous, plan.Entries.Single(e => e.Book.Id == 4).Kind);
        Assert.Equal(KoboPlacementKind.ProbableMatch, plan.Entries.Single(e => e.Book.Id == 5).Kind);
        Assert.Equal(KoboPlacementKind.NewToSend, plan.Entries.Single(e => e.Book.Id == 6).Kind);
        Assert.Equal(1, plan.NewCount);
        Assert.Equal(1, plan.AlreadyPresentBinaryCount);
        Assert.Equal(1, plan.AlreadyPresentStructuralCount);
        Assert.Equal(2, plan.ProbableMatchCount);
        Assert.Equal(1, plan.AmbiguousCount);
        Assert.Equal(0, plan.ConflictCount);
        Assert.True(plan.Entries.Single(e => e.Book.Id == 6).Executable);
        Assert.False(plan.Entries.Single(e => e.Book.Id == 1).Executable);
        Assert.False(plan.Entries.Single(e => e.Book.Id == 5).Executable);
    }

    [Fact]
    public void KoboPlacement_CollisionDeNomsEstUnConflit()
    {
        var device = Device("D:");
        var a = Local("Même titre", "Même auteur", series: "S", fileName: "a.epub", id: 1);
        var b = Local("Même titre", "Même auteur", series: "S", fileName: "b.epub", id: 2);

        var plan = KoboPlacement.Build([a, b], [], device);

        Assert.Equal(2, plan.ConflictCount);
        Assert.All(plan.Entries, e => Assert.Equal(KoboPlacementKind.Conflict, e.Kind));
    }

    // ---- Envoi de fichiers ----------------------------------------------------

    private (Book Book, byte[] Bytes) MakeValidBook(string title, string author, string series = "")
    {
        var bytes = EpubBuilder.BuildBook(title, "uid-" + Guid.NewGuid().ToString("N"));
        var source = Path.Combine(_root, "src-" + Guid.NewGuid().ToString("N") + ".epub");
        File.WriteAllBytes(source, bytes);
        var book = Local(title, author, series: series, fileName: Path.GetFileName(source), id: 1);
        book.FilePath = source;
        return (book, bytes);
    }

    [Fact]
    public void EnvoiFichier_CopieIdempotenteEtVerifiee()
    {
        var device = MakeDevice();
        var (book, _) = MakeValidBook("Livre sync", "Auteur Sync");
        var service = new KoboFileSyncService(new KoboConnectionManager());
        var plan = KoboPlacement.Build([book], [], device);
        Assert.Equal(1, plan.NewCount);

        var first = service.Synchronize(plan, device);
        Assert.Equal(1, first.CopiedCount);
        Assert.Equal(0, first.FailedCount);
        var dest = first.Items.Single().DestinationPath;
        Assert.NotNull(dest);
        Assert.True(File.Exists(dest));
        Assert.Equal(LibraryService.ComputeSha256(book.FilePath), LibraryService.ComputeSha256(dest!));

        // Idempotence : une seconde exécution (plan reconstruit) ne recopie pas.
        var replanned = KoboPlacement.Build([book], [], device);
        Assert.Equal(0, replanned.NewCount);
        Assert.Equal(1, replanned.AlreadyPresentCount);
        var second = service.Synchronize(replanned, device);
        Assert.Equal(0, second.CopiedCount);
        Assert.Equal(0, second.FailedCount);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(dest)!, "*.epub"));
    }

    [Fact]
    public void SynchronisationPartielle_CopieLesNouveauxMalgréAmbigusEtIdempotence()
    {
        var device = MakeDevice();
        // Un livre ambigu : deux exemplaires identiques déjà présents.
        var ambiguousBytes = EpubBuilder.BuildBook("Livre ambigu", "uid-amb");
        var (ambiguousBook, _) = WriteLocalEpub("ambigu.epub", ambiguousBytes, title: "Livre ambigu", id: 1);
        var (amb1, _) = WriteDeviceEpub(device, "file:///mnt/onboard/X/A1.kepub.epub", "X/A1.kepub.epub", ambiguousBytes, "Copie 1");
        var (amb2, _) = WriteDeviceEpub(device, "file:///mnt/onboard/X/A2.kepub.epub", "X/A2.kepub.epub", ambiguousBytes, "Copie 2");
        // Un nouveau livre sans candidat.
        var (newBook, _) = WriteLocalEpub("nouveau-partiel.epub", EpubBuilder.BuildBook("Nouveau partiel", "uid-part"),
            title: "Nouveau partiel", author: "Auteur Partiel", id: 2);

        var plan = KoboPlacement.Build([ambiguousBook, newBook], [amb1, amb2], device);
        Assert.Equal(1, plan.AmbiguousCount);
        Assert.Equal(1, plan.NewCount);

        var service = new KoboFileSyncService(new KoboConnectionManager());
        var first = service.Synchronize(plan, device);
        Assert.Equal(1, first.CopiedCount);
        Assert.Equal(0, first.FailedCount);

        // Le livre ambigu n'a pas été copié ; le nouveau l'a été.
        var destNew = Path.Combine(KoboPlacement.DeviceRoot(device), plan.Entries.Single(e => e.Book.Id == 2).TargetRelativePath);
        Assert.True(File.Exists(destNew));
        var destAmb = Path.Combine(KoboPlacement.DeviceRoot(device), plan.Entries.Single(e => e.Book.Id == 1).TargetRelativePath);
        Assert.False(File.Exists(destAmb));

        // Deuxième passe : plus aucun nouveau, aucune recopie.
        var replanned = KoboPlacement.Build([ambiguousBook, newBook], [amb1, amb2], device);
        Assert.Equal(0, replanned.NewCount);
        Assert.Equal(1, replanned.AlreadyPresentCount);
        Assert.Equal(1, replanned.AmbiguousCount);
        var second = service.Synchronize(replanned, device);
        Assert.Equal(0, second.CopiedCount);
        Assert.Equal(0, second.FailedCount);
    }

    [Fact]
    public void KoboPlacement_CollisionDestinationExistanteEstUnConflit()
    {
        var device = MakeDevice();
        var (book, _) = MakeValidBook("Livre destination", "Auteur");
        var plan0 = KoboPlacement.Build([book], [], device);
        var dest = Path.Combine(KoboPlacement.DeviceRoot(device), plan0.Entries.Single().TargetRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllBytes(dest, EpubBuilder.BuildBook("Contenu différent", "uid-other"));

        var plan = KoboPlacement.Build([book], [], device);

        var entry = Assert.Single(plan.Entries);
        Assert.Equal(KoboPlacementKind.Conflict, entry.Kind);
        Assert.Equal(1, plan.ConflictCount);
        Assert.Equal(0, plan.ExecutableCount);
    }

    [Fact]
    public void EnvoiFichier_CollisionSansEcrasement()
    {
        var device = MakeDevice();
        var (book, _) = MakeValidBook("Livre collision", "Auteur");
        var plan = KoboPlacement.Build([book], [], device);
        var dest = Path.Combine(KoboPlacement.DeviceRoot(device), plan.Entries.Single().TargetRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        File.WriteAllBytes(dest, [0x01, 0x02, 0x03]); // contenu différent

        var result = new KoboFileSyncService(new KoboConnectionManager()).Synchronize(plan, device);

        Assert.Equal(0, result.CopiedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Equal("Échec de copie", result.Items.Single().OutcomeLabel);
        Assert.False(result.Items.Single().NickelIntegrationObserved);
        Assert.Contains("différent", result.Items.Single().Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(new byte[] { 0x01, 0x02, 0x03 }, File.ReadAllBytes(dest)); // jamais écrasé
    }

    [Fact]
    public void EnvoiFichier_EPUBInvalideRefuse()
    {
        var device = MakeDevice();
        var source = Path.Combine(_root, "invalide-" + Guid.NewGuid().ToString("N") + ".epub");
        File.WriteAllText(source, "ceci n'est pas un EPUB");
        var book = Local("Invalide", "Auteur", fileName: Path.GetFileName(source), id: 1);
        book.FilePath = source;
        var plan = KoboPlacement.Build([book], [], device);

        Assert.Equal(1, plan.ImpossibleCount);
        Assert.Equal(0, plan.NewCount);
        Assert.Equal(0, plan.ExecutableCount);
        var result = new KoboFileSyncService(new KoboConnectionManager()).Synchronize(plan, device);

        Assert.Equal(0, result.CopiedCount);
        Assert.Empty(result.Items);
        Assert.False(File.Exists(Path.Combine(KoboPlacement.DeviceRoot(device), plan.Entries.Single().TargetRelativePath)));
    }

    [Fact]
    public void EnvoiFichier_DeconnexionUSBInterromptSansCopie()
    {
        var dir = Path.Combine(_root, "absent-" + Guid.NewGuid().ToString("N"));
        var device = Device(dir); // .kobo/KoboReader.sqlite absent
        var (book, _) = MakeValidBook("Livre déconnecté", "Auteur");
        var plan = KoboPlacement.Build([book], [], device);

        var result = new KoboFileSyncService(new KoboConnectionManager()).Synchronize(plan, device);

        Assert.Equal(0, result.CopiedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Contains("non accessible", result.Items.Single().Message, StringComparison.OrdinalIgnoreCase);
    }
}
