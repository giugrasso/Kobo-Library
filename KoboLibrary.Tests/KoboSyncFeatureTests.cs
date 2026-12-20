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
        KoboCatalogItemStatus status, string? isbn = null, string relative = "") => new(
        id, title, author, isbn, "", "", 0, 0, "", 0, 0,
        id.StartsWith("file://", StringComparison.OrdinalIgnoreCase),
        "6", "", relative, "", status, KoboCatalogFormat.Kepub, "", null, "");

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
    public void KoboPlacement_SanitizeEtCheminRelatif()
    {
        Assert.Equal("KoboLibrary", KoboPlacement.LibraryFolder);
        Assert.Equal("Auteur- Test", KoboPlacement.SanitizeSegment("Auteur: Test"));
        Assert.Equal("Livre", KoboPlacement.SanitizeSegment("Livre.  ")); // points/espaces de fin retirés

        var avecSerie = Local("Le Livre", "Auteur & Co", series: "Saga: Tome", fileName: "livre.epub");
        var sansSerie = Local("Seul", "Auteur", fileName: "seul.kepub.epub");

        Assert.Equal(
            Path.Combine("KoboLibrary", "Auteur & Co", "Saga- Tome", "Le Livre", "Le Livre.epub"),
            KoboPlacement.BuildRelativePath(avecSerie));
        Assert.Equal(
            Path.Combine("KoboLibrary", "Auteur", "Seul", "Seul.kepub.epub"),
            KoboPlacement.BuildRelativePath(sansSerie));
    }

    [Fact]
    public void KoboPlacement_ClasseLesLivres()
    {
        var device = Device("D:");
        var presentHorsArbo = Entry("file:///mnt/onboard/Auteur/Livre.kepub.epub", "Livre", "Auteur",
            KoboCatalogItemStatus.PresentOnDevice, relative: "Auteur\\Livre.kepub.epub");
        var presentRange = Entry("file:///mnt/onboard/KoboLibrary/Auteur/Livre/Livre.kepub.epub", "Livre rangé", "Auteur",
            KoboCatalogItemStatus.PresentOnDevice, relative: "KoboLibrary\\Auteur\\Livre rangé\\Livre rangé.kepub.epub");
        var reference = Entry("guid-reference", "Référence", "Auteur", KoboCatalogItemStatus.RemoteOrNotDownloaded);

        var liéRéorganiser = Local("Livre", "Auteur", fileName: "livre.epub", id: 1, koboContentId: presentHorsArbo.ContentId);
        var liéRangé = Local("Livre rangé", "Auteur", fileName: "r.epub", id: 2, koboContentId: presentRange.ContentId);
        var liéRéférence = Local("Référence", "Auteur", fileName: "ref.epub", id: 3, koboContentId: reference.ContentId);
        var nouveau = Local("Tout nouveau", "Nouvel auteur", fileName: "nouveau.epub", id: 4);

        var plan = KoboPlacement.Build(
            [liéRéorganiser, liéRangé, liéRéférence, nouveau],
            [presentHorsArbo, presentRange, reference], device);

        Assert.Equal(1, plan.NewCount);
        Assert.Equal(1, plan.AlreadyPresentCount);
        Assert.Equal(1, plan.ReorganizeCount);
        Assert.Equal(1, plan.AmbiguousCount);
        Assert.Equal(0, plan.ConflictCount);

        Assert.Equal(KoboPlacementKind.Reorganize, plan.Entries.Single(e => e.Book.Id == 1).Kind);
        Assert.Equal(KoboPlacementKind.AlreadyPresent, plan.Entries.Single(e => e.Book.Id == 2).Kind);
        Assert.Equal(KoboPlacementKind.Ambiguous, plan.Entries.Single(e => e.Book.Id == 3).Kind);
        Assert.Equal(KoboPlacementKind.NewToSend, plan.Entries.Single(e => e.Book.Id == 4).Kind);
        Assert.True(plan.Entries.Single(e => e.Book.Id == 4).Executable);
        Assert.False(plan.Entries.Single(e => e.Book.Id == 1).Executable);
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

        // Idempotence : une seconde exécution ne recopie pas.
        var second = service.Synchronize(plan, device);
        Assert.Equal(0, second.CopiedCount);
        Assert.Equal(0, second.FailedCount);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(dest)!, "*.epub"));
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

        var result = new KoboFileSyncService(new KoboConnectionManager()).Synchronize(plan, device);

        Assert.Equal(0, result.CopiedCount);
        Assert.Equal(1, result.FailedCount);
        Assert.Contains("EPUB invalide", result.Items.Single().Message, StringComparison.OrdinalIgnoreCase);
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
