using System.IO;
using System.Windows;
using KoboLibrary.Converters;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;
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
    private readonly GoogleBooksProvider _googleBooks;

    // Enrichissement fournisseur en attente d'enregistrement : le badge
    // n'est activé (et persisté) que si l'utilisateur valide par « Enregistrer »
    // — un « Annuler » ne doit rien changer.
    private bool _matchApplied;
    private string? _appliedCoverPath;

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
        _googleBooks = new GoogleBooksProvider(apiKey);
        _metadataSearch = new MetadataSearchService([_googleBooks, new OpenLibraryProvider()]);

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
        NotesBox.Text = book.Notes;
        FavoriteCheckBox.IsChecked = book.IsFavorite;

        InitialsText.Text = book.Initials;
        FilePathText.Text = book.FilePath;

        var cover = CoverPathToImageConverter.TryLoad(book.HasCover ? book.CoverPath : null);
        if (cover is not null)
            CoverImage.Source = cover;
        else
            CoverImage.Visibility = Visibility.Collapsed;

        FillKoboInfo(book);
    }

    /// <summary>Renseigne la section « KOBO » : état de synchronisation,
    /// périphérique, dernière synchro, identifiant liseuse et données de
    /// lecture importées (progression, dernière lecture, temps passé,
    /// annotations). Lecture seule — aucune requête sur la base de la liseuse.</summary>
    private void FillKoboInfo(Book book)
    {
        var lines = new List<string> { $"État : {KoboSyncStates.ToFrench(book.KoboSyncState)}" };

        if (!string.IsNullOrEmpty(book.KoboDeviceLabel))
            lines.Add($"Périphérique : {book.KoboDeviceLabel}");

        if (DateTime.TryParse(book.KoboLastSync, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when))
            lines.Add($"Dernière synchronisation : {when.ToLocalTime():dd/MM/yyyy HH:mm}");

        if (!string.IsNullOrEmpty(book.KoboContentId))
            lines.Add($"Identifiant liseuse : {book.KoboContentId}");

        if (!string.IsNullOrEmpty(book.KoboContentId))
        {
            try
            {
                var repository = new KoboSyncRepository(new LibraryDatabase(_library.DatabasePath));

                var state = repository.GetReadingState(book.KoboContentId);
                if (state is not null)
                {
                    lines.Add($"Progression sur la liseuse : {state.PercentRead} %");
                    if (!string.IsNullOrEmpty(state.DateLastRead))
                        lines.Add($"Dernière lecture : {state.DateLastRead}");
                    if (state.TimeSpentReading > 0)
                        lines.Add($"Temps de lecture : {FormatDuration(state.TimeSpentReading)}");
                }

                var annotations = repository.GetAnnotations()
                    .Count(a => a.ContentId == book.KoboContentId);
                if (annotations > 0)
                    lines.Add($"Annotations importées : {annotations}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                // Base locale verrouillée/illisible : la fiche reste ouvrable.
                lines.Add($"Données Kobo indisponibles : {ex.Message}");
            }
        }

        KoboInfoText.Text = string.Join("\n", lines);
    }

    private static string FormatDuration(int totalSeconds)
    {
        var duration = TimeSpan.FromSeconds(totalSeconds);
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : $"{duration.Minutes} min";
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
        _book.Notes = NotesBox.Text.Trim();
        _book.IsFavorite = FavoriteCheckBox.IsChecked == true;

        // Badges d'enrichissement : activés seulement si des métadonnées (ou une
        // couverture) fournisseur ont été appliquées ET que l'utilisateur enregistre.
        if (_matchApplied)
        {
            _book.MetadataEnriched = true;
            if (_appliedCoverPath is not null)
                _book.CoverEnriched = true;
        }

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
    private async void SearchMetadataButton_Click(object sender, RoutedEventArgs e)
    {
        var initialQuery = !string.IsNullOrWhiteSpace(_book.Isbn)
            ? _book.Isbn!
            : $"{_book.Title} {_book.Author}".Trim();

        var window = new MetadataSearchWindow(initialQuery, _metadataSearch, _library) { Owner = this };
        if (window.ShowDialog() == true && window.SelectedMatch is MetadataMatch match)
            await ApplyMatchAsync(match, window.SelectedCoverPath);
    }

    /// <summary>Remplit les champs avec les valeurs fournies par le fournisseur.
    /// Les champs non fournis ne sont jamais effacés. La couverture (si
    /// téléchargée pour ce résultat) remplace le chemin de la couverture de
    /// l'ouvrage — l'ancien fichier reste sur le disque. Le nom de la série,
    /// quand Google annonce un identifiant de série, est récupéré dans un
    /// second appel API (best effort : en cas d'échec le champ reste vide).</summary>
    private async Task ApplyMatchAsync(MetadataMatch match, string? coverPath)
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
        if (!string.IsNullOrWhiteSpace(match.VolumeNumber))
            VolumeBox.Text = match.VolumeNumber;

        // Série : Google annonce parfois un identifiant de série sans le nom.
        // On ne récupère le titre que si la fiche n'a pas déjà de série.
        var seriesNote = "";
        if (string.IsNullOrWhiteSpace(SeriesBox.Text) && match.SeriesId is not null)
        {
            try
            {
                var seriesTitle = await _googleBooks.GetSeriesTitleAsync(match.SeriesId);
                if (!string.IsNullOrWhiteSpace(seriesTitle))
                {
                    SeriesBox.Text = seriesTitle;
                }
                else
                {
                    seriesNote = " · nom de série non annoncé par Google";
                }
            }
            catch (Exception ex)
            {
                seriesNote = $" · série non récupérée ({ex.Message})";
            }
        }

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
            seriesNote +
            " — vérifie puis enregistre (le badge « Métadonnées importées » sera actif). " +
            "Open Library et la plupart des notices Google ne renseignent ni la série " +
            "ni le tome : à saisir à la main si besoin.";

        _matchApplied = true;
        _appliedCoverPath = coverPath;
    }

    private static string? NullIfEmpty(string value)
    {
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}