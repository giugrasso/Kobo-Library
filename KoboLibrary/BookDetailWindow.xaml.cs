using System.Windows;
using KoboLibrary.Converters;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Metadata;

namespace KoboLibrary;

/// <summary>
/// Fiche ouvrage : consultation et correction des métadonnées.
/// Les corrections sont persistées dans SQLite ; le fichier EPUB d'origine
/// n'est jamais modifié (l'écriture dans une copie aura lieu à l'export/transfert).
/// </summary>
public partial class BookDetailWindow : Window
{
    private readonly Book _book;
    private readonly LibraryService _library;
    private readonly MetadataSearchService _metadataSearch;

    public BookDetailWindow(Book book, LibraryService library)
    {
        InitializeComponent();
        _book = book;
        _library = library;

        // Clé Google Books : la base (fenêtre Paramètres) prime sur la variable
        // d'environnement ; sans clé, le fournisseur répond 429 (quota anonyme).
        var apiKey = GoogleBooksProvider.ResolveApiKey(
            _library.Settings.Get(SettingsRepository.GoogleBooksApiKey),
            Environment.GetEnvironmentVariable(GoogleBooksProvider.ApiKeyEnvironmentVariable));
        _metadataSearch = new MetadataSearchService([new GoogleBooksProvider(apiKey), new OpenLibraryProvider()]);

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
            _library.Books.Update(_book);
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

    /// <summary>Ouvre la recherche chez les fournisseurs ; le résultat sélectionné
    /// remplit les champs et, le cas échéant, la couverture téléchargée est
    /// appliquée à l'ouvrage (l'utilisateur valide ensuite avec « Enregistrer »).
    /// Règle projet : seul le titre/ISBN est envoyé, jamais le fichier EPUB.</summary>
    private void SearchMetadataButton_Click(object sender, RoutedEventArgs e)
    {
        var initialQuery = !string.IsNullOrWhiteSpace(_book.Isbn)
            ? _book.Isbn!
            : $"{_book.Title} {_book.Author}".Trim();

        var window = new MetadataSearchWindow(initialQuery, _metadataSearch, _library) { Owner = this };
        if (window.ShowDialog() == true && window.SelectedMatch is MetadataMatch match)
            ApplyMatch(match, window.SelectedCoverPath);
    }

    /// <summary>Remplit les champs avec les valeurs fournies par le fournisseur.
    /// Les champs non fournis (série, tome…) ne sont jamais effacés. La
    /// couverture (si téléchargée pour ce résultat) remplace le chemin de la
    /// couverture de l'ouvrage — l'ancien fichier reste sur le disque.</summary>
    private void ApplyMatch(MetadataMatch match, string? coverPath)
    {
        if (!string.IsNullOrWhiteSpace(match.Title))
            TitleBox.Text = match.Title;
        if (match.Authors.Count > 0)
            AuthorBox.Text = match.AuthorsLabel;
        if (!string.IsNullOrWhiteSpace(match.Publisher))
            PublisherBox.Text = match.Publisher;
        if (!string.IsNullOrWhiteSpace(match.PublishedDate))
            PublishedDateBox.Text = match.PublishedDate;
        if (!string.IsNullOrWhiteSpace(match.Description))
            DescriptionBox.Text = match.Description;
        if (!string.IsNullOrWhiteSpace(match.Language))
            LanguageBox.Text = match.Language;
        if (!string.IsNullOrWhiteSpace(match.Isbn))
            IsbnBox.Text = match.Isbn;

        if (coverPath is not null)
        {
            _book.CoverPath = coverPath;
            var cover = CoverPathToImageConverter.TryLoad(coverPath);
            if (cover is not null)
            {
                CoverImage.Source = cover;
                CoverImage.Visibility = Visibility.Visible;
            }
        }

        MetadataStatusText.Text = $"Métadonnées « {match.Provider} » appliquées" +
            (coverPath is not null ? " · couverture mise à jour" : "") +
            " — vérifie puis enregistre.";
    }

    private static string? NullIfEmpty(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}