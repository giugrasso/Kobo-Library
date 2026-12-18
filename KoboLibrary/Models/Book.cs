namespace KoboLibrary.Models;

public sealed class Book
{
    /// <summary>Identifiant SQLite (0 tant que le livre n'est pas persisté).</summary>
    public long Id { get; set; }

    public string Title { get; set; } = "Titre inconnu";
    public string Author { get; set; } = "Auteur inconnu";
    public string Series { get; set; } = "";
    public string VolumeNumber { get; set; } = "";
    public string? Isbn { get; set; }
    public string? Identifier { get; set; }
    public string? Language { get; set; }
    public string? Publisher { get; set; }
    public string? PublishedDate { get; set; }
    public string? Description { get; set; }
    public string FilePath { get; set; } = "";
    public string CoverPath { get; set; } = "";

    /// <summary>Empreinte SHA-256 (hexadécimal) du fichier EPUB : détecte les
    /// ré-importations du même contenu. Null pour les livres importés avant la
    /// migration v4 (remplie paresseusement au prochain import).</summary>
    public string? ContentHash { get; set; }

    public DateTime DateAdded { get; set; }

    public string Initials => string.Join("", Author.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(p => char.ToUpperInvariant(p[0])));

    public bool HasCover => !string.IsNullOrEmpty(CoverPath);

    /// <summary>Série avec numéro de tome s'il est connu (ex. « Foundation #2 »).</summary>
    public string SeriesLabel =>
        string.IsNullOrEmpty(Series)
            ? ""
            : string.IsNullOrEmpty(VolumeNumber) ? Series : $"{Series} #{VolumeNumber}";
}