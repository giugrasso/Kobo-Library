using System.IO;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using KoboLibrary.Converters;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Epub;
using KoboLibrary.Services.Kobo;

namespace KoboLibrary;

public partial class MainWindow : Window
{
    private readonly LibraryService _library = new();
    private readonly EpubService _epub = new();
    private readonly EpubImportService _import;
    private readonly ObservableCollection<Book> _books = new();

    // Surveillance du dossier d'import automatique (null = arrêtée).
    private EpubFolderWatcher? _folderWatcher;
    private int _autoImportCount;

    // Sélection : la vue est un ItemsControl à regroupement manuel (pas de
    // sélection native), donc elle est tenue à la main. _displayedBooks conserve
    // l'ordre d'affichage pour la plage Maj+clic ; les objets Book portent
    // IsSelected (INotifyPropertyChanged) qui pilote le surlignage XAML.
    private readonly HashSet<Book> _selectedBooks = new();
    private readonly List<Book> _displayedBooks = new();
    private Book? _selectionAnchor;

    // Livre dont la zone de notes de l'aperçu affiche le contenu (pour ne pas
    // écraser une saisie non enregistrée quand le livre affiché ne change pas).
    private Book? _previewNotesBook;

    // Filtre « Favoris » de la navigation (filtre local, sans lien avec Kobo).
    private bool _favoritesOnly;

    // Style des boutons de navigation « ORGANISATION » de la sidebar.
    private static readonly Brush NavActiveBackground =
        (Brush)new BrushConverter().ConvertFromString("#20384A")!;
    private static readonly Brush NavActiveForeground =
        (Brush)new BrushConverter().ConvertFromString("#8FD2FA")!;

    public MainWindow()
    {
        InitializeComponent();
        _import = new EpubImportService(_library, _epub);
        LibraryPathText.Text = $"Bibliothèque : {_library.LibraryRoot}";
        LoadPersistedBooks();
        RefreshView();
        RestoreWatchFolder();
        UpdateDeviceStatus();
    }

    protected override void OnClosed(EventArgs e)
    {
        _folderWatcher?.Dispose();
        _folderWatcher = null;
        base.OnClosed(e);
    }

