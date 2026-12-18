using KoboLibrary.Services.Epub;
using Xunit;
using Xunit.Abstractions;

namespace KoboLibrary.Tests;

/// <summary>
/// Test de fumée sur des EPUB réels déposés dans le dossier <c>Samples/</c>
/// à la racine du dépôt (ignoré par Git). Vérifie que EpubService arrive à
/// les lire et journalise les métadonnées extraites.
/// Passe silencieusement si le dossier ne contient aucun EPUB.
/// </summary>
public class SamplesEpubTests(ITestOutputHelper output)
{
    private readonly EpubService _service = new();

    [Fact]
    public void ReadMetadata_EpubReelsDuDossierSamples()
    {
        var samplesDirectory = FindSamplesDirectory();
        Assert.NotNull(samplesDirectory);

        var epubFiles = Directory
            .EnumerateFiles(samplesDirectory!, "*.epub", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (epubFiles.Count == 0)
        {
            output.WriteLine("Aucun EPUB dans Samples/ — test de fumée ignoré.");
            return;
        }

        var readCount = 0;
        foreach (var file in epubFiles)
        {
            var metadata = _service.ReadMetadata(file);
            var name = Path.GetRelativePath(samplesDirectory!, file);
            readCount++;

            output.WriteLine($"--- {name} ---");
            output.WriteLine($"  Titre      : {metadata.Title ?? "(absent)"}");
            output.WriteLine($"  Auteurs    : {(metadata.Authors.Count > 0 ? string.Join(", ", metadata.Authors) : "(absents)")}");
            output.WriteLine($"  Série      : {(metadata.Series is null ? "(aucune)" : metadata.VolumeNumber is null ? metadata.Series : $"{metadata.Series} #{metadata.VolumeNumber}")}");
            output.WriteLine($"  Langue     : {metadata.Language ?? "(absente)"}");
            output.WriteLine($"  Éditeur    : {metadata.Publisher ?? "(absent)"}");
            output.WriteLine($"  Identifiant: {metadata.Identifier ?? "(absent)"}");
            output.WriteLine($"  Couverture : {(metadata.CoverImage is null ? "aucune" : $"{metadata.CoverMimeType ?? "MIME inconnu"}, {metadata.CoverImage.Length} octets")}");
        }

        // Si un EPUB illisible était présent, ReadMetadata aurait levé une exception.
        Assert.Equal(epubFiles.Count, readCount);
    }

    private static string? FindSamplesDirectory()
    {
        // Remonte depuis le répertoire de test jusqu'à la racine du dépôt (présence de KoboLibrary.sln).
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "Samples");
            if (File.Exists(Path.Combine(directory.FullName, "KoboLibrary.sln")) && Directory.Exists(candidate))
                return candidate;
            directory = directory.Parent;
        }
        return null;
    }
}