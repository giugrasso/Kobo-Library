using System.Windows;
using KoboLibrary.Converters;
using KoboLibrary.Data;
using KoboLibrary.Models;

namespace KoboLibrary;

/// <summary>
/// Fiche ouvrage : consultation et correction des métadonnées.
/// Les corrections sont persistées dans SQLite ; le fichier EPUB d'origine
/// n'est jamais modifié (l'écriture dans une copie aura lieu à l'export/transfert).
/// </summary>
public partial class BookDetailWindow : Window
{
    private readonly Book _book;
    private readonly BookRepository _repository;

    public BookDetailWindow(Book book, BookRepository repository)
    {
        InitializeComponent();
        _book = book;
        _repository = repository;

        Title = $"Fiche ouvrage — {book.Title}";
        HeaderTitle.Text = "Fiche ouvrage";

        TitleBox.Text = book.Title;
        AuthorBox.Text = book.Author;
        SeriesBox.Text = book.Series;
        VolumeBox.Text = book.VolumeNumber;
        IsbnBox.Text = book.Isbn ?? "";
        LanguageBox.Text = book.Language ?? "";
        PublisherBox.Text = book.Publisher ?? "";
        PublishedDateBox.Text = book.PublishedDate ?? "";
        DescriptionBox.Text = book.Description ?? "";

        InitialsText.Text = book.Initials;
        FilePathText.Text = book.FilePath;

        var cover = CoverPathToImageConverter.TryLoad(book.HasCover ? book.CoverPath : null);
        if (cover is not null)
            CoverImage.Source = cover;
        else
            CoverImage.Visibility = Visibility.Collapsed;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var title = TitleBox.Text.Trim();
        if (title.Length == 0)
        {
            MessageBox.Show(this,
                "Le titre est obligatoire pour enregistrer la fiche.",
                "Champ manquant", MessageBoxButton.OK, MessageBoxImage.Warning);
            TitleBox.Focus();
            TitleBox.SelectAll();
            return;
        }

        _book.Title = title;
        _book.Author = AuthorBox.Text.Trim();
        _book.Series = SeriesBox.Text.Trim();
        _book.VolumeNumber = VolumeBox.Text.Trim();
        _book.Isbn = NullIfEmpty(IsbnBox.Text);
        _book.Language = NullIfEmpty(LanguageBox.Text);
        _book.Publisher = NullIfEmpty(PublisherBox.Text);
        _book.PublishedDate = NullIfEmpty(PublishedDateBox.Text);
        _book.Description = NullIfEmpty(DescriptionBox.Text);

        try
        {
            _repository.Update(_book);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Impossible d'enregistrer la fiche :\n{ex.Message}",
                "Erreur d'enregistrement", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string? NullIfEmpty(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}