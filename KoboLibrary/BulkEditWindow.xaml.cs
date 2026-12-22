using System.Windows;
using KoboLibrary.Models;
using KoboLibrary.Services;

namespace KoboLibrary;

/// <summary>
/// Édition groupée des champs cohérents entre plusieurs ouvrages sélectionnés.
/// Un champ coché et vide efface la valeur (pour l'auteur, retour au placeholder).
/// Les changements sont persistés via <see cref="BookRepository.Update"/> ; le
/// fichier EPUB source n'est jamais modifié.
/// </summary>
public partial class BulkEditWindow : Window
{
    private readonly IReadOnlyList<Book> _books;
    private readonly LibraryService _library;

    public BulkEditWindow(IReadOnlyList<Book> books, LibraryService library)
    {
        InitializeComponent();
        ArgumentNullException.ThrowIfNull(books);
        ArgumentNullException.ThrowIfNull(library);
        _books = books;
        _library = library;

        HeaderTitle.Text = books.Count == 1
            ? "Modifier le livre sélectionné"
            : $"Modifier {books.Count} livres";
        ApplyButton.Content = books.Count == 1 ? "Appliquer" : $"Appliquer aux {books.Count} livres";
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        var author = AuthorBox.Text.Trim();
        var series = SeriesBox.Text.Trim();
        var volume = VolumeBox.Text.Trim();
        var language = NullIfEmpty(LanguageBox.Text);
        var publisher = NullIfEmpty(PublisherBox.Text);
        var publishedDate = NullIfEmpty(PublishedDateBox.Text);

        // Instantané avant mutation : en cas d'échec de persistance, les objets
        // Book partagés avec la grille doivent reprendre leur état d'origine
        // (sinon des valeurs non enregistrées s'affichent et seront persistées
        // plus tard au prochain Update).
        var originals = new List<(Book Book, string Author, string Series, string Volume,
            string? Language, string? Publisher, string? PublishedDate)>();
        var persisted = new HashSet<Book>();
        try
        {
            foreach (var book in _books)
            {
                originals.Add((book, book.Author, book.Series, book.VolumeNumber,
                    book.Language, book.Publisher, book.PublishedDate));

                if (AuthorCheck.IsChecked == true)
                    book.Author = author.Length == 0 ? Book.PlaceholderAuthor : author;
                if (SeriesCheck.IsChecked == true)
                    book.Series = series;
                if (VolumeCheck.IsChecked == true)
                    book.VolumeNumber = volume;
                if (LanguageCheck.IsChecked == true)
                    book.Language = language;
                if (PublisherCheck.IsChecked == true)
                    book.Publisher = publisher;
                if (PublishedDateCheck.IsChecked == true)
                    book.PublishedDate = publishedDate;

                _library.Books.Update(book);
                persisted.Add(book);
            }
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            foreach (var o in originals)
            {
                if (persisted.Contains(o.Book))
                    continue;
                o.Book.Author = o.Author;
                o.Book.Series = o.Series;
                o.Book.VolumeNumber = o.Volume;
                o.Book.Language = o.Language;
                o.Book.Publisher = o.Publisher;
                o.Book.PublishedDate = o.PublishedDate;
            }
            MessageBox.Show(this,
                $"Impossible d'enregistrer les modifications :\n{ex.Message}",
                "Erreur d'enregistrement", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string? NullIfEmpty(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}