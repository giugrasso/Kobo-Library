using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Epub;

namespace KoboLibrary;

public partial class MainWindow : Window
{
    private readonly LibraryService _library = new();
    private readonly EpubService _epub = new();
    private readonly ObservableCollection<Book> _books = new();

    // Style des boutons de navigation « ORGANISATION » de la sidebar.
    private static readonly Brush NavActiveBackground =
        (Brush)new BrushConverter().ConvertFromString("#20384A")!;
    private static readonly Brush NavActiveForeground =
        (Brush)new BrushConverter().ConvertFromString("#8FD2FA")!;

    public MainWindow()
    {
        InitializeComponent();
        LibraryPathText.Text = $"Bibliothèque : {_library.LibraryRoot}";
        LoadPersistedBooks();
        RefreshView();
    }

    private void LoadPersistedBooks()
    {
        try
        {
            foreach (var book in _library.Books.GetAll())
                _books.Add(book);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Impossible de charger la bibliothèque persistée :\n{ex.Message}\n\n" +
                "Les livres de ce dossier ne seront pas affichés. " +
                "Le fichier database se trouve dans le dossier de la bibliothèque (library.db).",
                "Erreur de chargement", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importer des livres EPUB",
            Filter = "Livres EPUB (*.epub)|*.epub",
            Multiselect = true
        };

        if (dialog.ShowDialog() != true)
            return;

        ImportButton.IsEnabled = false;
        var buttonContent = ImportButton.Content;
        ImportButton.Content = "Import en cours…";

        ImportResult result;
        try
        {
            // Copie des fichiers, lecture EPUB et écriture des couvertures : hors thread UI.
            result = await Task.Run(() => ImportFiles(dialog.FileNames));
        }
        finally
        {
            ImportButton.IsEnabled = true;
            ImportButton.Content = buttonContent;
        }

        foreach (var book in result.Books)
            _books.Add(book);

        RefreshView();

        if (result.Failures.Count == 0)
        {
            MessageBox.Show(
                $"{result.Books.Count} fichier(s) EPUB importé(s) dans votre bibliothèque.",
                "Importation terminée", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            var details = string.Join("\n", result.Failures.Select(f => $"• {f}"));
            MessageBox.Show(
                $"{result.Books.Count} livre(s) importé(s).\n\nÉchec(s) :\n{details}",
                "Importation avec avertissements", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private ImportResult ImportFiles(string[] sourcePaths)
    {
        var books = new List<Book>();
        var failures = new List<string>();

        foreach (var file in sourcePaths)
        {
            try
            {
                var imported = _library.ImportEpub(file);
                var metadata = _epub.ReadMetadata(imported.Path);
                var coverPath = _library.SaveCover(imported.Path, metadata.CoverImage, metadata.CoverMimeType);

                var book = new Book
                {
                    Title = string.IsNullOrWhiteSpace(metadata.Title)
                        ? Path.GetFileNameWithoutExtension(imported.Path)
                        : metadata.Title!,
                    Author = metadata.Authors.Count > 0
                        ? string.Join(", ", metadata.Authors)
                        : "Métadonnées à identifier",
                    Series = metadata.Series ?? "",
                    VolumeNumber = metadata.VolumeNumber ?? "",
                    Identifier = metadata.Identifier,
                    Language = metadata.Language,
                    Publisher = metadata.Publisher,
                    PublishedDate = metadata.PublishedDate,
                    Description = metadata.Description,
                    FilePath = imported.Path,
                    CoverPath = coverPath ?? "",
                    ContentHash = imported.ContentHash // détection des ré-importations
                };

                _library.Books.Add(book); // persistance SQLite
                books.Add(book);
            }
            catch (Exception ex)
            {
                failures.Add($"{Path.GetFileName(file)} : {ex.Message}");
            }
        }

        return new ImportResult(books, failures);
    }

    private sealed record ImportResult(List<Book> Books, List<string> Failures);

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshView();

    private void OpenBookDetailMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Book book })
            OpenBookDetail(book);
    }

    private void BookCard_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // Border n'est pas un Control (pas de MouseDoubleClick) : on détecte
        // le double-clic via ClickCount sur l'événement preview.
        if (e.ClickCount == 2 && sender is FrameworkElement { DataContext: Book book })
            OpenBookDetail(book);
    }

    private void OpenBookDetail(Book book)
    {
        var window = new BookDetailWindow(book, _library) { Owner = this };
        if (window.ShowDialog() == true)
            RefreshView();
    }

