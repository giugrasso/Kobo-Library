namespace KoboLibrary.Models;

/// <summary>
/// Métadonnées lues depuis le fichier OPF d'un EPUB.
/// Les champs facultatifs (série, tome, éditeur…) valent null quand absents.
/// </summary>
public sealed class EpubMetadata
{
    public string? Title { get; init; }
    public IReadOnlyList<string> Authors { get; init; } = [];
    public string? Series { get; init; }
    public string? VolumeNumber { get; init; }
    public string? Identifier { get; init; }
    public string? Isbn { get; init; }
    public string? Language { get; init; }
    public string? Publisher { get; init; }
    public string? PublishedDate { get; init; }
    public string? Description { get; init; }

    /// <summary>Octets de la couverture déclarée dans le package, null si aucune.</summary>
    public byte[]? CoverImage { get; init; }

    /// <summary>Type MIME déclaré de la couverture (ex. image/jpeg), null si absente.</summary>
    public string? CoverMimeType { get; init; }
}