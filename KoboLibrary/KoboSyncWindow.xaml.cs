using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;

namespace KoboLibrary;

/// <summary>
/// Fenêtre de gestion de la liseuse Kobo — phase LECTURE SEULE :
/// identification du périphérique, diagnostic du schéma, import de la
/// progression / signets / annotations / mots, catalogue des livres de la
/// liseuse, comparaison avec la bibliothèque locale, préparation des
/// transferts (aucune écriture), sauvegardes PC (liste, vérification, test de
/// restauration sur copie), association manuelle locale et historique. Toute
/// la logique SQLite sur la base de la liseuse passe par
/// <see cref="KoboSyncService"/> (l'interface n'exécute jamais de SQL sur la
/// liseuse et aucune écriture n'est câblée).
/// </summary>
public partial class KoboSyncWindow : Window
{
    private readonly LibraryService _library;
    private readonly KoboSyncService _sync;
    private readonly KoboBackupService _backupService;
    private readonly List<KoboDeviceInfo> _devices = new();
    private readonly List<Button> _suggestionButtons = new();
    private readonly List<Button> _backupButtons = new();
    private readonly IReadOnlyList<Book> _selectedBooks;
    private KoboCatalogReadResult? _lastCatalog;
    private KoboDeviceInfo? _lastSyncedDevice;
    private bool _busy;
    private const int MaxTechnicalDisplay = 300;

    /// <summary>Le résultat de la dernière opération est à rafraîchir côté
    /// bibliothèque (badges ⟳ Kobo, liens établis).</summary>
    public event Action? SyncCompleted;

    public KoboSyncWindow(LibraryService library, IReadOnlyList<Book>? selectedBooks = null)
    {
        InitializeComponent();
        _library = library;
        _selectedBooks = selectedBooks ?? Array.Empty<Book>();

        var database = new LibraryDatabase(library.DatabasePath);
        var connections = new KoboConnectionManager();
        var inspector = new KoboDatabaseInspector(connections);
        _backupService = new KoboBackupService(connections);
        _sync = new KoboSyncService(
            new KoboDeviceDetector(),
            connections,
            inspector,
            new KoboSchemaAdapter(),
            _backupService,
            new KoboReadingDataImporter(connections, inspector),
            new KoboSyncRepository(database),
            new KoboSyncHistoryService(database),
            library);

        BackupFolderText.Text = $"SAUVEGARDES PC — {_backupService.BackupFolder}";
        RefreshDevices();
        RefreshHistory();
        RefreshBackups();
    }

    // ---- Périphérique ---------------------------------------------------------

    private void RefreshDevices()
    {
        var previous = (DeviceCombo.SelectedItem as KoboDeviceInfo)?.DatabasePath;
        _devices.Clear();
        _devices.AddRange(_sync.DetectDevices());
        DeviceCombo.ItemsSource = null;
        DeviceCombo.ItemsSource = _devices;
        if (_devices.Count > 0)
        {
            var index = _devices.FindIndex(d => d.DatabasePath == previous);
            DeviceCombo.SelectedIndex = index >= 0 ? index : 0;
        }
        UpdateDeviceInfo();
        UpdateActionStates();
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        UpdateDeviceInfo();
        UpdateActionStates();
    }

    private void UpdateDeviceInfo()
    {
        if (DeviceCombo.SelectedItem is KoboDeviceInfo device)
        {
            var note = string.IsNullOrWhiteSpace(device.SerialNumber) && string.IsNullOrWhiteSpace(device.FirmwareLabel)
                ? "\n(Identité matérielle non lue : fichier .kobo\\version absent ou illisible — lecture seule toujours possible.)"
                : "\n(Identité lue dans .kobo\\version et les métadonnées du volume — aucune ouverture SQLite.)";
            DeviceInfoText.Text = device.IdentitySummary + note;
        }
        else
        {
            DeviceInfoText.Text =
                "Aucune liseuse détectée. Branchez la liseuse (volume contenant .kobo\\KoboReader.sqlite) " +
                "puis cliquez sur « Actualiser ». La bibliothèque locale reste entièrement utilisable sans liseuse.";
        }
    }

    private void UpdateActionStates()
    {
        var hasDevice = DeviceCombo.SelectedItem is KoboDeviceInfo;
        SyncButton.IsEnabled = !_busy && hasDevice;
        BackupButton.IsEnabled = !_busy && hasDevice;
        RefreshDevicesButton.IsEnabled = !_busy;
        RefreshBackupsButton.IsEnabled = !_busy;
        DeviceCombo.IsEnabled = !_busy;
        SyncSelectionButton.IsEnabled = !_busy && hasDevice && _selectedBooks.Count > 0;
        SyncAllButton.IsEnabled = !_busy && hasDevice;
        foreach (var button in _suggestionButtons)
            button.IsEnabled = !_busy;
        foreach (var button in _backupButtons)
            button.IsEnabled = !_busy;
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        UpdateActionStates();
    }

    private void ShowMessage(string message, string color)
    {
        ResultText.Text = message;
        ResultText.Foreground = CreateBrush(color);
    }

    // ---- Diagnostic + import --------------------------------------------------