    /// <summary>Ouvre la fenêtre Paramètres (clé API Google Books…).</summary>
    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new SettingsWindow(_library.Settings) { Owner = this };
        window.ShowDialog();
    }

    /// <summary>Suppression d'un livre : confirmation explicite, seul l'enregistrement
    /// en base est retiré ; les fichiers EPUB et couverture restent sur le disque.</summary>
    private void DeleteBookMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Book book })
            return;

        var confirmation = MessageBox.Show(
            $"Supprimer « {book.Title} » de la bibliothèque ?\n\n" +
            $"Seul l'enregistrement est supprimé. Le fichier EPUB et sa couverture " +
            $"restent dans :\n{_library.LibraryRoot}",
            "Suppression d'un livre",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        if (confirmation != MessageBoxResult.Yes)
            return;

        try
        {
            _library.Books.Delete(book.Id);
            _books.Remove(book);
            RefreshView();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Impossible de supprimer « {book.Title} » :\n{ex.Message}",
                "Erreur de suppression", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
    private void SortCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsInitialized) RefreshView();
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        SyncNavigationButtons();
        RefreshView();
    }

    // Les boutons « ORGANISATION » de la sidebar pilotent le regroupement de la grille.
    private void AllBooksNavButton_Click(object sender, RoutedEventArgs e) => GroupCombo.SelectedIndex = 0;
    private void AuthorsNavButton_Click(object sender, RoutedEventArgs e) => GroupCombo.SelectedIndex = 1;
    private void SeriesNavButton_Click(object sender, RoutedEventArgs e) => GroupCombo.SelectedIndex = 2;

    /// <summary>Aligne l'apparence des boutons de navigation sur le regroupement sélectionné.</summary>
    private void SyncNavigationButtons()
    {
        SetNavButtonStyle(AllBooksNavButton, GroupCombo.SelectedIndex == 0);
        SetNavButtonStyle(AuthorsNavButton, GroupCombo.SelectedIndex == 1);
        SetNavButtonStyle(SeriesNavButton, GroupCombo.SelectedIndex == 2);
    }

    private void SetNavButtonStyle(Button button, bool active)
    {
        button.Background = active ? NavActiveBackground : Brushes.Transparent;
        button.Foreground = active ? NavActiveForeground : (Brush)FindResource("TextBrush");
    }

    private void RefreshView()
    {
        if (GroupsItems is null) return;

        var search = SearchBox?.Text?.Trim();
        var sort = ParseSort((SortCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString());
        var grouping = ParseGrouping((GroupCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString());

        var groups = BookQuery.Group(BookQuery.Sort(BookQuery.Filter(_books, search), sort), grouping);

        GroupsItems.ItemsSource = groups;
        BookCountText.Text = $"VOTRE COLLECTION  ·  {_books.Count} LIVRE(S)";
        UpdateEmptyState(groups.Sum(g => g.Books.Count), search);
    }

    /// <summary>Mappe le texte affiché vers le tri. Couplage volontaire avec le
    /// XAML : renommer un <see cref="ComboBoxItem"/> de SortCombo casse le tri
    /// silencieusement (voir AGENTS.md).</summary>
    private static BookSort ParseSort(string? text) => text switch
    {
        "Auteur (A-Z)" => BookSort.Author,
        "Récemment ajouté" => BookSort.RecentlyAdded,
        _ => BookSort.Title
    };

    /// <summary>Mappe le texte affiché vers le regroupement (même couplage XAML que ParseSort).</summary>
    private static BookGrouping ParseGrouping(string? text) => text switch
    {
        "Par auteur" => BookGrouping.Author,
        "Par série" => BookGrouping.Series,
        _ => BookGrouping.None
    };

    /// <summary>Affiche un message d'aide quand aucun livre n'est visible.</summary>
    private void UpdateEmptyState(int visibleCount, string? search)
    {
        if (visibleCount > 0)
        {
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (_books.Count == 0)
        {
            EmptyStateTitle.Text = "Votre bibliothèque est vide";
            EmptyStateDescription.Text =
                "Cliquez sur « Importer des EPUB » en haut à droite pour ajouter des livres. " +
                "Les fichiers sont copiés dans le dossier de la bibliothèque, jamais déplacés ni modifiés.";
        }
        else
        {
            EmptyStateTitle.Text = "Aucun résultat";
            EmptyStateDescription.Text = string.IsNullOrWhiteSpace(search)
                ? "Aucun livre ne correspond aux critères affichés."
                : $"Aucun livre ne correspond à « {search} ».";
        }

        EmptyStatePanel.Visibility = Visibility.Visible;
    }
}