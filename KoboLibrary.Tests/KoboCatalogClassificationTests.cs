using System.IO;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Tests de la classification des entrées du catalogue Kobo :
/// livres physiquement présents (fichier local réellement vérifié), références
/// sans fichier local, fichiers introuvables, contenus techniques (ContentType
/// 9/899), indéterminés, et prévention des doublons/auto-associations. Bases
/// et fichiers synthétiques uniquement — aucune Kobo réelle.</summary>
public class KoboCatalogClassificationTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-catalog-classification-" + Guid.NewGuid().ToString("N"));

    public KoboCatalogClassificationTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    private string NewVolume()
    {
        var dir = Path.Combine(_root, "volume-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static void WriteBookFile(string volumeRoot, string relativePath, int length = 16)
    {
        var full = Path.Combine(volumeRoot, relativePath.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        if (length <= 0)
        {
            File.WriteAllBytes(full, []);
            return;
        }
        var bytes = new byte[length];
        bytes[0] = 0x50;
        if (length > 1) bytes[1] = 0x4B;
        File.WriteAllBytes(full, bytes);
    }

    private LibraryService CreateLibrary() => new(Path.Combine(_root, "library-" + Guid.NewGuid().ToString("N")));

    private (KoboSyncService Service, KoboSyncRepository Local, KoboSyncHistoryService History)
        CreateSyncService(LibraryService library)
    {
        var database = new LibraryDatabase(library.DatabasePath);
        var connections = new KoboConnectionManager();
        var inspector = new KoboDatabaseInspector(connections);
        var local = new KoboSyncRepository(database);
        var history = new KoboSyncHistoryService(database);
        var service = new KoboSyncService(
            new KoboDeviceDetector(),
            connections,
            inspector,
            new KoboSchemaAdapter(),
            new KoboBackupService(connections, Path.Combine(_root, "backups-" + Guid.NewGuid().ToString("N"))),
            new KoboReadingDataImporter(connections, inspector),
            local,
            history,
            library);
        return (service, local, history);
    }

    private static Book AddLocalBook(LibraryService library, string fileName, string title, string author, string isbn = "")
    {
        var book = new Book
        {
            Title = title,
            Author = author,
            Isbn = isbn.Length > 0 ? isbn : null,
            FilePath = Path.Combine(library.LibraryRoot, fileName),
        };
        return library.Books.Add(book);
    }

    private static KoboCatalogBook Entry(
        string id,
        string title,
        string author,
        KoboCatalogItemStatus status,
        string? isbn = null,
        int percentRead = 0,
        int annotations = 0,
        bool? isDownloaded = null,
        string relativePath = "")
        => new(
            id, title, author, isbn, "", "", percentRead, 0, "", 0, annotations,
            id.StartsWith("file://", StringComparison.OrdinalIgnoreCase),
            "6", "", relativePath, "", status, KoboCatalogFormat.Unknown, "", isDownloaded, "");

    // ---- Règles pures de classification --------------------------------------

    [Fact]
    public void FileOnboardEpubEtKepubExistants_SontPhysiquementPresents()
    {
        var volume = NewVolume();
        WriteBookFile(volume, "Auteur Un/Livre.epub");
        WriteBookFile(volume, "Auteur Deux/Livre.kepub.epub");

        var epub = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur Un/Livre.epub", "application/x-kobo-epub+zip", true, volume);
        var kepub = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur Deux/Livre.kepub.epub", "application/x-kobo-epub+zip", true, volume);

        Assert.Equal(KoboCatalogItemStatus.PresentOnDevice, epub.Status);
        Assert.Equal(KoboCatalogFormat.Epub, epub.Format);
        Assert.Equal(Path.Combine("Auteur Un", "Livre.epub"), epub.LocalRelativePath);
        Assert.True(File.Exists(epub.LocalFullPath));
        Assert.Contains("Fichier local confirmé", epub.Detail);

        Assert.Equal(KoboCatalogItemStatus.PresentOnDevice, kepub.Status);
        Assert.Equal(KoboCatalogFormat.Kepub, kepub.Format);
        Assert.Equal(Path.Combine("Auteur Deux", "Livre.kepub.epub"), kepub.LocalRelativePath);
        Assert.True(File.Exists(kepub.LocalFullPath));
    }

    [Fact]
    public void FileOnboardSansFichier_EstFichierIntrouvable()
    {
        var volume = NewVolume();

        var result = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur/Livre absent.epub", "application/x-kobo-epub+zip", true, volume);

        Assert.Equal(KoboCatalogItemStatus.FileMissing, result.Status);
        Assert.Equal(Path.Combine("Auteur", "Livre absent.epub"), result.LocalRelativePath);
        Assert.False(File.Exists(result.LocalFullPath));
        Assert.Contains("introuvable", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EntreeSansCheminFichier_EstReferenceSansFichierLocalSansCheminInvente()
    {
        var volume = NewVolume();
        var id = "009086ec-b3e4-4cdc-b430-0a74b82d82d9";

        var inconnu = KoboCatalogClassifier.ClassifyBook(id, "application/x-kobo-epub+zip", null, volume);
        var telecharge = KoboCatalogClassifier.ClassifyBook(id, "application/x-kobo-epub+zip", true, volume);
        var nonTelecharge = KoboCatalogClassifier.ClassifyBook(id, "application/x-kobo-epub+zip", false, volume);

        Assert.Equal(KoboCatalogItemStatus.ReferenceWithoutLocalFile, inconnu.Status);
        Assert.Equal("", inconnu.LocalRelativePath);
        Assert.Equal("", inconnu.LocalFullPath);
        Assert.Contains("non déterminé", inconnu.Detail, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(KoboCatalogItemStatus.ReferenceWithoutLocalFile, telecharge.Status);
        Assert.Equal("", telecharge.LocalRelativePath);

        // IsDownloaded=false explicite : non téléchargé établi par la base
        // (distant/archivé non distingué sans autre preuve).
        Assert.Equal(KoboCatalogItemStatus.RemoteOrNotDownloaded, nonTelecharge.Status);
        Assert.Equal("", nonTelecharge.LocalFullPath);
        Assert.Contains("IsDownloaded=false", nonTelecharge.Detail);
    }

    [Fact]
    public void ExtensionInconnue_FichierPresentMaisStatutIndetermine()
    {
        var volume = NewVolume();
        WriteBookFile(volume, "Auteur/Livre.bin");

        var result = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur/Livre.bin", "", true, volume);

        Assert.Equal(KoboCatalogItemStatus.Unknown, result.Status);
        Assert.Equal(KoboCatalogFormat.Unknown, result.Format);
        Assert.Contains("extension non reconnue", result.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(result.LocalFullPath));
    }

    [Fact]
    public void CheminsInvalidesOuMontageNonResolu_StatutIndetermine()
    {
        var volume = NewVolume();

        var traversal = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/../secret.epub", "", null, volume);
        var caractereInvalide = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur/Li<vre>.epub", "", null, volume);
        var carteSd = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/sd/Livre.epub", "", null, volume);
        var autreMontage = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/autre/Livre.epub", "", null, volume);
        var racineInconnue = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur/Livre.epub", "", null, "");

        Assert.All(new[] { traversal, caractereInvalide, carteSd, autreMontage, racineInconnue },
            r => Assert.Equal(KoboCatalogItemStatus.Unknown, r.Status));
        Assert.Contains("ambigu", traversal.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("invalide", caractereInvalide.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("carte SD", carteSd.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("non prise en charge", autreMontage.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("racine", racineInconnue.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FichierVideOuDossier_StatutIndetermine()
    {
        var volume = NewVolume();
        WriteBookFile(volume, "Auteur/Vide.epub", length: 0);
        Directory.CreateDirectory(Path.Combine(volume, "Auteur", "Dossier.epub"));

        var vide = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur/Vide.epub", "", null, volume);
        var dossier = KoboCatalogClassifier.ClassifyBook(
            "file:///mnt/onboard/Auteur/Dossier.epub", "", null, volume);

        Assert.Equal(KoboCatalogItemStatus.Unknown, vide.Status);
        Assert.Contains("vide", vide.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(KoboCatalogItemStatus.Unknown, dossier.Status);
        Assert.Contains("dossier", dossier.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TypesDeContenu_ChapitreRessourceTechniqueEtInconnu()
    {
        var chapitre = KoboCatalogClassifier.ClassifyNonBookContentType("9", "application/xhtml+xml");
        var ressource = KoboCatalogClassifier.ClassifyNonBookContentType("899", "application/x-kobo-epub+zip");
        var autre = KoboCatalogClassifier.ClassifyNonBookContentType("42", "");

        Assert.Equal(KoboCatalogItemStatus.Technical, chapitre.Status);
        Assert.Equal(KoboCatalogItemStatus.Technical, ressource.Status);
        Assert.Contains("ContentType=9", chapitre.Detail);
        Assert.Contains("ContentType=899", ressource.Detail);
        Assert.Equal(KoboCatalogItemStatus.Unknown, autre.Status);
        Assert.Contains("42", autre.Detail);
    }

    // ---- Intégration catalogue / lecture seule --------------------------------

    [Fact]
    public void CatalogueClasseTousLesTypesEtNeCompteQueLesLivresPhysiques()
    {
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook("file:///mnt/onboard/Present.epub", "Present EPUB", "Auteur A", percentRead: 10);
        builder.AddBook("file:///mnt/onboard/Present.kepub.epub", "Present Kepub", "Auteur B",
            percentRead: 20, isDownloaded: true);
        builder.AddBook("file:///mnt/onboard/Manquant.epub", "Fichier manquant", "Auteur C",
            createLocalFile: false);
        builder.AddBook("guid-non-telecharge", "Reference non telechargee", "Auteur D", isDownloaded: false);
        builder.AddBook("guid-reference", "Reference sans etat", "Auteur E");
        builder.AddBook("file:///mnt/onboard/Inconnu.bin", "Extension inconnue", "Auteur F");
        builder.AddTechnicalEntry("chapitre-1", "9", "Chapitre 1",
            bookId: "file:///mnt/onboard/Present.kepub.epub");
        builder.AddTechnicalEntry("ressource-1", "899", "Ressource interne",
            bookId: "file:///mnt/onboard/Present.kepub.epub");
        builder.AddTechnicalEntry("autre-1", "42", "Type non observe");
        var device = builder.Build();
        var shaAvant = LibraryService.ComputeSha256(device.DatabasePath);

        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);

        // Seules les entrées ContentType=6 constituent les livres/références.
        Assert.Equal(6, catalog.Books.Count);
        Assert.Equal(2, catalog.PresentCount);
        Assert.Equal(2, catalog.ReferenceWithoutLocalFileCount);
        Assert.Equal(1, catalog.RemoteOrNotDownloadedCount);
        Assert.Equal(1, catalog.MissingFileCount);
        Assert.Equal(1, catalog.UnknownBookCount);
        Assert.Equal(3, catalog.Technical.Count);
        Assert.Equal(2, catalog.TechnicalCount);
        Assert.Equal(1, catalog.UnknownNonBookCount);

        Assert.Equal(KoboCatalogItemStatus.PresentOnDevice,
            catalog.Books.Single(b => b.Title == "Present EPUB").Status);
        Assert.Equal(KoboCatalogFormat.Epub,
            catalog.Books.Single(b => b.Title == "Present EPUB").Format);
        Assert.Equal(KoboCatalogItemStatus.PresentOnDevice,
            catalog.Books.Single(b => b.Title == "Present Kepub").Status);
        Assert.Equal(KoboCatalogFormat.Kepub,
            catalog.Books.Single(b => b.Title == "Present Kepub").Format);
        Assert.Equal(KoboCatalogItemStatus.FileMissing,
            catalog.Books.Single(b => b.Title == "Fichier manquant").Status);
        Assert.Equal(KoboCatalogItemStatus.RemoteOrNotDownloaded,
            catalog.Books.Single(b => b.Title == "Reference non telechargee").Status);
        Assert.Equal(KoboCatalogItemStatus.ReferenceWithoutLocalFile,
            catalog.Books.Single(b => b.Title == "Reference sans etat").Status);
        Assert.Equal(KoboCatalogItemStatus.Unknown,
            catalog.Books.Single(b => b.Title == "Extension inconnue").Status);

        Assert.Equal(KoboCatalogItemStatus.Technical,
            catalog.Technical.Single(t => t.ContentId == "chapitre-1").Status);
        Assert.Equal("9", catalog.Technical.Single(t => t.ContentId == "chapitre-1").ContentType);
        Assert.Equal(KoboCatalogItemStatus.Technical,
            catalog.Technical.Single(t => t.ContentId == "ressource-1").Status);
        Assert.Equal(KoboCatalogItemStatus.Unknown,
            catalog.Technical.Single(t => t.ContentId == "autre-1").Status);

        // Lecture seule : la base synthétique n'a pas été modifiée.
        Assert.Equal(shaAvant, LibraryService.ComputeSha256(device.DatabasePath));
    }

    [Fact]
    public void ReferenceSansFichierLocalNestPasAssocieeAutomatiquementEtProgressionConservee()
    {
        const string contentId = "009086ec-b3e4-4cdc-b430-0a74b82d82d9";
        using var builder = new KoboDatabaseBuilder();
        builder.AddBook(contentId, "Livre de reference", "Auteur", isbn: "9782290353431",
            percentRead: 55, readStatus: 1, dateLastRead: "2026-12-10 08:30:00",
            isDownloaded: false);
        var device = builder.Build();
        var shaAvant = LibraryService.ComputeSha256(device.DatabasePath);

        var library = CreateLibrary();
        var book = AddLocalBook(library, "Livre de reference.epub", "Livre de reference", "Auteur",
            isbn: "978-2-290-35343-1");
        var (service, local, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        // Aucune auto-association malgré ISBN/titre/fichier correspondants :
        // l'entrée n'a pas de fichier local.
        Assert.Empty(result.Import!.AutoLinks);
        Assert.Empty(result.Import.Suggestions);
        Assert.Equal(0, result.Catalog!.PresentCount);
        Assert.Equal(1, result.Catalog.ReferenceWithoutLocalFileCount);
        Assert.Equal(1, result.Catalog.RemoteOrNotDownloadedCount);
        var updated = library.Books.GetAll().Single(b => b.Id == book.Id);
        Assert.Equal("", updated.KoboContentId);
        Assert.Equal(KoboSyncStates.None, updated.KoboSyncState);

        // La progression et les métadonnées de la référence sont conservées.
        var state = Assert.Single(local.GetReadingStates());
        Assert.Equal(contentId, state.ContentId);
        Assert.Equal(55, state.PercentRead);
        Assert.Equal(0, state.BookId);
        Assert.Equal("2026-12-10 08:30:00", state.DateLastRead);

        // Le plan de préparation ne déclenche PAS de transfert : il signale
        // l'incertitude liée à la référence existante.
        Assert.NotNull(result.TransferPlan);
        var item = Assert.Single(result.TransferPlan!.Items);
        Assert.Equal(KoboTransferPlanner.KindReferenceCandidate, item.Kind);
        Assert.Equal(contentId, item.DeviceContentId);
        Assert.DoesNotContain(result.TransferPlan.Items,
            i => i.Kind == KoboTransferPlanner.KindLocalAbsent);

        // Association manuelle refusée vers une entrée non physique.
        var manual = service.LinkBookManually(book.Id, contentId, device);
        Assert.False(manual.Success);
        Assert.Contains("physiquement présent", manual.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("", library.Books.GetAll().Single(b => b.Id == book.Id).KoboContentId);

        Assert.Equal(shaAvant, LibraryService.ComputeSha256(device.DatabasePath));
    }

    [Fact]
    public void ComparaisonSeparePhysiqueReferenceEtIncertainSansSuggererLesReferences()
    {
        var localLinkedReference = new Book
        {
            Id = 1, Title = "Livre lie a une reference", Author = "Auteur", KoboContentId = "ref-1",
        };
        var localUnlinked = new Book { Id = 2, Title = "Titre similaire", Author = "Auteur" };
        var catalog = new[]
        {
            Entry("present-1", "Livre present", "Autre auteur", KoboCatalogItemStatus.PresentOnDevice),
            Entry("ref-1", "Reference liee", "Auteur", KoboCatalogItemStatus.ReferenceWithoutLocalFile),
            Entry("ref-2", "Titre similaire", "Auteur", KoboCatalogItemStatus.RemoteOrNotDownloaded,
                isDownloaded: false),
            Entry("file:///mnt/onboard/Absent.epub", "Fichier manquant", "Auteur",
                KoboCatalogItemStatus.FileMissing),
            Entry("file:///mnt/onboard/Inconnu.xyz", "Indetermine", "Auteur",
                KoboCatalogItemStatus.Unknown),
        };

        var comparison = KoboLibraryComparisonService.Compare(
            [localLinkedReference, localUnlinked], catalog);

        // Un lien vers une référence non physique n'est PAS un livre installé.
        Assert.Empty(comparison.Matched);
        Assert.Equal("ref-1", Assert.Single(comparison.MatchedNonPhysicalList).Device.ContentId);

        // Seuls les livres physiquement présents alimentent suggestions/DeviceOnly.
        Assert.Single(comparison.DeviceOnly);
        Assert.Equal("present-1", comparison.DeviceOnly[0].ContentId);
        Assert.Empty(comparison.Suggestions);
        Assert.Single(comparison.ReferenceOnlyList);
        Assert.Equal("ref-2", comparison.ReferenceOnlyList[0].ContentId);
        Assert.Equal(2, comparison.UncertainDeviceList.Count);
        Assert.Contains(comparison.UncertainDeviceList,
            d => d.Status == KoboCatalogItemStatus.FileMissing);
        Assert.Contains(comparison.UncertainDeviceList,
            d => d.Status == KoboCatalogItemStatus.Unknown);
    }

    [Fact]
    public void PlanTransfertSuspendLeTransfertSiUnLivrePhysiqueCorrespondDeja()
    {
        var localDejaPresent = new Book
        {
            Id = 1, Title = "Livre present", Author = "Auteur",
            FilePath = Path.Combine("bibliotheque", "Livre present.epub"),
        };
        var localVraimentAbsent = new Book
        {
            Id = 2, Title = "Livre vraiment absent", Author = "Autre auteur",
            FilePath = Path.Combine("bibliotheque", "Livre vraiment absent.epub"),
        };
        var catalog = new[]
        {
            Entry("file:///mnt/onboard/Livre present.kepub.epub", "Livre present", "Auteur",
                KoboCatalogItemStatus.PresentOnDevice,
                relativePath: Path.Combine("Livre present.kepub.epub")),
        };

        var plan = KoboTransferPlanner.Build([localDejaPresent, localVraimentAbsent], catalog);

        // Correspondance fiable par nom de fichier : pas de transfert en double.
        var existing = Assert.Single(plan.Items, i => i.Kind == KoboTransferPlanner.KindExistingCandidate);
        Assert.Equal(1, existing.LocalBookId);
        Assert.Equal("file:///mnt/onboard/Livre present.kepub.epub", existing.DeviceContentId);
        Assert.DoesNotContain(plan.Items,
            i => i.LocalBookId == 1 && i.Kind == KoboTransferPlanner.KindLocalAbsent);

        // Seul le livre réellement sans correspondance est proposé au transfert.
        var transfer = Assert.Single(plan.Items, i => i.Kind == KoboTransferPlanner.KindLocalAbsent);
        Assert.Equal(2, transfer.LocalBookId);

        // Aucun doublon de livre local dans le plan ; l'entrée candidate n'est
        // pas répétée comme « liseuse seule ».
        var localIds = plan.Items.Where(i => i.LocalBookId > 0).Select(i => i.LocalBookId).ToList();
        Assert.Equal(localIds.Count, localIds.Distinct().Count());
        Assert.DoesNotContain(plan.Items, i => i.Kind == KoboTransferPlanner.KindDeviceOnly);
    }

    [Fact]
    public void PlanTransfertSuspendSiUnFichierReferenceEstIntrouvable()
    {
        var local = new Book
        {
            Id = 1, Title = "Livre manquant", Author = "Auteur",
            FilePath = Path.Combine("bibliotheque", "Livre manquant.epub"),
        };
        var catalog = new[]
        {
            Entry("file:///mnt/onboard/Livre manquant.epub", "Livre manquant", "Auteur",
                KoboCatalogItemStatus.FileMissing,
                relativePath: "Livre manquant.epub"),
        };

        var plan = KoboTransferPlanner.Build([local], catalog);

        var item = Assert.Single(plan.Items);
        Assert.Equal(KoboTransferPlanner.KindReferenceCandidate, item.Kind);
        Assert.Equal(1, item.LocalBookId);
        Assert.Contains("introuvable", item.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(plan.Items, i => i.Kind == KoboTransferPlanner.KindLocalAbsent);
    }

    [Fact]
    public void PlanTransfertIgnoreEditionDifferenteSansCorrespondanceReelle()
    {
        // Deux ISBN renseignés et différents = éditions distinctes (score 40) :
        // cela ne doit PAS suspender le transfert comme une référence
        // correspondante.
        var local = new Book
        {
            Id = 1, Title = "Livre local", Author = "Auteur local",
            Isbn = "9782290353431",
            FilePath = Path.Combine("bibliotheque", "Livre local.epub"),
        };
        var catalog = new[]
        {
            Entry("ref-edition-differente", "Autre livre", "Autre auteur",
                KoboCatalogItemStatus.RemoteOrNotDownloaded,
                isbn: "9782222222227", isDownloaded: false),
        };

        var comparison = KoboLibraryComparisonService.Compare([local], catalog);
        // Aucune suggestion : l'entrée non physique n'est jamais auto-associée.
        Assert.Empty(comparison.Suggestions);

        var plan = KoboTransferPlanner.Build([local], catalog, comparison);

        var item = Assert.Single(plan.Items, i => i.LocalBookId == 1);
        Assert.Equal(KoboTransferPlanner.KindLocalAbsent, item.Kind);
        Assert.Contains(plan.Items, i => i.Kind == KoboTransferPlanner.KindDeviceReference
                                      && i.DeviceContentId == "ref-edition-differente");
        Assert.DoesNotContain(plan.Items, i => i.Kind == KoboTransferPlanner.KindReferenceCandidate);
    }

    [Fact]
    public void ComparaisonEtPlanDetectentUnTitreProcheSansAssociationAutomatique()
    {
        var local = new Book
        {
            Id = 1, Title = "La Ferme des sapins de Noël", Author = "Laurie Gilmore",
            FilePath = Path.Combine("bibliotheque", "fichier-local-different.epub"),
        };
        var catalog = new[]
        {
            Entry("file:///mnt/onboard/Ferme.kepub.epub",
                "La Ferme des sapins de Noël: Elle déteste Noël, il va changer sa vie",
                "Laurie Gilmore", KoboCatalogItemStatus.PresentOnDevice,
                relativePath: "Ferme.kepub.epub"),
        };

        var comparison = KoboLibraryComparisonService.Compare([local], catalog);
        Assert.Empty(comparison.Matched);
        var suggestion = Assert.Single(comparison.Suggestions);
        Assert.Equal(KoboSimilarity.FuzzyScore, suggestion.Score);
        Assert.Contains("titre proche", suggestion.Reason, StringComparison.OrdinalIgnoreCase);

        var plan = KoboTransferPlanner.Build([local], catalog, comparison);
        var item = Assert.Single(plan.Items);
        Assert.Equal(KoboTransferPlanner.KindExistingCandidate, item.Kind);
        Assert.Equal("file:///mnt/onboard/Ferme.kepub.epub", item.DeviceContentId);
        Assert.DoesNotContain(plan.Items, i => i.Kind == KoboTransferPlanner.KindLocalAbsent);
    }

    [Fact]
    public void RapprochementTitreProchePrefereLePrefixeAUneSimpleInclusion()
    {
        var local = new Book
        {
            Id = 1, Title = "Le Pumpkin Spice Café", Author = "Laurie Gilmore",
            FilePath = Path.Combine("bibliotheque", "fichier-local.epub"),
        };
        var catalog = new[]
        {
            Entry("file:///mnt/onboard/boulangerie.kepub.epub",
                "La boulangerie du pain d'épices: Une cosy romance avec le Pumpkin Spice Café",
                "Laurie Gilmore", KoboCatalogItemStatus.PresentOnDevice),
            Entry("file:///mnt/onboard/pumpkin.kepub.epub",
                "Le Pumpkin Spice Café: Le livre cosy de votre hiver ! Dream Harbor #1",
                "Laurie Gilmore", KoboCatalogItemStatus.PresentOnDevice),
        };

        var comparison = KoboLibraryComparisonService.Compare([local], catalog);
        var suggestion = Assert.Single(comparison.Suggestions);
        Assert.Equal("file:///mnt/onboard/pumpkin.kepub.epub", suggestion.DeviceContentId);
        Assert.Equal(KoboSimilarity.FuzzyScore, suggestion.Score);
        Assert.Contains("préfixe", suggestion.Reason, StringComparison.OrdinalIgnoreCase);

        var plan = KoboTransferPlanner.Build([local], catalog, comparison);
        var item = Assert.Single(plan.Items, i => i.LocalBookId == 1);
        Assert.Equal(KoboTransferPlanner.KindExistingCandidate, item.Kind);
        Assert.Equal("file:///mnt/onboard/pumpkin.kepub.epub", item.DeviceContentId);
        // L'autre livre présent non associé reste listé comme présent seul.
        Assert.Contains(plan.Items, i => i.Kind == KoboTransferPlanner.KindDeviceOnly
                                      && i.DeviceContentId == "file:///mnt/onboard/boulangerie.kepub.epub");
    }
}
