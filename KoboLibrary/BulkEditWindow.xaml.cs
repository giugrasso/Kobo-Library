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

        foreach (var book in _books)
        {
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
        }

        try
        {
            foreach (var book in _books)
                _library.Books.Update(book);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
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