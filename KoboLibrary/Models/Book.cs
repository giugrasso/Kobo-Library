namespace KoboLibrary.Models;

public sealed class Book
{
    public string Title { get; set; } = "Titre inconnu";
    public string Author { get; set; } = "Auteur inconnu";
    public string Series { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string CoverPath { get; set; } = "";
    public string Initials => string.Join("", Author.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .Take(2).Select(p => char.ToUpperInvariant(p[0])));
}
