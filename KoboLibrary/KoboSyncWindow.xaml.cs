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
    private bool _busy;

    /// <summary>Le résultat de la dernière opération est à rafraîchir côté
    /// bibliothèque (badges ⟳ Kobo, liens établis).</summary>
    public event Action? SyncCompleted;

    public KoboSyncWindow(LibraryService library)
    {
        InitializeComponent();
        _library = library;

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

        var hasIssues = import.Warnings.Count > 0 || result.Conflicts.Count > 0;
        ResultText.Foreground = CreateBrush(hasIssues ? "#E5C07B" : "#82C99D");
        var text =
            $"Diagnostic réussi — {result.Device?.DisplayLabel}\n" +
            $"Schéma : {assessment.Family} (DbVersion {schema.DbVersion?.ToString() ?? "?"}), " +
            $"intégrité {(schema.IntegrityOk ? "ok" : "EN ÉCHEC")}, journal {schema.JournalMode}\n" +
            $"Importés : {import.ReadingStates} état(s) de lecture, {import.Annotations} annotation(s), " +
            $"{import.Words} mot(s) du dictionnaire\n" +
            $"Liens automatiques : {import.AutoLinks.Count}, suggestion(s) à vérifier : {import.Suggestions.Count}\n" +
            $"Catalogue liseuse : {catalog.Books.Count} livre(s) — associés {comparison.Matched.Count}, " +
            $"locaux seuls {comparison.LocalOnly.Count}, liseuse seule {comparison.DeviceOnly.Count}\n" +
            $"Préparation des transferts : {plan.Items.Count} élément(s) (lecture seule, aucune exécution)\n" +
            "Écritures sur la liseuse : refusées (phase lecture seule, DeviceWritesAllowed = false).";

        foreach (var warning in import.Warnings)
            text += $"\n⚠ {warning}";
        foreach (var warning in catalog.Warnings)
            text += $"\n⚠ {warning}";
        foreach (var conflict in result.Conflicts)
            text += $"\n⚖ Conflit — {conflict}";
        ShowMessage(text, hasIssues ? "#E5C07B" : "#82C99D");

        PopulateSuggestions(import);
        PopulateCatalog(catalog);
        PopulateComparison(comparison);
        PopulateTransfer(plan);
        UpdateActionStates();
    }

    private void ClearCatalogAndComparison()
    {
        CatalogList.Items.Clear();
        CatalogSummaryText.Text = "Aucun catalogue chargé.";
        ComparisonList.Items.Clear();
        ComparisonSummaryText.Text = "Aucune comparaison chargée.";
        TransferList.Items.Clear();
        TransferSummaryText.Text = "Aucun plan de préparation chargé.";
        TransferDisclaimerText.Text = KoboTransferPlanner.DisclaimerText;
    }

    private void PopulateSuggestions(KoboImportReport import)
    {
        SuggestionsList.Items.Clear();
        _suggestionButtons.Clear();

        // Suggestions de l'import + suggestions issues de la comparaison
        // (dédoublonnées par couple local → liseuse).
        var suggestions = import.Suggestions.ToList();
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

    private void PopulateCatalog(KoboCatalogReadResult catalog)
    {
        CatalogList.Items.Clear();
        CatalogSummaryText.Text = catalog.Books.Count == 0
            ? "Aucun livre trouvé sur la liseuse (table content vide ou inaccessible)."
            : $"CATALOGUE DE LA LISEUSE — {catalog.Books.Count} LIVRE(S)";
        foreach (var book in catalog.Books)
        {
            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(book.Author)) details.Add(book.Author);
            if (!string.IsNullOrWhiteSpace(book.SeriesLabel)) details.Add(book.SeriesLabel);
            details.Add($"progression {book.PercentRead} %");
            details.Add(string.IsNullOrWhiteSpace(book.DateLastRead) ? "jamais lu" : $"dernière lecture {book.DateLastRead}");
            if (book.TimeSpentReading > 0) details.Add($"{book.TimeSpentReading} s de lecture");
            details.Add($"{book.AnnotationCount} annotation(s)");
            details.Add(book.IsSideloaded ? "fichier sideloadé" : "bibliothèque Kobo");
            details.Add(book.ContentId);

            CatalogList.Items.Add(CreateListCard(
                string.IsNullOrWhiteSpace(book.Title) ? "(sans titre)" : book.Title,
                string.Join(" · ", details),
                "#E7EAF0"));
        }
    }

    private void PopulateComparison(KoboLibraryComparison comparison)
    {
        ComparisonList.Items.Clear();
        ComparisonSummaryText.Text =
            $"COMPARAISON — {comparison.Matched.Count} associé(s) · {comparison.LocalOnly.Count} local(aux) seul(s) · " +
            $"{comparison.DeviceOnly.Count} présent(s) uniquement sur la liseuse · {comparison.Suggestions.Count} suggestion(s)";

        if (comparison.Matched.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"ASSOCIÉS ({comparison.Matched.Count})"));
            foreach (var match in comparison.Matched)
            {
                var p = match.Device;
                var extra = $"progression {p.PercentRead} %" +
                            (string.IsNullOrWhiteSpace(p.DateLastRead) ? "" : $" · lue le {p.DateLastRead}") +
                            (p.AnnotationCount > 0 ? $" · {p.AnnotationCount} annotation(s)" : "") +
                            (string.IsNullOrWhiteSpace(p.SeriesLabel) ? "" : $" · {p.SeriesLabel}");
                ComparisonList.Items.Add(CreateListCard(
                    $"✓ {match.Local.Title}  ↔  {p.Title}",
                    extra,
                    "#82C99D"));
            }
        }

        if (comparison.LocalOnly.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"LOCAUX SANS CORRESPONDANCE ({comparison.LocalOnly.Count})"));
            foreach (var localOnly in comparison.LocalOnly)
            {
                var desc = localOnly.KnownLinkMissingOnDevice
                    ? $"Lien Kobo connu ({localOnly.Local.KoboContentId}) mais livre absent du catalogue actuel — lien conservé, à vérifier."
                    : "Aucune correspondance trouvée sur la liseuse (livre à transférer ou association manuelle).";
                ComparisonList.Items.Add(CreateListCard(
                    $"○ {localOnly.Local.Title}",
                    desc,
                    localOnly.KnownLinkMissingOnDevice ? "#E5C07B" : "#E7EAF0"));
            }
        }

        if (comparison.DeviceOnly.Count > 0)
        {
            ComparisonList.Items.Add(CreateSectionHeader($"PRÉSENTS UNIQUEMENT SUR LA LISEUSE ({comparison.DeviceOnly.Count})"));
            foreach (var device in comparison.DeviceOnly)
            {
                var extra = $"{(string.IsNullOrWhiteSpace(device.Author) ? "auteur inconnu" : device.Author)} · progression {device.PercentRead} %" +
                            (string.IsNullOrWhiteSpace(device.DateLastRead) ? "" : $" · lue le {device.DateLastRead}") +
                            (device.AnnotationCount > 0 ? $" · {device.AnnotationCount} annotation(s)" : "") +
                            $" · {device.ContentId}";
                ComparisonList.Items.Add(CreateListCard(
                    $"📱 {device.Title}",
                    extra,
                    "#8FD2FA"));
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
                _ => "•",
            };
            var color = item.Kind switch
            {
                KoboTransferPlanner.KindMetadata => "#8FD2FA",
                KoboTransferPlanner.KindLinkMissing => "#E5C07B",
                KoboTransferPlanner.KindDeviceOnly => "#929BAA",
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