    private async void SyncButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceCombo.SelectedItem is not KoboDeviceInfo device)
        {
            MessageBox.Show(this,
                "Aucune liseuse Kobo détectée. Branchez la liseuse (lecteur amovible contenant " +
                ".kobo\\KoboReader.sqlite) puis actualisez la liste.",
                "Liseuse introuvable", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunSyncAsync(device);
    }

    private async Task RunSyncAsync(KoboDeviceInfo device)
    {
        SetBusy(true);
        try
        {
            // Inspection + import + catalogue hors thread UI : la lecture USB peut être lente.
            var result = await Task.Run(() => _sync.RunReadOnlySync(device));
            ShowSyncResult(result);
        }
        catch (Exception ex)
        {
            ShowSyncResult(new KoboSyncResult(false, device, null, null, null,
                [], $"Échec inattendu du diagnostic : {ex.Message}"));
        }
        finally
        {
            SetBusy(false);
        }

        RefreshHistory();
        SyncCompleted?.Invoke();
    }

    private void ShowSyncResult(KoboSyncResult result)
    {
        SuggestionsList.Items.Clear();
        _suggestionButtons.Clear();

        if (!result.Success)
        {
            ShowMessage(result.Message, "#E58A8A");
            SuggestionsEmptyText.Text = "Aucune suggestion : le diagnostic a échoué.";
            SuggestionsEmptyText.Visibility = Visibility.Visible;
            ClearCatalogAndComparison();
            UpdateActionStates();
            return;
        }

        var schema = result.Schema!;
        var assessment = result.Assessment!;
        var import = result.Import!;
        var catalog = result.Catalog ?? new KoboCatalogReadResult([], []);
        var comparison = result.Comparison ?? new KoboLibraryComparison([], [], [], []);
        var plan = result.TransferPlan ?? new KoboTransferPlan(KoboTransferPlanner.DisclaimerText, []);

        var hasIssues = import.Warnings.Count > 0 || result.Conflicts.Count > 0 ||
                        catalog.ReferenceWithoutLocalFileCount > 0 || catalog.MissingFileCount > 0 ||
                        catalog.UnknownBookCount > 0 || catalog.UnknownNonBookCount > 0;
        var suggestionCount = import.Suggestions
            .Select(s => (s.LocalBookId, s.DeviceContentId))
            .Concat(comparison.Suggestions.Select(s => (s.LocalBookId, s.DeviceContentId)))
            .Distinct()
            .Count();
        ResultText.Foreground = CreateBrush(hasIssues ? "#E5C07B" : "#82C99D");
        var text =
            $"Diagnostic réussi — {result.Device?.DisplayLabel}\n" +
            $"Schéma : {assessment.Family} (DbVersion {schema.DbVersion?.ToString() ?? "?"}), " +
            $"intégrité {(schema.IntegrityOk ? "ok" : "EN ÉCHEC")}, journal {schema.JournalMode}\n" +
            $"Importés : {import.ReadingStates} état(s) de lecture, {import.Annotations} annotation(s), " +
            $"{import.Words} mot(s) du dictionnaire\n" +
            $"Liens automatiques (livres physiquement présents uniquement) : {import.AutoLinks.Count}, " +
            $"suggestion(s) à vérifier : {suggestionCount}\n" +
            $"Catalogue liseuse — livres physiquement présents : {catalog.PresentCount} · " +
            $"références sans fichier local : {catalog.ReferenceWithoutLocalFileCount} " +
            $"(dont {catalog.RemoteOrNotDownloadedCount} indiquée(s) non téléchargée(s)) · " +
            $"fichiers introuvables : {catalog.MissingFileCount} · indéterminés : {catalog.UnknownBookCount} · " +
            $"contenus techniques exclus : {catalog.Technical.Count}\n" +
            $"Comparaison : associés {comparison.Matched.Count}, liens non physiques {comparison.MatchedNonPhysicalList.Count}, " +
            $"locaux seuls {comparison.LocalOnly.Count}, présents seuls {comparison.DeviceOnly.Count}, " +
            $"références seules {comparison.ReferenceOnlyList.Count}, incertains {comparison.UncertainDeviceList.Count}\n" +
            $"Préparation des transferts : {plan.Items.Count} élément(s) (lecture seule, aucune exécution)\n" +
            "Écritures sur la liseuse : refusées (phase lecture seule, DeviceWritesAllowed = false).";

        foreach (var warning in import.Warnings)
            text += $"\n⚠ {warning}";
        foreach (var warning in catalog.Warnings)
            text += $"\n⚠ {warning}";
        foreach (var conflict in result.Conflicts)
            text += $"\n⚖ Conflit — {conflict}";
        ShowMessage(text, hasIssues ? "#E5C07B" : "#82C99D");

        PopulateSuggestions(import, comparison);
        _lastCatalog = catalog;
        _lastSyncedDevice = result.Device;
        RenderCatalog();
        PopulateComparison(comparison);
        PopulateTransfer(plan);
        RefreshSyncSummary();
        UpdateActionStates();
    }

    private void ClearCatalogAndComparison()
    {
        _lastCatalog = null;
        CatalogList.Items.Clear();
        CatalogSummaryText.Text = "Aucun catalogue chargé.";
        CatalogFilterNoteText.Text = "";
        CatalogEmptyText.Visibility = Visibility.Collapsed;
        ComparisonList.Items.Clear();
        ComparisonSummaryText.Text = "Aucune comparaison chargée.";
        TransferList.Items.Clear();
        TransferSummaryText.Text = "Aucun plan de préparation chargé.";
        TransferDisclaimerText.Text = KoboTransferPlanner.DisclaimerText;
    }

    private void CatalogFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _lastCatalog is null) return;
        RenderCatalog();
    }

    // ---- Synchronisation physique (envoi de fichiers, lecture seule) --------

    private KoboPlacementPlan BuildPlan(IReadOnlyList<Book> books)
    {
        var device = (KoboDeviceInfo)DeviceCombo.SelectedItem;
        return _sync.BuildSyncPlan(books, _lastCatalog, device);
    }

    private void RefreshSyncSummary()
    {
        if (DeviceCombo.SelectedItem is not KoboDeviceInfo device)
        {
            SyncSummaryText.Text =
                $"Sélection : {_selectedBooks.Count} livre(s). Aucune liseuse détectée — synchronisation indisponible.";
            return;
        }
        var plan = BuildPlan(_library.Books.GetAll());
        SyncSummaryText.Text =
            $"Sélection : {_selectedBooks.Count} livre(s) · Plan global — nouveaux {plan.NewCount} · " +
            $"déjà présents {plan.AlreadyPresentBinaryCount} · contenus identiques {plan.AlreadyPresentStructuralCount} · " +
            $"correspondances probables {plan.ProbableMatchCount} · ambigus {plan.AmbiguousCount} · " +
            $"conflits {plan.ConflictCount} · impossibles {plan.ImpossibleCount}. " +
            "Seuls les « nouveaux » sont copiés ; les livres déjà présents restent à leur emplacement actuel " +
            "(aucun déplacement, aucune suppression, aucune écriture dans KoboReader.sqlite).";
    }

    private async void SyncSelectionButton_Click(object sender, RoutedEventArgs e)
        => await RunFileSyncAsync(_selectedBooks.ToList());

    private async void SyncAllButton_Click(object sender, RoutedEventArgs e)
        => await RunFileSyncAsync(_library.Books.GetAll().ToList());

    private async Task RunFileSyncAsync(List<Book> books)
    {
        if (DeviceCombo.SelectedItem is not KoboDeviceInfo device)
        {
            MessageBox.Show(this, "Aucune liseuse Kobo détectée.", "Liseuse introuvable",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (books.Count == 0)
        {
            MessageBox.Show(this, "Aucun livre à synchroniser.", "Synchronisation",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // Rafraîchit le catalogue en lecture seule si nécessaire.
        if (_lastCatalog is null || _lastSyncedDevice?.DatabasePath != device.DatabasePath)
        {
            SetBusy(true);
            try
            {
                var refresh = await Task.Run(() => _sync.RunReadOnlySync(device));
                if (refresh.Catalog is not null)
                {
                    _lastCatalog = refresh.Catalog;
                    _lastSyncedDevice = refresh.Device;
                }
            }
            finally
            {
                SetBusy(false);
            }
        }

        var plan = BuildPlan(books);
        SyncResultText.Text = "";
        SyncProgressBar.Value = 0;

        var recap =
            $"Récapitulatif — {books.Count} livre(s) :\n" +
            $"  Nouveaux livres : {plan.NewCount}\n" +
            $"  Déjà présents : {plan.AlreadyPresentBinaryCount}\n" +
            $"  Contenus identiques : {plan.AlreadyPresentStructuralCount}\n" +
            $"  Correspondances probables : {plan.ProbableMatchCount}\n" +
            $"  Ambigus : {plan.AmbiguousCount}\n" +
            $"  Conflits : {plan.ConflictCount}\n" +
            $"  Impossibles : {plan.ImpossibleCount}\n\n" +
            "Seuls les nouveaux livres non ambigus sont copiés dans KoboLibrary. Aucune écriture dans " +
            "KoboReader.sqlite : Nickel importera les fichiers au prochain débranchement/rebranchement. " +
            "Les livres déjà présents restent à leur emplacement actuel — aucun déplacement ni suppression.";

        if (plan.NewCount == 0)
        {
            SyncSummaryText.Text = recap;
            MessageBox.Show(this, recap + "\n\nAucun nouveau fichier à copier.",
                "Synchronisation", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(this, recap + "\n\nContinuer ?",
            "Confirmer la synchronisation", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        SyncProgressBar.Value = 0;
        var progress = new Progress<KoboFileSyncProgress>(p =>
        {
            SyncProgressBar.Value = p.Total == 0 ? 0 : p.Index * 100.0 / p.Total;
            SyncResultText.Text += $"{p.Index}/{p.Total} « {p.Title} » — {p.Status}\n";
        });
        try
        {
            var result = await Task.Run(() => _sync.SynchronizeBooks(plan, device, progress));
            var summary = result.FailedCount == 0
                ? $"Synchronisation terminée : {result.CopiedCount} fichier(s) copié(s), aucun échec."
                : $"Synchronisation terminée avec {result.FailedCount} échec(s) sur {result.Items.Count} tentative(s).";
            SyncResultText.Text += "\n" + summary + "\n";
            foreach (var item in result.Items.Where(i => !i.Success))
                SyncResultText.Text += $"  ✗ « {item.Book.Title} » : {item.Message}\n";
            SyncSummaryText.Text = summary +
                " Nickel importera les nouveaux fichiers au prochain débranchement/rebranchement (aucune écriture dans KoboReader.sqlite).";
            RefreshHistory();
            SyncCompleted?.Invoke();
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PopulateSuggestions(KoboImportReport import, KoboLibraryComparison comparison)
    {
        SuggestionsList.Items.Clear();
        _suggestionButtons.Clear();

        // Suggestions de l'import + suggestions issues de la comparaison
        // (dédoublonnées par couple local → liseuse, meilleur score conservé).
        var merged = new Dictionary<(long, string), KoboMatchSuggestion>();
        foreach (var s in import.Suggestions.Concat(comparison.Suggestions))
        {
            var key = (s.LocalBookId, s.DeviceContentId);
            if (!merged.TryGetValue(key, out var existing) || s.Score > existing.Score)
                merged[key] = s;
        }
        var suggestions = merged.Values
            .OrderByDescending(s => s.Score)
            .ThenBy(s => s.LocalTitle, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        SuggestionsEmptyText.Visibility = suggestions.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SuggestionsEmptyText.Text = suggestions.Count == 0
            ? "Aucune suggestion d'association incertaine : les livres reconnus automatiquement ont été liés, le reste est visible dans les onglets Catalogue/Comparaison."
            : "";

        var localBooks = _library.Books.GetAll().ToDictionary(b => b.Id);
        foreach (var suggestion in suggestions)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var label = new TextBlock
            {
                Text = $"« {suggestion.LocalTitle} » ↔ « {suggestion.DeviceTitle} » — score {suggestion.Score} : {suggestion.Reason}",
                FontSize = 11,
                Foreground = CreateBrush("#8FD2FA"),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            row.Children.Add(label);

            localBooks.TryGetValue(suggestion.LocalBookId, out var local);
            var linkedElsewhere = local is not null && !string.IsNullOrWhiteSpace(local.KoboContentId) &&
                                  !string.Equals(local.KoboContentId, suggestion.DeviceContentId, StringComparison.Ordinal);
            var button = new Button
            {
                Content = "Associer…",
                Style = (Style)FindResource("SmallButton"),
                Margin = new Thickness(12, 0, 0, 0),
                Tag = suggestion,
                ToolTip = linkedElsewhere
                    ? "Un identifiant Kobo différent est déjà connu : le lien existant est conservé (refus)."
                    : "Associer manuellement dans la bibliothèque locale uniquement (confirmation demandée, aucune écriture sur la liseuse).",
            };
            button.Click += LinkSuggestionButton_Click;
            _suggestionButtons.Add(button);
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
            SuggestionsList.Items.Add(row);
        }
    }

    private async void LinkSuggestionButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: KoboMatchSuggestion suggestion }) return;
        if (DeviceCombo.SelectedItem is not KoboDeviceInfo device) return;

        var confirm = MessageBox.Show(this,
            $"Associer l'ouvrage local « {suggestion.LocalTitle} » au livre de la liseuse " +
            $"« {suggestion.DeviceTitle} » ?\n\n" +
            "Cette action modifie uniquement la bibliothèque locale. Aucune écriture n'est effectuée sur la liseuse.",
            "Association manuelle", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (confirm != MessageBoxResult.Yes)
            return;

        SetBusy(true);
        KoboManualLinkResult result;
        try
        {
            result = await Task.Run(() => _sync.LinkBookManually(
                suggestion.LocalBookId, suggestion.DeviceContentId, device));
        }
        catch (Exception ex)
        {
            result = new KoboManualLinkResult(false, $"Association impossible : {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }

        RefreshHistory();
        if (result.Success)
        {
            // Rejoue le diagnostic pour rafraîchir catalogue, comparaison et liens.
            await RunSyncAsync(device);
        }
        else
        {
            ShowMessage(result.Message, "#E58A8A");
        }
    }

    // ---- Catalogue / comparaison / préparation --------------------------------

    private void RenderCatalog()
    {
        CatalogList.Items.Clear();
        var catalog = _lastCatalog;
        if (catalog is null)
        {
            CatalogSummaryText.Text = "Aucun catalogue chargé.";
            CatalogFilterNoteText.Text = "";
            CatalogEmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        CatalogSummaryText.Text =
            $"LIVRES SUR LA LISEUSE : {catalog.PresentCount} (fichier local confirmé)  ·  " +
            $"RÉFÉRENCES SANS FICHIER LOCAL : {catalog.ReferenceWithoutLocalFileCount}" +
            (catalog.RemoteOrNotDownloadedCount > 0
                ? $" (dont {catalog.RemoteOrNotDownloadedCount} indiquée(s) non téléchargée(s))"
                : "") +
            $"  ·  FICHIERS INTROUVABLES : {catalog.MissingFileCount}  ·  " +
            $"INDÉTERMINÉS : {catalog.UnknownBookCount}  ·  " +
            $"CONTENUS TECHNIQUES EXCLUS : {catalog.Technical.Count}";

        var filter = CatalogFilterCombo?.SelectedIndex ?? 0;
        if (filter == 5)
        {
            var all = catalog.Technical;
            var shown = all.Take(MaxTechnicalDisplay).ToList();
            CatalogFilterNoteText.Text =
                $"Contenus techniques/internes : {all.Count} entrée(s) — exclus du catalogue utilisateur " +
                $"({catalog.TechnicalCount} technique(s) ContentType 9/899, {catalog.UnknownNonBookCount} type(s) inconnu(s))." +
                (all.Count > MaxTechnicalDisplay ? $" Affichage limité aux {MaxTechnicalDisplay} premières entrées." : "");
            CatalogEmptyText.Text = "Aucun contenu technique dans cette base.";
            CatalogEmptyText.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            foreach (var entry in shown)
            {
                var details = new List<string>();
                if (!string.IsNullOrWhiteSpace(entry.Title)) details.Add(entry.Title);
                details.Add($"ContentType={entry.ContentType}");
                if (!string.IsNullOrWhiteSpace(entry.MimeType)) details.Add(entry.MimeType);
                if (!string.IsNullOrWhiteSpace(entry.BookId)) details.Add($"BookID={entry.BookId}");
                details.Add(entry.Detail);
                details.Add(entry.ContentId);
                CatalogList.Items.Add(CreateListCard(
                    $"{StatusSymbol(entry.Status)} {KoboCatalogStatusText.ToFrench(entry.Status)}",
                    string.Join(" · ", details),
                    StatusColor(entry.Status)));
            }
            return;
        }

        IEnumerable<KoboCatalogBook> source = filter switch
        {
            1 => catalog.Books.Where(b => b.Status == KoboCatalogItemStatus.PresentOnDevice),
            2 => catalog.Books.Where(b => b.Status is KoboCatalogItemStatus.ReferenceWithoutLocalFile
                or KoboCatalogItemStatus.RemoteOrNotDownloaded),
            3 => catalog.Books.Where(b => b.Status == KoboCatalogItemStatus.FileMissing),
            4 => catalog.Books.Where(b => b.Status == KoboCatalogItemStatus.Unknown),
            _ => catalog.Books,
        };
        var list = source.ToList();

        CatalogFilterNoteText.Text = filter switch
        {
            1 => "Livres dont le fichier local référencé existe sur le volume, est lisible, non vide et au format EPUB/Kepub.",
            2 => "Entrées de catalogue sans emplacement fichier local : jamais comptées comme livres installés, jamais associées automatiquement à un EPUB local. Leur progression/métadonnées sont conservées.",
            3 => "Références file:// pointant vers un fichier absent du volume Kobo (ou introuvable à cet emplacement).",
            4 => "Entrées dont le statut ne peut pas être déterminé (chemin invalide, montage non résolu, extension inconnue, fichier illisible/vide…).",
            _ => "Toutes les entrées ContentType=6 (livres et références de catalogue). Les contenus techniques (ContentType=9/899) sont exclus et consultables via le filtre dédié.",
        };
        CatalogEmptyText.Text = filter switch
        {
            1 => "Aucun livre physiquement présent (fichier local confirmé) sur la liseuse.",
            2 => "Aucune référence sans fichier local.",
            3 => "Aucun fichier référencé introuvable.",
            4 => "Aucune entrée indéterminée.",
            _ => "Aucune entrée de livre dans la base de la liseuse.",
        };
        CatalogEmptyText.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        foreach (var book in list)
        {
            var details = new List<string>();
            details.Add($"[{book.StatusLabel}] {book.StatusDetail}");
            if (!string.IsNullOrWhiteSpace(book.LocalRelativePath))
                details.Add($"Fichier local : {book.LocalRelativePath}");
            if (book.Status == KoboCatalogItemStatus.PresentOnDevice)
                details.Add($"Format : {KoboCatalogStatusText.FormatLabel(book.Format)}");
            if (book.IsDownloaded is not null)
                details.Add($"IsDownloaded={(book.IsDownloaded.Value ? "true" : "false")}");
            if (!string.IsNullOrWhiteSpace(book.MimeType)) details.Add(book.MimeType);
            if (!string.IsNullOrWhiteSpace(book.DateCreated)) details.Add($"créé {book.DateCreated}");
            if (!string.IsNullOrWhiteSpace(book.Author)) details.Add(book.Author);
            if (!string.IsNullOrWhiteSpace(book.SeriesLabel)) details.Add(book.SeriesLabel);
            details.Add($"progression {book.PercentRead} %");
            details.Add(string.IsNullOrWhiteSpace(book.DateLastRead) ? "jamais lu" : $"dernière lecture {book.DateLastRead}");
            if (book.TimeSpentReading > 0) details.Add($"{book.TimeSpentReading} s de lecture");
            details.Add($"{book.AnnotationCount} annotation(s)");
            details.Add($"ContentType={book.ContentType}");
            details.Add(book.ContentId);

            CatalogList.Items.Add(CreateListCard(
                $"{StatusSymbol(book.Status)} {book.StatusLabel} — " +
                (string.IsNullOrWhiteSpace(book.Title) ? "(sans titre)" : book.Title),
                string.Join(" · ", details),
                StatusColor(book.Status)));
        }
    }

    private void PopulateComparison(KoboLibraryComparison comparison)
    {
        ComparisonList.Items.Clear();
        ComparisonSummaryText.Text =
            $"COMPARAISON — {comparison.Matched.Count} associé(s) physiquement présent(s) · " +
            $"{comparison.MatchedNonPhysicalList.Count} lien(s) vers entrée non physique · " +
            $"{comparison.LocalOnly.Count} local(aux) seul(s) · {comparison.DeviceOnly.Count} présent(s) seul(s) · " +
            $"{comparison.ReferenceOnlyList.Count} référence(s) seule(s) · " +
            $"{comparison.UncertainDeviceList.Count} incertain(s) · {comparison.Suggestions.Count} suggestion(s)";

        if (comparison.Matched.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"ASSOCIÉS À UN FICHIER PHYSIQUEMENT PRÉSENT ({comparison.Matched.Count})"));
            foreach (var match in comparison.Matched)
            {
                var p = match.Device;
                var extra = $"progression {p.PercentRead} %" +
                            (string.IsNullOrWhiteSpace(p.DateLastRead) ? "" : $" · lue le {p.DateLastRead}") +
                            (p.AnnotationCount > 0 ? $" · {p.AnnotationCount} annotation(s)" : "") +
                            (string.IsNullOrWhiteSpace(p.SeriesLabel) ? "" : $" · {p.SeriesLabel}") +
                            (string.IsNullOrWhiteSpace(p.LocalRelativePath) ? "" : $" · {p.LocalRelativePath}");
                ComparisonList.Items.Add(CreateListCard(
                    $"✓ {match.Local.Title}  ↔  {p.Title}",
                    extra,
                    "#82C99D"));
            }
        }

        if (comparison.MatchedNonPhysicalList.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"LIENS VERS ENTRÉES NON PHYSIQUES ({comparison.MatchedNonPhysicalList.Count}) — PAS DES EPUB INSTALLÉS"));
            foreach (var match in comparison.MatchedNonPhysicalList)
            {
                var d = match.Device;
                ComparisonList.Items.Add(CreateListCard(
                    $"⚠ {match.Local.Title}  ↔  {d.Title}",
                    $"{d.StatusLabel} — {d.StatusDetail} · {d.ContentId}",
                    "#E5C07B"));
            }
        }

        if (comparison.LocalOnly.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"LOCAUX SANS CORRESPONDANCE LIÉE ({comparison.LocalOnly.Count})"));
            foreach (var localOnly in comparison.LocalOnly)
            {
                var desc = localOnly.KnownLinkMissingOnDevice
                    ? $"Lien Kobo connu ({localOnly.Local.KoboContentId}) mais livre absent du catalogue actuel — lien conservé, à vérifier."
                    : "Aucune correspondance liée dans le catalogue actuel (le plan de préparation vérifie toute référence existante avant tout transfert).";
                ComparisonList.Items.Add(CreateListCard(
                    $"○ {localOnly.Local.Title}",
                    desc,
                    localOnly.KnownLinkMissingOnDevice ? "#E5C07B" : "#E7EAF0"));
            }
        }

        if (comparison.DeviceOnly.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"PRÉSENTS PHYSIQUEMENT SUR LA LISEUSE, NON ASSOCIÉS ({comparison.DeviceOnly.Count})"));
            foreach (var device in comparison.DeviceOnly)
            {
                var extra = $"{(string.IsNullOrWhiteSpace(device.Author) ? "auteur inconnu" : device.Author)} · progression {device.PercentRead} %" +
                            (string.IsNullOrWhiteSpace(device.DateLastRead) ? "" : $" · lue le {device.DateLastRead}") +
                            (device.AnnotationCount > 0 ? $" · {device.AnnotationCount} annotation(s)" : "") +
                            (string.IsNullOrWhiteSpace(device.LocalRelativePath) ? "" : $" · {device.LocalRelativePath}") +
                            $" · {device.ContentId}";
                ComparisonList.Items.Add(CreateListCard(
                    $"📱 {device.Title}",
                    extra,
                    "#8FD2FA"));
            }
        }

        if (comparison.ReferenceOnlyList.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"RÉFÉRENCES SANS FICHIER LOCAL ({comparison.ReferenceOnlyList.Count}) — NON INSTALLÉES"));
            foreach (var device in comparison.ReferenceOnlyList)
            {
                var extra = $"{device.StatusLabel} — {device.StatusDetail}" +
                            (device.IsDownloaded is not null ? $" · IsDownloaded={(device.IsDownloaded.Value ? "true" : "false")}" : "") +
                            $" · {device.ContentId}";
                ComparisonList.Items.Add(CreateListCard(
                    $"◌ {device.Title}",
                    extra,
                    "#E5C07B"));
            }
        }

        if (comparison.UncertainDeviceList.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"FICHIERS INTROUVABLES OU INDÉTERMINÉS ({comparison.UncertainDeviceList.Count})"));
            foreach (var device in comparison.UncertainDeviceList)
            {
                ComparisonList.Items.Add(CreateListCard(
                    $"? {device.Title}",
                    $"{device.StatusLabel} — {device.StatusDetail} · {device.ContentId}",
                    "#929BAA"));
            }
        }
    }

    private void PopulateTransfer(KoboTransferPlan plan)
    {
        TransferList.Items.Clear();
        TransferDisclaimerText.Text = plan.Disclaimer;
        TransferSummaryText.Text = plan.Items.Count == 0
            ? "Aucun écart à préparer : bibliothèque locale et liseuse sont cohérentes pour les livres associés."
            : $"PLAN DE PRÉPARATION — {plan.Items.Count} ÉLÉMENT(S) (LECTURE SEULE, AUCUNE EXÉCUTION)";

        foreach (var item in plan.Items)
        {
            var symbol = item.Kind switch
            {
                KoboTransferPlanner.KindMetadata => "✎",
                KoboTransferPlanner.KindLocalAbsent => "＋",
                KoboTransferPlanner.KindLinkMissing => "⚠",
                KoboTransferPlanner.KindDeviceOnly => "📱",
                KoboTransferPlanner.KindExistingCandidate => "≈",
                KoboTransferPlanner.KindReferenceCandidate => "◌",
                KoboTransferPlanner.KindNonPhysicalLink => "⚠",
                KoboTransferPlanner.KindDeviceReference => "◌",
                KoboTransferPlanner.KindDeviceUncertain => "?",
                _ => "•",
            };
            var color = item.Kind switch
            {
                KoboTransferPlanner.KindMetadata => "#8FD2FA",
                KoboTransferPlanner.KindLinkMissing => "#E5C07B",
                KoboTransferPlanner.KindDeviceOnly => "#929BAA",
                KoboTransferPlanner.KindExistingCandidate => "#8FD2FA",
                KoboTransferPlanner.KindReferenceCandidate => "#E5C07B",
                KoboTransferPlanner.KindNonPhysicalLink => "#E5C07B",
                KoboTransferPlanner.KindDeviceReference => "#E5C07B",
                KoboTransferPlanner.KindDeviceUncertain => "#929BAA",
                _ => "#E7EAF0",
            };
            var detail = item.Details.Count > 0 ? string.Join(" · ", item.Details) : "";
            TransferList.Items.Add(CreateListCard(
                $"{symbol} {item.Summary} — {item.LocalTitle}",
                detail,
                color));
        }
    }

    // ---- Sauvegardes PC -------------------------------------------------------

    private async void BackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (DeviceCombo.SelectedItem is not KoboDeviceInfo device)
        {
            MessageBox.Show(this,
                "Aucune liseuse Kobo détectée — branchez la liseuse avant de créer une sauvegarde.",
                "Liseuse introuvable", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SetBusy(true);
        KoboBackupResult backup;
        try
        {
            backup = await Task.Run(() => _sync.CreateVerifiedBackup(device));
        }
        catch (Exception ex)
        {
            backup = new KoboBackupResult(false, null, false, $"Échec inattendu de la sauvegarde : {ex.Message}");
        }
        finally
        {
            SetBusy(false);
        }

        ShowMessage(backup.Message, backup.Success ? "#82C99D" : "#E58A8A");
        BackupResultText.Text = backup.Message;
        BackupResultText.Foreground = CreateBrush(backup.Success ? "#82C99D" : "#E58A8A");
        RefreshBackups();
        RefreshHistory();
    }

    private void RefreshBackupsButton_Click(object sender, RoutedEventArgs e) => RefreshBackups();

    private void RefreshBackups()
    {
        BackupList.Items.Clear();
        _backupButtons.Clear();
        IReadOnlyList<KoboBackupEntry> entries;
        try
        {
            entries = _sync.GetBackups();
        }
        catch (Exception ex)
        {
            BackupsEmptyText.Text = $"Impossible de lire le dossier des sauvegardes : {ex.Message}";
            BackupsEmptyText.Visibility = Visibility.Visible;
            return;
        }

        BackupsEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BackupsEmptyText.Text = "Aucune sauvegarde trouvée dans le dossier. Le bouton « 💾 Sauvegarde vérifiée » en crée une copie datée et vérifiée.";

        foreach (var entry in entries)
        {
            var border = new Border
            {
                Background = CreateBrush("#1B2029"),
                BorderBrush = CreateBrush("#252B35"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
            };
            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var manifest = entry.ManifestPresent
                ? $"manifeste présent (DbVersion {entry.DbVersion}, intégrité {entry.IntegrityResult})"
                : "SANS manifeste — non vérifiée";
            var title = new TextBlock
            {
                Text = entry.FileName,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = CreateBrush("#E7EAF0"),
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = entry.Path,
            };
            var info = new TextBlock
            {
                Text = $"{FormatSize(entry.SizeBytes)} · {entry.LastWriteUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss} · {manifest}",
                FontSize = 11,
                Foreground = CreateBrush(entry.ManifestPresent ? "#82C99D" : "#E5C07B"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0),
            };
            var stack = new StackPanel();
            stack.Children.Add(title);
            stack.Children.Add(info);
            grid.Children.Add(stack);

            var verifyButton = new Button
            {
                Content = "Vérifier",
                Style = (Style)FindResource("SmallButton"),
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = entry.Path,
                ToolTip = "Vérifie manifeste, SHA-256 et intégrité SQLite sur une copie temporaire (original intact).",
            };
            verifyButton.Click += VerifyBackupButton_Click;
            _backupButtons.Add(verifyButton);
            Grid.SetColumn(verifyButton, 1);
            grid.Children.Add(verifyButton);

            var restoreButton = new Button
            {
                Content = "Tester la restauration",
                Style = (Style)FindResource("SmallButton"),
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Tag = entry.Path,
                ToolTip = "Vérifie puis restaure sur une copie temporaire PC et contrôle l'intégrité (ni l'original ni la liseuse ne sont modifiés).",
            };
            restoreButton.Click += RestoreTestBackupButton_Click;
            _backupButtons.Add(restoreButton);
            Grid.SetColumn(restoreButton, 2);
            grid.Children.Add(restoreButton);

            border.Child = grid;
            BackupList.Items.Add(border);
        }

        UpdateActionStates();
    }

    private async void VerifyBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        SetBusy(true);
        KoboBackupVerification result;
        try
        {
            result = await Task.Run(() => _sync.VerifyBackup(path));
        }
        catch (Exception ex)
        {
            result = new KoboBackupVerification(false, false, false, false, false,
                $"Vérification impossible : {ex.Message}", path);
        }
        finally
        {
            SetBusy(false);
        }
        ShowBackupResult(result, includeRestore: false);
        RefreshHistory();
    }

    private async void RestoreTestBackupButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        SetBusy(true);
        KoboBackupVerification result;
        try
        {
            result = await Task.Run(() => _sync.TestRestoreBackup(path));
        }
        catch (Exception ex)
        {
            result = new KoboBackupVerification(false, false, false, false, false,
                $"Test de restauration impossible : {ex.Message}", path);
        }
        finally
        {
            SetBusy(false);
        }
        ShowBackupResult(result, includeRestore: true);
        RefreshHistory();
    }

    private void ShowBackupResult(KoboBackupVerification result, bool includeRestore)
    {
        var ok = result.Exists && result.ManifestOk && result.IntegrityOk &&
                 (!includeRestore || result.RestoreTestOk);
        BackupResultText.Text = result.Message;
        BackupResultText.Foreground = CreateBrush(ok ? "#82C99D" : result.Exists ? "#E5C07B" : "#E58A8A");
    }

    // ---- Historique -----------------------------------------------------------

    private void RefreshHistory()
    {
        var database = new LibraryDatabase(_library.DatabasePath);
        var history = new KoboSyncHistoryService(database);

        HistoryList.Items.Clear();
        var entries = history.GetRecent(50);
        HistoryEmptyText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var entry in entries)
        {
            var symbol = entry.Status switch
            {
                "success" => "✓",
                "warning" => "⚠",
                _ => "✗",
            };
            var color = entry.Status switch
            {
                "success" => "#82C99D",
                "warning" => "#E5C07B",
                _ => "#E58A8A",
            };

            HistoryList.Items.Add(new TextBlock
            {
                Text = $"{symbol}  {FormatDate(entry.FinishedAt)}  ·  {entry.Mode}  ·  {entry.DeviceLabel}\n      {entry.Details}",
                FontSize = 11,
                Foreground = CreateBrush(color),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8),
            });
        }
    }

    // ---- Helpers d'affichage --------------------------------------------------

    private static string StatusSymbol(KoboCatalogItemStatus status) => status switch
    {
        KoboCatalogItemStatus.PresentOnDevice => "✓",
        KoboCatalogItemStatus.ReferenceWithoutLocalFile => "◌",
        KoboCatalogItemStatus.RemoteOrNotDownloaded => "○",
        KoboCatalogItemStatus.FileMissing => "✗",
        KoboCatalogItemStatus.Technical => "⚙",
        _ => "?",
    };

    private static string StatusColor(KoboCatalogItemStatus status) => status switch
    {
        KoboCatalogItemStatus.PresentOnDevice => "#82C99D",
        KoboCatalogItemStatus.ReferenceWithoutLocalFile => "#E5C07B",
        KoboCatalogItemStatus.RemoteOrNotDownloaded => "#E5A45B",
        KoboCatalogItemStatus.FileMissing => "#E58A8A",
        KoboCatalogItemStatus.Technical => "#929BAA",
        _ => "#8FD2FA",
    };

    private static TextBlock CreateSectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 10,
        FontWeight = FontWeights.Bold,
        Foreground = CreateBrush("#929BAA"),
        Margin = new Thickness(0, 10, 0, 6),
    };

    private static Border CreateListCard(string title, string details, string titleColor)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = CreateBrush(titleColor),
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrWhiteSpace(details))
        {
            stack.Children.Add(new TextBlock
            {
                Text = details,
                FontSize = 11,
                Foreground = CreateBrush("#929BAA"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 3, 0, 0),
            });
        }
        return new Border
        {
            Background = CreateBrush("#1B2029"),
            BorderBrush = CreateBrush("#252B35"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 7),
            Child = stack,
        };
    }

    private static string FormatSize(long bytes)
    {
        if (bytes >= 1024 * 1024)
            return $"{bytes / (1024.0 * 1024.0):0.0} Mo";
        if (bytes >= 1024)
            return $"{bytes / 1024.0:0.0} Ko";
        return $"{bytes} o";
    }

    private static string FormatDate(string iso) =>
        DateTime.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
            ? when.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")
            : iso;

    private static Brush CreateBrush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
}
