using System.IO;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
using Xunit;

namespace KoboLibrary.Tests;

/// <summary>Tests du catalogue physique réel de la liseuse, du scénario
/// 6 fichiers physiques / 11 entrées SQL (références obsolètes, doublons,
/// références distantes, fichiers non indexés) et de la distinction entre
/// copie vérifiée et intégration Nickel. Bases et volumes synthétiques
/// uniquement — aucune Kobo réelle, aucune écriture dans KoboReader.sqlite.</summary>
public class KoboPhysicalCatalogTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "kobolibrary-physical-catalog-" + Guid.NewGuid().ToString("N"));

    public KoboPhysicalCatalogTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); }
            catch (IOException) { }
        }
    }

    private LibraryService CreateLibrary() => new(Path.Combine(_root, "library-" + Guid.NewGuid().ToString("N")));

    private (KoboSyncService Service, KoboSyncHistoryService History) CreateSyncService(LibraryService library)
    {
        var database = new LibraryDatabase(library.DatabasePath);
        var connections = new KoboConnectionManager();
        var inspector = new KoboDatabaseInspector(connections);
        var history = new KoboSyncHistoryService(database);
        var service = new KoboSyncService(
            new KoboDeviceDetector(),
            connections,
            inspector,
            new KoboSchemaAdapter(),
            new KoboBackupService(connections, Path.Combine(_root, "backups-" + Guid.NewGuid().ToString("N"))),
            new KoboReadingDataImporter(connections, inspector),
            new KoboSyncRepository(database),
            history,
            library);
        return (service, history);
    }

    private static string WriteDeviceBook(KoboDeviceInfo device, string relativePath, byte[] bytes)
    {
        var full = Path.Combine(KoboPlacement.DeviceRoot(device), relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllBytes(full, bytes);
        return full;
    }

    private static string DeviceContentId(KoboDeviceInfo device, string fullPath)
    {
        var relative = Path.GetRelativePath(KoboPlacement.DeviceRoot(device), fullPath)
            .Replace('\\', '/');
        return KoboCatalogClassifier.OnboardPrefix + relative;
    }

    private static Book AddLocalBook(
        LibraryService library, string fileName, string title, string author, byte[] bytes, string? isbn = null)
    {
        var path = Path.Combine(library.LibraryRoot, fileName);
        File.WriteAllBytes(path, bytes);
        return library.Books.Add(new Book
        {
            Title = title,
            Author = author,
            Isbn = isbn,
            FilePath = path,
        });
    }

    [Fact]
    public void IdentiteBinaireAssocieLeLivreEtRemplaceUnLienObsolete()
    {
        // Scénario réel du 22/12/2026 : les EPUB copiés par KoboLibrary sur la
        // liseuse ont changé de chemin/ContentID et la colonne ISBN contient un
        // UUID. Le fichier étant identique octet pour octet, l'association est
        // certaine et l'ancien lien obsolète (absent de la liseuse) est remplacé.
        using var builder = new KoboDatabaseBuilder();
        var bytes = EpubBuilder.BuildBook("Titre sur la liseuse", "uid-identite-binaire");
        var deviceFile = Path.Combine(builder.DeviceDirectory, "KoboLibrary", "Auteur", "Titre", "Titre.epub");
        Directory.CreateDirectory(Path.GetDirectoryName(deviceFile)!);
        File.WriteAllBytes(deviceFile, bytes);
        const string contentId = "file:///mnt/onboard/KoboLibrary/Auteur/Titre/Titre.epub";
        builder.AddBook(contentId, "Titre sur la liseuse", "Auteur",
            isbn: "urn:uuid:d534317a-9a78-4cc8-8fd5-824a806b06a4",
            percentRead: 42, readStatus: 1, dateLastRead: "2026-12-22T10:00:00Z",
            createLocalFile: false);
        var device = builder.Build();

        var library = CreateLibrary();
        var localPath = Path.Combine(library.LibraryRoot, "Titre local.epub");
        File.WriteAllBytes(localPath, bytes);
        var added = library.Books.Add(new Book
        {
            Title = "Titre local différent",
            Author = "Auteur local",
            Isbn = "9782290353431",
            FilePath = localPath,
            KoboContentId = "file:///mnt/onboard/Ancien/emplacement-disparu.kepub.epub",
        });
        var (service, _) = CreateSyncService(library);

        var result = service.RunReadOnlySync(device);

        Assert.True(result.Success, result.Message);
        var link = Assert.Single(result.Import!.AutoLinks);
        Assert.Equal(added.Id, link.Key);
        Assert.Equal(contentId, link.Value);
        var book = Assert.Single(library.Books.GetAll());
        Assert.Equal(contentId, book.KoboContentId); // lien obsolète remplacé
        var state = new KoboSyncRepository(new LibraryDatabase(library.DatabasePath))
            .GetReadingState(contentId);
        Assert.NotNull(state);
        Assert.Equal(42, state!.PercentRead);
    }

    [Fact]
    public void SixFichiersPhysiquesEtOnzeEntreesSql_ComptagePhysiqueIssuDuSystemeDeFichiers()
    {
        using var builder = new KoboDatabaseBuilder();
        var physicalTitles = new[]
        {
            ("Livre Physique 1", "Auteur Un"),
            ("Livre Physique 2", "Auteur Deux"),
            ("Livre Physique 3", "Auteur Trois"),
            ("Livre Physique 4", "Auteur Quatre"),
            ("Livre Physique 5", "Auteur Cinq"),
            ("Livre Physique 6", "Auteur Six"),
        };

        // 11 entrées ContentType=6 : 6 orphelines (ancien chemin, fichier absent)
        // portant les métadonnées des 6 livres physiques, 2 orphelines
        // supplémentaires pointant vers le même chemin encodé différemment
        // (doublons de chemin), 3 références distantes UUID non téléchargées.
        foreach (var (title, author) in physicalTitles)
        {
            builder.AddBook(
                $"file:///mnt/onboard/Ancien Stock/{title}.kepub.epub",
                title, author, isDownloaded: true, createLocalFile: false);
        }
        builder.AddBook(
            "file:///mnt/onboard/Ancien Stock/Doublon%20A.kepub.epub",
            "Doublon A", "Auteur Doublon", isDownloaded: true, createLocalFile: false);
        builder.AddBook(
            "file:///mnt/onboard/Ancien Stock/Doublon A.kepub.epub",
            "Doublon A bis", "Auteur Doublon", isDownloaded: true, createLocalFile: false);
        for (var i = 1; i <= 3; i++)
        {
            builder.AddBook(
                Guid.NewGuid().ToString(), $"Livre distant {i}", "Auteur Distant", isDownloaded: false);
        }

        var device = builder.Build();
        var physicalBytes = new List<byte[]>();
        foreach (var (title, _) in physicalTitles)
        {
            var bytes = EpubBuilder.BuildBook(title, "uid-phys-" + title);
            physicalBytes.Add(bytes);
            WriteDeviceBook(device,
                Path.Combine("KoboLibrary", "Stock", title, title + ".epub"), bytes);
        }
        // Fichier système .kobo/eLabel : ne doit JAMAIS être compté.
        WriteDeviceBook(device, Path.Combine(".kobo", "eLabel", "P365-fr_FR.epub"),
            EpubBuilder.BuildBook("Fichier systeme", "uid-systeme"));

        var dbShaBefore = LibraryService.ComputeSha256(device.DatabasePath);
        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);

        // Le comptage physique vient du système de fichiers : 6 fichiers réels,
        // jamais les 11 entrées SQL ni les 17 entrées base+physique.
        Assert.Equal(11, catalog.KoboDatabaseBooks.Count);
        Assert.Equal(6, catalog.PhysicalBooks.Count);
        Assert.Equal(6, catalog.PhysicalCount);
        Assert.Equal(6, catalog.PresentCount);
        Assert.Equal(0, catalog.MatchedCount);
        Assert.Empty(catalog.MatchedBooks);
        Assert.Equal(8, catalog.OrphanedCount);
        Assert.Equal(3, catalog.RemoteCount);
        Assert.Equal(6, catalog.UnindexedCount);
        Assert.Equal(6, catalog.UnindexedFiles.Count);
        Assert.Equal(11, catalog.OrphanedCount + catalog.RemoteCount);
        Assert.DoesNotContain(catalog.PhysicalBooks,
            p => p.RelativePath.StartsWith(".kobo", StringComparison.OrdinalIgnoreCase));

        for (var i = 0; i < physicalTitles.Length; i++)
        {
            var physical = catalog.PhysicalBooks.Single(p => p.FileName == physicalTitles[i].Item1 + ".epub");
            Assert.True(File.Exists(physical.FullPath));
            Assert.True(physical.Readable);
            Assert.Equal(physicalBytes[i].Length, physical.SizeBytes);
            Assert.Equal(LibraryService.ComputeSha256(physical.FullPath), physical.BinarySha256);
            Assert.NotNull(physical.Fingerprint);
            Assert.Equal(".epub", physical.Extension);
        }

        var report = KoboCatalogDiagnostic.BuildReport(device, catalog);
        Assert.Contains("Fichiers physiques réels (hors .kobo) : 6", report);
        Assert.Contains("Entrées ContentType=6 dans la base : 11", report);
        Assert.Contains("entrées orphelines (chemin sans fichier physique) : 8", report);
        Assert.Contains("références distantes/sans chemin (UUID) : 3", report);
        Assert.Contains("fichiers physiques non indexés dans la base : 6", report);
        Assert.Contains("NON INDEXÉ", report, StringComparison.OrdinalIgnoreCase);
        foreach (var physical in catalog.PhysicalBooks)
        {
            Assert.Contains(physical.FullPath, report);
            Assert.Contains(physical.BinarySha256, report);
        }

        // Lecture seule : la base synthétique n'a pas été modifiée.
        Assert.Equal(dbShaBefore, LibraryService.ComputeSha256(device.DatabasePath));

        // Simulation de la reconnaissance Nickel après reconnexion : les six
        // fichiers physiques reçoivent leur entrée ContentType=6. Les compteurs
        // restent cohérents et les 11 entrées SQL d'origine ne comptent jamais
        // comme livres physiques.
        foreach (var physical in catalog.PhysicalBooks)
        {
            var title = Path.GetFileNameWithoutExtension(physical.FileName);
            builder.AddBook(DeviceContentId(device, physical.FullPath), title, "Auteur Indexe",
                isDownloaded: true, createLocalFile: false);
        }

        var reindexed = new KoboCatalogService(connections).ReadCatalog(device, schema);
        Assert.Equal(6, reindexed.PhysicalCount);
        Assert.Equal(6, reindexed.PresentCount);
        Assert.Equal(6, reindexed.MatchedCount);
        Assert.Equal(0, reindexed.UnindexedCount);
        Assert.Equal(8, reindexed.OrphanedCount);
        Assert.Equal(3, reindexed.RemoteCount);
        Assert.Equal(17, reindexed.KoboDatabaseBooks.Count);
        Assert.Equal(6, reindexed.MatchedBooks.Select(m => m.PhysicalBook.FullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void DoublonsBaseVersMemeFichier_NeComptentPasDeuxFoisPhysiquement()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        var bytes = EpubBuilder.BuildBook("Livre unique", "uid-unique");
        var full = WriteDeviceBook(device,
            Path.Combine("KoboLibrary", "Auteur", "Livre unique", "Livre unique.epub"), bytes);
        var contentId = DeviceContentId(device, full);
        var encodedContentId = KoboCatalogClassifier.OnboardPrefix +
                               Uri.EscapeDataString(contentId[KoboCatalogClassifier.OnboardPrefix.Length..])
                                   .Replace("%2F", "/");

        builder.AddBook(contentId, "Livre unique", "Auteur", isDownloaded: true, createLocalFile: false);
        builder.AddBook(encodedContentId, "Livre unique (doublon)", "Auteur",
            isDownloaded: true, createLocalFile: false);

        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);

        Assert.Equal(2, catalog.KoboDatabaseBooks.Count);
        Assert.Equal(1, catalog.PhysicalCount);
        Assert.Equal(1, catalog.PresentCount);
        Assert.Equal(2, catalog.MatchedBooks.Count); // deux entrées de base...
        Assert.Equal(0, catalog.UnindexedCount);     // ...un seul fichier physique
        Assert.Equal(0, catalog.OrphanedCount);
        Assert.Equal(0, catalog.RemoteCount);

        var report = KoboCatalogDiagnostic.BuildReport(device, catalog);
        Assert.Contains("1 doublon(s) de base", report);
        Assert.Contains("DOUBLON BASE", report);

        // Le rapprochement par empreinte ne devient pas ambigu à cause du
        // doublon de base : un seul fichier physique = un seul candidat.
        var library = CreateLibrary();
        var local = AddLocalBook(library, "local-unique.epub", "Livre unique", "Auteur", bytes);
        var plan = KoboPlacement.Build([local], catalog, device);
        var entry = Assert.Single(plan.Entries);
        Assert.Equal(KoboPlacementKind.AlreadyPresentBinary, entry.Kind);
        Assert.Equal(0, plan.AmbiguousCount);
    }

    [Fact]
    public void ScenarioSixPhysiquesOnzeEntreesSql_SynchronisationSansBlocageNiDoublon()
    {
        using var builder = new KoboDatabaseBuilder();
        var defs = new (string Title, string Author, string? Isbn)[]
        {
            ("Livre Physique 1", "Auteur Un", null),
            ("Livre Physique 2", "Auteur Deux", null),
            ("Livre Physique 3", "Auteur Trois", null),
            ("Livre Physique 4", "Auteur Quatre", null),
            ("Livre Physique 5", "Auteur Cinq", null),
            ("Livre Physique 6", "Auteur Six", null),
            ("Livre Orphelin Sept", "Auteur Sept", null),
            ("Livre Orphelin Huit", "Auteur Huit", null),
            ("Livre Distant Neuf", "Auteur Neuf", "9782290353417"),
            ("Livre Distant Dix", "Auteur Dix", "9782290353424"),
            ("Livre Distant Onze", "Auteur Onze", "9782290353431"),
        };

        // 11 entrées SQL sans fichier physique : 8 orphelines (dont les 6
        // premières partagent les métadonnées des livres physiques) + 3
        // références distantes UUID.
        for (var i = 0; i < 8; i++)
        {
            var (title, author, isbn) = defs[i];
            builder.AddBook(
                $"file:///mnt/onboard/Ancien/{title.Replace(' ', '-')}.kepub.epub",
                title, author, isbn: isbn ?? "", isDownloaded: true, createLocalFile: false);
        }
        for (var i = 8; i < 11; i++)
        {
            var (title, author, isbn) = defs[i];
            builder.AddBook(Guid.NewGuid().ToString(), title, author,
                isbn: isbn ?? "", isDownloaded: false);
        }

        var device = builder.Build();
        var library = CreateLibrary();
        var localBooks = new List<Book>();
        var bytesByTitle = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        for (var i = 0; i < defs.Length; i++)
        {
            var (title, author, isbn) = defs[i];
            var bytes = EpubFingerprintTests.BuildEpub(title: title, chapterText: "Contenu unique " + title);
            bytesByTitle[title] = bytes;
            localBooks.Add(AddLocalBook(library, $"local-{i + 1:00}.epub", title, author, bytes, isbn));
        }

        // Les six fichiers physiques sont présents sur la liseuse, mais NON
        // indexés dans la base (chemin différent de la cible de copie).
        for (var i = 0; i < 6; i++)
        {
            var title = defs[i].Title;
            WriteDeviceBook(device, Path.Combine("KoboLibrary", "Stock", title, title + ".epub"),
                bytesByTitle[title]);
        }

        var dbShaBefore = LibraryService.ComputeSha256(device.DatabasePath);
        var (service, history) = CreateSyncService(library);
        var diagnostic = service.RunReadOnlySync(device);

        Assert.True(diagnostic.Success, diagnostic.Message);
        var catalog = diagnostic.Catalog!;
        Assert.Equal(11, catalog.KoboDatabaseBooks.Count);
        Assert.Equal(6, catalog.PhysicalCount);
        Assert.Equal(6, catalog.PresentCount);
        Assert.Equal(0, catalog.MatchedCount);
        Assert.Equal(8, catalog.OrphanedCount);
        Assert.Equal(3, catalog.RemoteCount);
        Assert.Equal(6, catalog.UnindexedCount);
        Assert.Equal(dbShaBefore, LibraryService.ComputeSha256(device.DatabasePath));

        var plan = service.BuildSyncPlan(localBooks, catalog, device);

        // Les 6 livres déjà physiquement présents sont reconnus par empreinte
        // binaire ; les 5 autres restent de vrais « Nouveaux » malgré les
        // entrées SQL orphelines/distantes qui portent leurs métadonnées.
        Assert.Equal(6, plan.AlreadyPresentBinaryCount);
        Assert.Equal(5, plan.NewCount);
        Assert.Equal(0, plan.ProbableMatchCount);
        Assert.Equal(0, plan.AmbiguousCount);
        Assert.Equal(0, plan.ConflictCount);
        Assert.Equal(0, plan.ImpossibleCount);
        Assert.Equal(5, plan.ExecutableCount);
        foreach (var entry in plan.Entries.Where(e => e.Book.Id <= localBooks[5].Id))
            Assert.Equal(KoboPlacementKind.AlreadyPresentBinary, entry.Kind);
        foreach (var entry in plan.Entries.Where(e => e.Book.Id >= localBooks[6].Id))
        {
            Assert.Equal(KoboPlacementKind.NewToSend, entry.Kind);
            Assert.True(entry.Executable);
        }

        var sync = service.SynchronizeBooks(plan, device);
        Assert.Equal(5, sync.CopiedCount);
        Assert.Equal(0, sync.FailedCount);
        Assert.Equal(5, sync.Items.Count);
        Assert.All(sync.Items, item =>
        {
            Assert.True(item.Success);
            Assert.True(item.CopiedToDevice);
            Assert.Equal(KoboPlacementKind.NewToSend, item.Kind);
            Assert.False(item.NickelIntegrationObserved);
            Assert.Contains("Copié sur la liseuse", item.OutcomeLabel, StringComparison.Ordinal);
            Assert.Contains("intégration Nickel non encore constatée", item.OutcomeLabel,
                StringComparison.OrdinalIgnoreCase);
            Assert.Contains("vérifié", item.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("non encore constatée", item.Message, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(item.DestinationPath);
            Assert.True(File.Exists(item.DestinationPath));
            Assert.Equal(bytesByTitle[item.Book.Title].Length, item.SizeBytes);
            Assert.Equal(LibraryService.ComputeSha256(item.Book.FilePath), item.Sha256);
            Assert.Equal(item.Sha256, LibraryService.ComputeSha256(item.DestinationPath!));
        });
        Assert.Equal(5, sync.Items.Select(i => i.DestinationPath).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(5, sync.Items.Select(i => i.Book.Id).Distinct().Count());
        Assert.DoesNotContain(
            Directory.EnumerateFiles(KoboPlacement.DeviceRoot(device), "*", SearchOption.AllDirectories),
            p => p.Contains(".part-", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(dbShaBefore, LibraryService.ComputeSha256(device.DatabasePath));

        // Relecture indépendante après « reconnexion » : 6 + 5 fichiers
        // physiques réels, tous non indexés dans la base, aucun doublon.
        var after = service.RunReadOnlySync(device);
        Assert.True(after.Success, after.Message);
        var catalogAfter = after.Catalog!;
        Assert.Equal(11, catalogAfter.PhysicalCount);
        Assert.Equal(11, catalogAfter.PresentCount);
        Assert.Equal(0, catalogAfter.MatchedCount);
        Assert.Equal(11, catalogAfter.UnindexedCount);
        Assert.Equal(8, catalogAfter.OrphanedCount);
        Assert.Equal(3, catalogAfter.RemoteCount);
        Assert.Equal(11, catalogAfter.KoboDatabaseBooks.Count);

        var replanned = service.BuildSyncPlan(localBooks, catalogAfter, device);
        Assert.Equal(11, replanned.AlreadyPresentBinaryCount);
        Assert.Equal(0, replanned.NewCount);
        Assert.Equal(0, replanned.AmbiguousCount);
        var second = service.SynchronizeBooks(replanned, device);
        Assert.Equal(0, second.CopiedCount);
        Assert.Equal(0, second.FailedCount);
        Assert.Empty(second.Items);
        Assert.Equal(dbShaBefore, LibraryService.ComputeSha256(device.DatabasePath));

        // Journal local : copie vérifiée mais intégration Nickel non constatée.
        var sendEntry = history.GetRecent(30)
            .First(e => e.Mode == "envoi-fichiers" && e.Details.Contains("5 copié(s)"));
        Assert.Equal("success", sendEntry.Status);
        Assert.Contains("intégration Nickel non encore constatée", sendEntry.Details,
            StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Aucune écriture dans KoboReader.sqlite", sendEntry.Details);
        Assert.Contains("Copié : « Livre Orphelin Sept »", sendEntry.Details);
    }

    [Fact]
    public void MetadonneesFortesProbablesEtAmbigusMultiples_NeBloquentPasUnNouveau()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        var library = CreateLibrary();

        // A) ISBN identique + auteur compatible, contenu différent → probable.
        var physicalA = WriteDeviceBook(device, Path.Combine("Ancien", "A.epub"),
            EpubFingerprintTests.BuildEpub(title: "Contenu A", chapterText: "Autre texte A"));
        builder.AddBook(DeviceContentId(device, physicalA), "Livre ISBN", "Auteur Un",
            isbn: "9782290353431", isDownloaded: true, createLocalFile: false);
        var localA = AddLocalBook(library, "local-a.epub", "Livre ISBN", "Auteur Un",
            EpubFingerprintTests.BuildEpub(title: "Local A", chapterText: "Mon texte A"),
            isbn: "978-2-290-35343-1");

        // B) Deux candidats crédibles de même niveau → ambigu.
        var physicalB1 = WriteDeviceBook(device, Path.Combine("Ancien", "B1.epub"),
            EpubFingerprintTests.BuildEpub(title: "Contenu B1", chapterText: "Autre texte B1"));
        var physicalB2 = WriteDeviceBook(device, Path.Combine("Ancien", "B2.epub"),
            EpubFingerprintTests.BuildEpub(title: "Contenu B2", chapterText: "Autre texte B2"));
        builder.AddBook(DeviceContentId(device, physicalB1), "Titre Ambigu", "Auteur Deux",
            isDownloaded: true, createLocalFile: false);
        builder.AddBook(DeviceContentId(device, physicalB2), "Titre Ambigu", "Auteur Deux",
            isDownloaded: true, createLocalFile: false);
        var localB = AddLocalBook(library, "local-b.epub", "Titre Ambigu", "Auteur Deux",
            EpubFingerprintTests.BuildEpub(title: "Local B", chapterText: "Mon texte B"));

        // D) Titre normalisé + auteur compatible uniques → probable.
        var physicalD = WriteDeviceBook(device, Path.Combine("Ancien", "D.epub"),
            EpubFingerprintTests.BuildEpub(title: "Contenu D", chapterText: "Autre texte D"));
        builder.AddBook(DeviceContentId(device, physicalD), "Titre Normalise Edition", "Auteur Trois",
            isDownloaded: true, createLocalFile: false);
        var localD = AddLocalBook(library, "local-d.epub", "Titre Normalisé Édition", "Auteur Trois",
            EpubFingerprintTests.BuildEpub(title: "Local D", chapterText: "Mon texte D"));

        // C) Aucun candidat crédible → nouveau.
        var localC = AddLocalBook(library, "local-c.epub", "Livre Vraiment Nouveau", "Auteur Neuf",
            EpubFingerprintTests.BuildEpub(title: "Local C", chapterText: "Mon texte C"));

        var connections = new KoboConnectionManager();
        var schema = new KoboDatabaseInspector(connections).Inspect(device);
        var catalog = new KoboCatalogService(connections).ReadCatalog(device, schema);
        Assert.Equal(4, catalog.PhysicalCount);
        Assert.Equal(4, catalog.MatchedCount);
        Assert.Equal(0, catalog.UnindexedCount);

        var plan = KoboPlacement.Build([localA, localB, localC, localD], catalog, device);

        var entryA = plan.Entries.Single(e => e.Book.Id == localA.Id);
        Assert.Equal(KoboPlacementKind.ProbableMatch, entryA.Kind);
        Assert.False(entryA.Executable);
        Assert.Contains(entryA.Details, d => d.Contains("ISBN identique", StringComparison.OrdinalIgnoreCase));

        var entryB = plan.Entries.Single(e => e.Book.Id == localB.Id);
        Assert.Equal(KoboPlacementKind.Ambiguous, entryB.Kind);
        Assert.False(entryB.Executable);
        Assert.Contains(entryB.Details, d => d.Contains("2 candidats crédibles", StringComparison.OrdinalIgnoreCase));

        var entryD = plan.Entries.Single(e => e.Book.Id == localD.Id);
        Assert.Equal(KoboPlacementKind.ProbableMatch, entryD.Kind);
        Assert.False(entryD.Executable);
        Assert.Contains(entryD.Details, d => d.Contains("titre normalisé", StringComparison.OrdinalIgnoreCase));

        var entryC = plan.Entries.Single(e => e.Book.Id == localC.Id);
        Assert.Equal(KoboPlacementKind.NewToSend, entryC.Kind);
        Assert.True(entryC.Executable);
        Assert.Equal(1, plan.NewCount);
        Assert.Equal(2, plan.ProbableMatchCount);
        Assert.Equal(1, plan.AmbiguousCount);
        Assert.Equal(0, plan.ConflictCount);
        Assert.Equal(1, plan.ExecutableCount);

        // Un ambigu et deux probables ne bloquent pas l'envoi du nouveau ;
        // aucune correspondance probable n'est assimilée à une présence
        // physique ni copiée.
        var sync = new KoboFileSyncService(new KoboConnectionManager()).Synchronize(plan, device);
        Assert.Equal(1, sync.CopiedCount);
        Assert.Equal(0, sync.FailedCount);
        Assert.Equal(localC.Id, sync.Items.Single().Book.Id);
        Assert.True(File.Exists(Path.Combine(KoboPlacement.DeviceRoot(device), entryC.TargetRelativePath)));
        Assert.False(File.Exists(Path.Combine(KoboPlacement.DeviceRoot(device), entryA.TargetRelativePath)));
        Assert.False(File.Exists(Path.Combine(KoboPlacement.DeviceRoot(device), entryB.TargetRelativePath)));
        Assert.False(File.Exists(Path.Combine(KoboPlacement.DeviceRoot(device), entryD.TargetRelativePath)));

        var after = new KoboCatalogService(connections).ReadCatalog(device, schema);
        Assert.Equal(5, after.PhysicalCount); // 4 fichiers existants + le nouveau copié
        Assert.Equal(4, after.MatchedCount);
        Assert.Equal(1, after.UnindexedCount);
    }

    [Fact]
    public void CopieVerifiee_ResteNonIndexeeJusquAReconnaissanceNickel()
    {
        using var builder = new KoboDatabaseBuilder();
        var device = builder.Build();
        var library = CreateLibrary();
        var bytes = EpubBuilder.BuildBook("Livre copie verifiee", "uid-copie");
        var local = AddLocalBook(library, "livre-copie.epub", "Livre copie verifiee", "Auteur Copie", bytes);
        var (service, history) = CreateSyncService(library);

        var initial = service.RunReadOnlySync(device);
        Assert.True(initial.Success, initial.Message);
        Assert.Equal(0, initial.Catalog!.PhysicalCount);

        var plan = service.BuildSyncPlan([local], initial.Catalog, device);
        Assert.Equal(1, plan.NewCount);
        var result = service.SynchronizeBooks(plan, device);
        var item = Assert.Single(result.Items);

        Assert.Equal(1, result.CopiedCount);
        Assert.True(item.CopiedToDevice);
        Assert.False(item.NickelIntegrationObserved);
        Assert.Contains("Copié sur la liseuse", item.OutcomeLabel);
        Assert.Contains("intégration Nickel non encore constatée", item.OutcomeLabel,
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(LibraryService.ComputeSha256(local.FilePath), item.Sha256);
        Assert.Equal(bytes.Length, item.SizeBytes);
        Assert.NotNull(item.DestinationPath);
        Assert.True(File.Exists(item.DestinationPath));

        // Après copie (avant tout scan Nickel), le fichier est physiquement
        // présent mais NON reconnu/indexé : aucune assimilation à Nickel.
        var afterCopy = service.RunReadOnlySync(device);
        Assert.True(afterCopy.Success, afterCopy.Message);
        Assert.Equal(1, afterCopy.Catalog!.PhysicalCount);
        Assert.Equal(0, afterCopy.Catalog.MatchedCount);
        Assert.Equal(1, afterCopy.Catalog.UnindexedCount);
        var reportAfterCopy = KoboCatalogDiagnostic.BuildReport(device, afterCopy.Catalog);
        Assert.Contains("fichiers physiques non indexés dans la base : 1", reportAfterCopy);
        Assert.Contains("NON INDEXÉ", reportAfterCopy, StringComparison.OrdinalIgnoreCase);

        // Reconnaissance Nickel simulée : l'entrée ContentType=6 correspond au
        // fichier copié → fichier indexé/matche, toujours 1 seul livre physique.
        builder.AddBook(
            DeviceContentId(device, item.DestinationPath!), local.Title, local.Author,
            isDownloaded: true, createLocalFile: false);
        var afterNickel = service.RunReadOnlySync(device);
        Assert.True(afterNickel.Success, afterNickel.Message);
        Assert.Equal(1, afterNickel.Catalog!.PhysicalCount);
        Assert.Equal(1, afterNickel.Catalog.MatchedCount);
        Assert.Equal(0, afterNickel.Catalog.UnindexedCount);
        var matched = Assert.Single(afterNickel.Catalog.MatchedBooks);
        Assert.Equal(DeviceContentId(device, item.DestinationPath!), matched.DatabaseBook.ContentId);

        var replanned = service.BuildSyncPlan([local], afterNickel.Catalog, device);
        Assert.Equal(0, replanned.NewCount);
        Assert.Equal(1, replanned.AlreadyPresentBinaryCount);
        Assert.Contains(history.GetRecent(30), e => e.Mode == "envoi-fichiers");
    }
}