    private void LoadPersistedBooks()
    {
        try
        {
            foreach (var book in _library.Books.GetAll())
                _books.Add(book);
            ApplyReadingStates();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Impossible de charger la bibliothèque persistée :\n{ex.Message}\n\n" +
                "Les livres ne seront pas affichés. Le fichier de base (library.db) se trouve " +
                "dans le dossier de la bibliothèque.",
                "Erreur de chargement", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Reporte sur les ouvrages l'état de lecture importé de la
    /// liseuse (table KoboReadingState), en associant par ContentID Kobo puis
    /// par identifiant local. Aucune écriture, aucune donnée inventée.</summary>
    private void ApplyReadingStates()
    {
        try
        {
            var states = new KoboSyncRepository(new LibraryDatabase(_library.DatabasePath)).GetReadingStates();
            foreach (var book in _books)
            {
                var state = states.FirstOrDefault(s =>
                    (!string.IsNullOrEmpty(book.KoboContentId) && s.ContentId == book.KoboContentId)
                    || s.BookId == book.Id);
                if (state is null)
                {
                    book.ReadingPercentRead = -1;
                    book.ReadingReadStatus = 0;
                    book.ReadingDateLastRead = "";
                    book.ReadingTimeSpentReading = 0;
                    book.ReadingLastTimeStartedReading = "";
                    continue;
                }
                book.ReadingPercentRead = state.PercentRead;
                book.ReadingReadStatus = state.ReadStatus;
                book.ReadingDateLastRead = state.DateLastRead;
                book.ReadingTimeSpentReading = state.TimeSpentReading;
                book.ReadingLastTimeStartedReading = state.LastTimeStartedReading;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            // États de lecture indisponibles : les livres restent affichés sans progression.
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
        ImportFolderButton.IsEnabled = false;
        var buttonContent = ImportButton.Content;
        ImportButton.Content = "Import en cours…";

        EpubImportService.ImportReport result;
        try
        {
            // Copie des fichiers, lecture EPUB et écriture des couvertures : hors thread UI.
            result = await _import.ImportFilesAsync(dialog.FileNames);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Impossible d'importer les fichiers sélectionnés :\n{ex.Message}",
                "Erreur d'import", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            ImportButton.IsEnabled = true;
            ImportFolderButton.IsEnabled = true;
            ImportButton.Content = buttonContent;
        }

        foreach (var book in result.Books)
            _books.Add(book);

        RefreshView();
        ShowImportSummary(result);
    }

    /// <summary>Import d'un dossier d'EPUB : les fichiers présents au premier
    /// niveau sont importés immédiatement (doublons ignorés), puis le dossier
    /// est surveillé — tout nouveau fichier EPUB y apparaissant est importé
    /// automatiquement. Le dossier est persisté (réglage watch_folder) et la
    /// surveillance reprend au prochain démarrage.</summary>
    private async void ImportFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Importer un dossier d'EPUB"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        var folder = dialog.FolderName;

        ImportButton.IsEnabled = false;
        ImportFolderButton.IsEnabled = false;
        var buttonContent = ImportFolderButton.Content;
        ImportFolderButton.Content = "Import en cours…";

        EpubImportService.ImportReport result;
        try
        {
            result = await _import.ImportFilesAsync(EpubImportService.ListEpubFiles(folder));
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"Impossible d'importer le dossier :\n{ex.Message}",
                "Erreur d'import", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            ImportButton.IsEnabled = true;
            ImportFolderButton.IsEnabled = true;
            ImportFolderButton.Content = buttonContent;
        }

        foreach (var book in result.Books)
            _books.Add(book);

        RefreshView();
        ShowImportSummary(result);

        StartFolderWatch(folder);
    }

    private void ShowImportSummary(EpubImportService.ImportReport result)
    {
        if (result.Failures.Count == 0)
        {
            var note = result.Ignored.Count > 0
                ? $"\n\n{result.Ignored.Count} doublon(s) ignoré(s) : {SummarizeList(result.Ignored)}"
                : "";
            MessageBox.Show(
                $"{result.Books.Count} fichier(s) EPUB importé(s) dans votre bibliothèque.{note}",
                "Importation terminée", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        else
        {
            var details = string.Join("\n", result.Failures.Select(f => $"• {f}"));
            var note = result.Ignored.Count > 0
                ? $"\n\n{result.Ignored.Count} doublon(s) ignoré(s) : {SummarizeList(result.Ignored)}"
                : "";
            MessageBox.Show(
                $"{result.Books.Count} livre(s) importé(s).\n\nÉchec(s) :\n{details}{note}",
                "Importation avec avertissements", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    /// <summary>Résume une liste pour un message : 5 premiers noms, puis « … ».</summary>
    private static string SummarizeList(List<string> items) =>
        items.Count <= 5 ? string.Join(", ", items) : string.Join(", ", items.Take(5)) + "…";

    // ---- Surveillance du dossier d'import automatique -------------------------

    /// <summary>Reprend la surveillance au démarrage si un dossier a été choisi.
    /// Si le dossier n'existe plus (déplacé, débranché…), le réglage obsolète
    /// est supprimé en silence.</summary>
    private void RestoreWatchFolder()
    {
        try
        {
            var saved = _library.Settings.Get(SettingsRepository.WatchFolder);
            if (string.IsNullOrWhiteSpace(saved))
                return;

            if (!Directory.Exists(saved))
            {
                _library.Settings.Delete(SettingsRepository.WatchFolder);
                return;
            }

            StartFolderWatch(saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            // Réglage illisible ou dossier inaccessible : l'application démarre
            // sans surveillance, la bibliothèque locale reste utilisable.
        }
    }

    private void StartFolderWatch(string folder)
    {
        _folderWatcher?.Dispose();
        _folderWatcher = new EpubFolderWatcher(_library, _epub, importService: _import);

        // Les événements du watcher viennent de threads d'arrière-plan.
        _folderWatcher.BookImported += book => Dispatcher.BeginInvoke(() =>
        {
            _books.Add(book);
            _autoImportCount++;
            UpdateWatchStatus(folder);
            RefreshView();
        });
        _folderWatcher.ImportFailed += message => Dispatcher.BeginInvoke(() =>
            WatchStatusText.Text = $"Surveillance — échec d'import : {message}");

        try
        {
            _folderWatcher.Start(folder);
            _library.Settings.Set(SettingsRepository.WatchFolder, folder);
            _autoImportCount = 0;
            UpdateWatchStatus(folder);
            StopWatchButton.Visibility = Visibility.Visible;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException or ArgumentException or InvalidOperationException)
        {
            _folderWatcher?.Dispose();
            _folderWatcher = null;
            WatchStatusText.Text = "";
            StopWatchButton.Visibility = Visibility.Collapsed;
            MessageBox.Show(this,
                $"Impossible de surveiller le dossier :\n{folder}\n\n{ex.Message}",
                "Surveillance impossible", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateWatchStatus(string folder)
    {
        WatchStatusText.Text = _autoImportCount > 0
            ? $"Surveillance : {folder} — {_autoImportCount} importation(s) automatique(s)"
            : $"Surveillance : {folder}";
    }

    /// <summary>Arrêt explicite : la surveillance s'arrête et le réglage est
    /// retiré (elle ne reprend pas au prochain démarrage). L'utilisateur la
    /// réactive via « Importer un dossier… ».</summary>
    private void StopWatchButton_Click(object sender, RoutedEventArgs e)
    {
        _folderWatcher?.Dispose();
        _folderWatcher = null;
        try
        {
            _library.Settings.Delete(SettingsRepository.WatchFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            MessageBox.Show(this,
                $"La surveillance est arrêtée, mais le réglage n'a pas pu être retiré :\n{ex.Message}",
                "Paramètre non effacé", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        _autoImportCount = 0;
        WatchStatusText.Text = "";
        StopWatchButton.Visibility = Visibility.Collapsed;
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e) => RefreshView();

    private void OpenBookDetailMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: Book book })
            OpenBookDetail(book);
    }

    /// <summary>Bascule le favori d'un ouvrage depuis le menu contextuel de la
    /// vignette (persisté en base ; filtre « Favoris » de la sidebar).</summary>
    private void ToggleFavoriteMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { DataContext: Book book })
            return;

        book.IsFavorite = !book.IsFavorite;
        try
        {
            _library.Books.Update(book);
            RefreshView();
        }
        catch (Exception ex)
        {
            book.IsFavorite = !book.IsFavorite;
            MessageBox.Show(
                $"Impossible d'enregistrer le favori pour « {book.Title} » :\n{ex.Message}",
                "Erreur d'enregistrement", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BookCard_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        // Border n'est pas un Control (pas de MouseDoubleClick) : on détecte
        // le double-clic via ClickCount sur l'événement preview.
        if (sender is not FrameworkElement { DataContext: Book book })
            return;

        if (e.ClickCount == 2)
        {
            OpenBookDetail(book);
            return;
        }

        var modifiers = Keyboard.Modifiers;
        if ((modifiers & ModifierKeys.Control) != 0)
        {
            ToggleSelection(book);
        }
        else if ((modifiers & ModifierKeys.Shift) != 0)
        {
            SelectRange(book);
        }
        else
        {
            ClearSelectionInternal();
            SetBookSelected(book, true);
        }

        _selectionAnchor = book;
        UpdateSelectionUi();
    }

    /// <summary>Clic dans le vide de la grille : désélectionne tout. Le handler
    /// est en preview (il passe avant celui de la vignette) ; si le clic porte
    /// sur une carte, un ancêtre Book est retrouvé et la sélection est laissée
    /// au handler de la carte.</summary>
    private void BooksScrollViewer_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestorBook(e.OriginalSource as DependencyObject) is null && _selectedBooks.Count > 0)
        {
            ClearSelectionInternal();
            _selectionAnchor = null;
            UpdateSelectionUi();
        }
    }

    private static Book? FindAncestorBook(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is FrameworkElement { DataContext: Book book })
                return book;
            source = System.Windows.Media.VisualTreeHelper.GetParent(source);
        }
        return null;
    }

    private void ToggleSelection(Book book)
    {
        SetBookSelected(book, !book.IsSelected);
        _selectionAnchor = book;
    }

    /// <summary>Plage Maj+clic entre l'ancre (dernier clic simple) et la cible,
    /// dans l'ordre d'affichage courant.</summary>
    private void SelectRange(Book target)
    {
        var anchorIndex = _selectionAnchor is not null ? _displayedBooks.IndexOf(_selectionAnchor) : -1;
        if (anchorIndex < 0)
            anchorIndex = 0;
        var targetIndex = _displayedBooks.IndexOf(target);
        if (targetIndex < 0)
            return;

        var (start, end) = anchorIndex <= targetIndex ? (anchorIndex, targetIndex) : (targetIndex, anchorIndex);
        ClearSelectionInternal();
        for (var i = start; i <= end; i++)
            SetBookSelected(_displayedBooks[i], true);
    }

    private void SetBookSelected(Book book, bool selected)
    {
        book.IsSelected = selected;
        if (selected)
            _selectedBooks.Add(book);
        else
            _selectedBooks.Remove(book);
    }

    private void ClearSelectionInternal()
    {
        foreach (var book in _selectedBooks)
            book.IsSelected = false;
        _selectedBooks.Clear();
    }

    private void ClearSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        ClearSelectionInternal();
        _selectionAnchor = null;
        UpdateSelectionUi();
    }

    /// <summary>Échap : désélectionner. Ctrl+A : tout sélectionner.</summary>
    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);

        if (e.Key == Key.Escape && _selectedBooks.Count > 0)
        {
            ClearSelectionInternal();
            _selectionAnchor = null;
            UpdateSelectionUi();
            e.Handled = true;
        }
        else if (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) != 0
                 && (Keyboard.Modifiers & ModifierKeys.Shift) == 0)
        {
            foreach (var book in _displayedBooks)
                SetBookSelected(book, true);
            _selectionAnchor = _displayedBooks.FirstOrDefault();
            UpdateSelectionUi();
            e.Handled = true;
        }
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

    /// <summary>Ouvre la fenêtre de synchronisation Kobo (diagnostic lecture
    /// seule + import de la progression). À la fermeture, recharge les ouvrages
    /// (badges ⟳ Kobo, liens établis) et le panneau d'état de la liseuse.</summary>
    private void KoboSyncButton_Click(object sender, RoutedEventArgs e)
    {
        var window = new KoboSyncWindow(_library, _selectedBooks.ToList()) { Owner = this };
        window.SyncCompleted += ReloadBooksFromLibrary;
        window.ShowDialog();
        UpdateDeviceStatus();
    }

    /// <summary>Recharge les ouvrages depuis la base persistée — après une
    /// synchronisation Kobo, les badges et liens sont posés en base. Protégé :
    /// appelé depuis l'événement SyncCompleted d'une autre fenêtre, une erreur
    /// SQLite ne doit pas remonter comme exception non gérée du dispatcher.</summary>
    private void ReloadBooksFromLibrary()
    {
        try
        {
            _selectedBooks.Clear();
            _selectionAnchor = null;
            _books.Clear();
            foreach (var book in _library.Books.GetAll())
                _books.Add(book);
            ApplyReadingStates();
            RefreshView();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            MessageBox.Show(this,
                $"Impossible de recharger la bibliothèque :\n{ex.Message}",
                "Erreur de chargement", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>Met à jour le panneau « LISEUSE » de la sidebar : détection
    /// des périphériques (lecture seule, aucune ouverture de base).</summary>
    private void UpdateDeviceStatus()
    {
        try
        {
            var devices = new KoboDeviceDetector().Detect();
            if (devices.Count > 0)
            {
                DeviceStatusTitle.Text = "LISEUSE KOBO CONNECTÉE";
                DeviceStatusText.Text = devices[0].DisplayLabel;
                var identityBits = new List<string>();
                if (!string.IsNullOrWhiteSpace(devices[0].FirmwareLabel))
                    identityBits.Add($"firmware {devices[0].FirmwareLabel}");
                if (!string.IsNullOrWhiteSpace(devices[0].SerialNumber))
                    identityBits.Add($"série {devices[0].SerialNumber}");
                DeviceStatusHint.Text = devices.Count > 1
                    ? $"{devices.Count} liseuses détectées — lecture seule, transferts indisponibles."
                    : identityBits.Count > 0
                        ? string.Join(" · ", identityBits) + " — lecture seule, transferts indisponibles."
                        : "Lecture seule — les modifications et transferts vers la liseuse ne sont pas disponibles dans cette version.";
            }
            else
            {
                DeviceStatusTitle.Text = "LISEUSE KOBO";
                DeviceStatusText.Text = "Non connectée";
                DeviceStatusHint.Text = "Bibliothèque locale utilisable sans liseuse. Branchez la Kobo pour la consulter en lecture seule.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // USB instable pendant l'énumération : on garde le dernier état affiché.
        }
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
        if (!IsInitialized) return;
        SyncNavigationButtons();
        RefreshView();
    }

    private void GroupCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        SyncNavigationButtons();
        RefreshView();
    }

    private void ReadFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        RefreshView();
    }

    // Les boutons de la sidebar pilotent regroupement, tri et filtre Favoris.
    private void AllBooksNavButton_Click(object sender, RoutedEventArgs e)
    {
        _favoritesOnly = false;
        if (GroupCombo.SelectedIndex != 0)
            GroupCombo.SelectedIndex = 0;
        else
        {
            SyncNavigationButtons();
            RefreshView();
        }
    }

    private void RecentNavButton_Click(object sender, RoutedEventArgs e)
    {
        _favoritesOnly = false;
        if (GroupCombo.SelectedIndex != 0)
            GroupCombo.SelectedIndex = 0;
        if (SortCombo.SelectedIndex != 2)
            SortCombo.SelectedIndex = 2;
        SyncNavigationButtons();
        RefreshView();
    }

    private void FavoritesNavButton_Click(object sender, RoutedEventArgs e)
    {
        _favoritesOnly = true;
        if (GroupCombo.SelectedIndex != 0)
            GroupCombo.SelectedIndex = 0;
        SyncNavigationButtons();
        RefreshView();
    }

    private void AuthorsNavButton_Click(object sender, RoutedEventArgs e)
    {
        _favoritesOnly = false;
        GroupCombo.SelectedIndex = 1;
    }

    private void SeriesNavButton_Click(object sender, RoutedEventArgs e)
    {
        _favoritesOnly = false;
        GroupCombo.SelectedIndex = 2;
    }

    /// <summary>Aligne l'apparence des boutons de navigation sur l'état courant.</summary>
    private void SyncNavigationButtons()
    {
        var groupingIndex = GroupCombo.SelectedIndex;
        var sortIndex = SortCombo.SelectedIndex;
        SetNavButtonStyle(AllBooksNavButton, !_favoritesOnly && groupingIndex == 0 && sortIndex != 2);
        SetNavButtonStyle(RecentNavButton, !_favoritesOnly && groupingIndex == 0 && sortIndex == 2);
        SetNavButtonStyle(FavoritesNavButton, _favoritesOnly);
        SetNavButtonStyle(AuthorsNavButton, !_favoritesOnly && groupingIndex == 1);
        SetNavButtonStyle(SeriesNavButton, !_favoritesOnly && groupingIndex == 2);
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
        var readFilter = ParseReadFilter((ReadFilterCombo?.SelectedItem as ComboBoxItem)?.Content?.ToString());

        var source = _favoritesOnly ? _books.Where(b => b.IsFavorite) : _books;
        var byReading = BookQuery.FilterByReading(source, readFilter);
        var groups = BookQuery.Group(BookQuery.Sort(BookQuery.Filter(byReading, search), sort), grouping);

        GroupsItems.ItemsSource = groups;
        var visibleCount = groups.Sum(g => g.Books.Count);
        BookCountText.Text = visibleCount == _books.Count
            ? $"VOTRE COLLECTION  ·  {_books.Count} LIVRE(S)"
            : $"VOTRE COLLECTION  ·  {visibleCount} AFFICHÉ(S) SUR {_books.Count}";
        UpdateLibrarySummary();
        UpdateEmptyState(visibleCount, search);

        // Liste plate dans l'ordre d'affichage (plage Maj+clic) ; les ouvrages
        // masqués par le filtre ou supprimés quittent la sélection.
        _displayedBooks.Clear();
        foreach (var group in groups)
            foreach (var book in group.Books)
                _displayedBooks.Add(book);
        _selectedBooks.RemoveWhere(book => !_books.Contains(book));
        if (_selectionAnchor is not null && !_selectedBooks.Contains(_selectionAnchor) && !_displayedBooks.Contains(_selectionAnchor))
            _selectionAnchor = null;
        UpdateSelectionUi();
    }

    /// <summary>Mappe le texte affiché vers le tri. Couplage volontaire avec le
    /// XAML : renommer un <see cref="ComboBoxItem"/> de SortCombo casse le tri
    /// silencieusement (voir AGENTS.md).</summary>
    private static BookSort ParseSort(string? text) => text switch
    {
        "Auteur (A-Z)" => BookSort.Author,
        "Récemment ajouté" => BookSort.RecentlyAdded,
        "État de lecture" => BookSort.ReadingStatus,
        _ => BookSort.Title
    };

    private static BookReadFilter ParseReadFilter(string? text) => text switch
    {
        "Non lus" => BookReadFilter.Unread,
        "En cours" => BookReadFilter.InProgress,
        "Terminés" => BookReadFilter.Finished,
        _ => BookReadFilter.All
    };

    /// <summary>Mappe le texte affiché vers le regroupement (même couplage XAML que ParseSort).</summary>
    private static BookGrouping ParseGrouping(string? text) => text switch
    {
        "Par auteur" => BookGrouping.Author,
        "Par série" => BookGrouping.Series,
        _ => BookGrouping.None
    };

    /// <summary>Résumé du tableau de bord : livres, auteurs, séries, favoris.</summary>
    private void UpdateLibrarySummary()
    {
        if (LibrarySummaryText is null) return;
        var authors = _books.Select(b => b.Author)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var series = _books.Select(b => b.Series)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var favorites = _books.Count(b => b.IsFavorite);
        LibrarySummaryText.Text =
            $"{_books.Count} livre(s)  ·  {authors} auteur(s)  ·  {series} série(s)  ·  {favorites} favori(s)";
    }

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
        else if (_favoritesOnly && string.IsNullOrWhiteSpace(search))
        {
            EmptyStateTitle.Text = "Aucun favori";
            EmptyStateDescription.Text =
                "Marquez un ouvrage comme favori depuis son menu contextuel (clic droit) " +
                "ou sa fiche pour le retrouver ici.";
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

    // ---- Sélection multiple : barre d'actions groupées -----------------------

    /// <summary>Met à jour la barre groupée (≥ 2 sélections) et le panneau
    /// d'aperçu (exactement 1 sélection).</summary>
    private void UpdateSelectionUi()
    {
        var count = _selectedBooks.Count;

        BulkBarPanel.Visibility = count >= 2 ? Visibility.Visible : Visibility.Collapsed;
        if (count >= 2)
            BulkSelectionCountText.Text = $"{count} livre(s) sélectionné(s)";

        if (count == 1)
        {
            ShowPreview(_selectedBooks.First());
            PreviewPanel.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewPanel.Visibility = Visibility.Collapsed;
            _previewNotesBook = null;
        }
    }

    /// <summary>Édition groupée : les champs cochés reçoivent la même valeur
    /// pour tous les livres sélectionnés (coché + vide = effacer).</summary>
    private void BulkEditButton_Click(object sender, RoutedEventArgs e)
    {
        var books = _selectedBooks.ToList();
        var window = new BulkEditWindow(books, _library) { Owner = this };
        if (window.ShowDialog() == true)
            RefreshView();
    }

    /// <summary>Suppression groupée : confirmation avec le compte, seul
    /// l'enregistrement en base est retiré ; les fichiers EPUB et les
    /// couvertures restent sur le disque (règle « pas de perte de données »).</summary>
    private void BulkDeleteButton_Click(object sender, RoutedEventArgs e)
    {
        var books = _selectedBooks.ToList();
        var confirmation = MessageBox.Show(
            $"Supprimer {books.Count} ouvrage(s) de la bibliothèque ?\n\n" +
            $"Seuls les enregistrements sont supprimés. Les fichiers EPUB et les " +
            $"couvertures restent dans :\n{_library.LibraryRoot}",
            "Suppression groupée",
            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);

        if (confirmation != MessageBoxResult.Yes)
            return;

        var errors = new List<string>();
        foreach (var book in books)
        {
            try
            {
                _library.Books.Delete(book.Id);
                _books.Remove(book);
            }
            catch (Exception ex)
            {
                errors.Add($"{book.Title} : {ex.Message}");
            }
        }

        _selectedBooks.Clear();
        _selectionAnchor = null;
        RefreshView();

        if (errors.Count > 0)
            MessageBox.Show(
                "Certains ouvrages n'ont pas pu être supprimés :\n\n" +
                string.Join("\n", errors),
                "Suppression avec avertissements", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    // ---- Aperçu (sélection simple) -------------------------------------------

    private void ShowPreview(Book book)
    {
        PreviewTitleText.Text = book.IsFavorite ? $"★ {book.Title}" : book.Title;
        PreviewAuthorText.Text = DashIfEmpty(book.Author);
        PreviewSeriesText.Text = string.IsNullOrEmpty(book.SeriesLabel) ? "—" : book.SeriesLabel;
        PreviewReadingStatusText.Text = book.ReadingStatusLabel;
        PreviewReadingDetailText.Text = FormatReadingDetail(book);
        PreviewPublisherText.Text = DashIfEmpty(book.Publisher);
        PreviewDateText.Text = DashIfEmpty(book.PublishedDate);
        PreviewLanguageText.Text = DashIfEmpty(book.Language);
        PreviewIsbnText.Text = DashIfEmpty(book.Isbn);
        PreviewDescriptionText.Text = string.IsNullOrWhiteSpace(book.Description)
            ? "Pas de résumé."
            : book.Description;

        PreviewMetadataBadge.Visibility = book.MetadataEnriched ? Visibility.Visible : Visibility.Collapsed;
        PreviewCoverBadge.Visibility = book.CoverEnriched ? Visibility.Visible : Visibility.Collapsed;
        PreviewKoboBadge.Visibility = book.HasKoboState ? Visibility.Visible : Visibility.Collapsed;
        PreviewKoboBadgeText.Text = $"{book.KoboBadgeSymbol} Kobo — {KoboSyncStates.ToFrench(book.KoboSyncState)}";
        PreviewKoboBadge.ToolTip = book.KoboSyncTooltip;

        PreviewInitialsText.Text = book.Initials;
        // Chargement via flux (jamais par URI : les noms de fichiers contiennent
        // accents/apostrophes/crochets — voir AGENTS.md).
        var cover = CoverPathToImageConverter.TryLoad(book.HasCover ? book.CoverPath : null);
        if (cover is not null)
        {
            PreviewCoverImage.Source = cover;
            PreviewCoverImage.Visibility = Visibility.Visible;
        }
        else
        {
            PreviewCoverImage.Source = null;
            PreviewCoverImage.Visibility = Visibility.Collapsed;
        }

        // La zone de notes n'est rechargée que si le livre affiché change :
        // une saisie non enregistrée n'est jamais écrasée.
        if (!ReferenceEquals(book, _previewNotesBook))
        {
            _previewNotesBook = book;
            PreviewNotesBox.Text = book.Notes;
            PreviewNotesStatusText.Text = "";
        }
    }

    private static string DashIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "—" : value;

    /// <summary>Détail de lecture affiché dans l'aperçu : dernière lecture et
    /// temps total de lecture lorsqu'ils sont connus — jamais inventés.</summary>
    private static string FormatReadingDetail(Book book)
    {
        if (!book.HasReadingData)
            return "Aucune progression importée de la liseuse.";
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(book.ReadingDateLastRead))
        {
            parts.Add(DateTime.TryParse(book.ReadingDateLastRead, null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var when)
                ? $"Dernière lecture : {when.ToLocalTime():dd/MM/yyyy HH:mm}"
                : $"Dernière lecture : {book.ReadingDateLastRead}");
        }
        if (book.ReadingTimeSpentReading > 0)
            parts.Add($"Temps de lecture : {FormatDuration(book.ReadingTimeSpentReading)}");
        return parts.Count > 0 ? string.Join(" · ", parts) : "Progression : " + book.ReadingProgressText;
    }

    private static string FormatDuration(int totalSeconds)
    {
        var duration = TimeSpan.FromSeconds(totalSeconds);
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours} h {duration.Minutes} min"
            : $"{duration.Minutes} min";
    }

    private void SavePreviewNotesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedBooks.Count != 1)
            return;

        var book = _selectedBooks.First();
        book.Notes = PreviewNotesBox.Text.Trim();

        try
        {
            _library.Books.Update(book);
            PreviewNotesStatusText.Text = "Notes enregistrées.";
        }
        catch (Exception ex)
        {
            PreviewNotesStatusText.Text = $"Erreur : {ex.Message}";
        }
    }
}