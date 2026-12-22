using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KoboLibrary.Data;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Epub;
using KoboLibrary.Services.Kobo;

namespace KoboLibrary;

/// <summary>
/// Fenêtre de gestion de la liseuse Kobo : identification du périphérique,
/// diagnostic du schéma, import de la progression / signets / annotations /
/// mots, catalogue des livres de la liseuse, comparaison avec la bibliothèque
/// locale, préparation des transferts, synchronisation des métadonnées et
/// couvertures (livres nouveaux et déjà présents — writer de remplacement
/// contrôlé + EPUB + caches Kobo), sauvegardes PC, association manuelle locale
/// et historique. Les données de lecture restent en lecture seule. Toute la
/// logique SQLite sur la base de la liseuse passe par
/// <see cref="KoboSyncService"/> (l'interface n'exécute jamais de SQL sur la
/// liseuse).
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
    private string _lastDiagnosticReport = "";
    private bool _busy;
    private int _summaryGeneration;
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
        var hadCatalog = _lastCatalog is not null;
        // Toute actualisation (notamment après déconnexion/reconnexion) invalide
        // le catalogue précédent : la prochaine lecture doit être indépendante.
        _lastCatalog = null;
        _lastSyncedDevice = null;
        _devices.Clear();
        _devices.AddRange(_sync.DetectDevices());
        DeviceCombo.ItemsSource = null;
        DeviceCombo.ItemsSource = _devices;
        if (_devices.Count > 0)
        {
            var index = _devices.FindIndex(d => d.DatabasePath == previous);
            DeviceCombo.SelectedIndex = index >= 0 ? index : 0;
        }
        if (hadCatalog)
            ClearCatalogAndComparison();
        UpdateDeviceInfo();
        UpdateActionStates();
        RefreshSyncSummary();
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e) => RefreshDevices();

    private void DeviceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        var selected = DeviceCombo.SelectedItem as KoboDeviceInfo;
        if (_lastSyncedDevice is not null &&
            !string.Equals(selected?.DatabasePath, _lastSyncedDevice.DatabasePath, StringComparison.OrdinalIgnoreCase))
        {
            _lastCatalog = null;
            _lastSyncedDevice = null;
            ClearCatalogAndComparison();
        }
        UpdateDeviceInfo();
        UpdateActionStates();
        RefreshSyncSummary();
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
        try
        {
            await RunSyncAsync(device);
        }
        catch (Exception ex)
        {
            ShowUnexpectedError("le diagnostic", ex);
        }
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

        try
        {
            RefreshHistory();
            SyncCompleted?.Invoke();
        }
        catch (Exception ex)
        {
            ShowUnexpectedError("le rafraîchissement", ex);
        }
    }

    /// <summary>Affiche une erreur inattendue en français (jamais d'exception
    /// non gérée depuis un handler async void → pas de crash du dispatcher).</summary>
    private void ShowUnexpectedError(string context, Exception ex)
    {
        MessageBox.Show(this,
            $"Erreur inattendue pendant {context} :\n{ex.Message}",
            "Gestion de la liseuse Kobo", MessageBoxButton.OK, MessageBoxImage.Error);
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
            $"Catalogue liseuse — livres physiquement présents : {catalog.PhysicalCount} " +
            "(fichiers réels sur le volume, hors .kobo — source du comptage) · " +
            $"indexés dans la base Kobo (reconnus Nickel) : {catalog.MatchedCount} · " +
            $"non indexés (intégration Nickel non encore constatée) : {catalog.UnindexedCount} · " +
            $"entrées orphelines sans fichier physique : {catalog.OrphanedCount} " +
            $"(dont {catalog.MissingFileCount} fichier(s) introuvable(s), {catalog.UnknownBookCount} indéterminé(s)) · " +
            $"références distantes/sans chemin : {catalog.RemoteCount} " +
            $"(dont {catalog.RemoteOrNotDownloadedCount} indiquée(s) non téléchargée(s)) · " +
            $"contenus techniques exclus : {catalog.Technical.Count}\n" +
            $"Comparaison : associés {comparison.Matched.Count}, liens non physiques {comparison.MatchedNonPhysicalList.Count}, " +
            $"locaux seuls {comparison.LocalOnly.Count}, présents seuls {comparison.DeviceOnly.Count}, " +
            $"références seules {comparison.ReferenceOnlyList.Count}, incertains {comparison.UncertainDeviceList.Count}\n" +
            $"Préparation des transferts : {plan.Items.Count} élément(s) (lecture seule, aucune exécution)\n" +
            "Métadonnées/couvertures : synchronisables via le writer de remplacement contrôlé (sauvegarde vérifiée) ; " +
            "données de lecture (progression, ReadStatus, annotations, mots) en lecture seule.";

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
        _lastDiagnosticReport = result.Device is null
            ? ""
            : KoboCatalogDiagnostic.BuildReport(result.Device, catalog);
        DiagnosticTextBox.Text = _lastDiagnosticReport;
        DiagnosticSummaryText.Text = result.Device is null
            ? "Rapport indisponible."
            : $"Rapport lecture seule — {result.Device.DisplayLabel} : {catalog.PhysicalCount} fichier(s) physique(s) réel(s), " +
              $"{catalog.Books.Count} entrée(s) ContentType=6 dans la base, " +
              $"{catalog.MatchedCount} correspondance(s) base ↔ fichier, " +
              $"{catalog.UnindexedCount} fichier(s) non indexé(s), " +
              $"{catalog.OrphanedCount} entrée(s) orpheline(s), {catalog.RemoteCount} référence(s) distante(s).";
        RenderCatalog();
        PopulateComparison(comparison);
        PopulateTransfer(plan);
        RefreshSyncSummary();
        UpdateActionStates();
    }

    private void ClearCatalogAndComparison()
    {
        _lastCatalog = null;
        _lastDiagnosticReport = "";
        DiagnosticTextBox.Text = "";
        DiagnosticSummaryText.Text =
            "Lancez « Diagnostic + import » pour générer le rapport lecture seule comparant fichiers physiques, base Kobo et reconnaissance Nickel.";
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

    private void SaveDiagnosticButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_lastDiagnosticReport))
        {
            MessageBox.Show(this,
                "Aucun rapport disponible : lancez d'abord « Diagnostic + import ».",
                "Diagnostic Kobo", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            AddExtension = true,
            DefaultExt = ".txt",
            FileName = $"KoboLibrary-diagnostic-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
            Filter = "Rapport texte (*.txt)|*.txt|Tous les fichiers (*.*)|*.*",
            Title = "Enregistrer le rapport de diagnostic",
        };
        if (dialog.ShowDialog(this) != true)
            return;
        try
        {
            File.WriteAllText(dialog.FileName, _lastDiagnosticReport, new UTF8Encoding(false));
            MessageBox.Show(this, $"Rapport de diagnostic enregistré :\n{dialog.FileName}",
                "Diagnostic Kobo", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, $"Enregistrement impossible : {ex.Message}",
                "Diagnostic Kobo", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    // ---- Synchronisation physique (envoi de fichiers, lecture seule) --------

    private KoboPlacementPlan BuildPlan(IReadOnlyList<Book> books, KoboCatalogReadResult catalog, KoboDeviceInfo device)
        => _sync.BuildSyncPlan(books, catalog, device);

    /// <summary>Résumé de synchronisation : le plan (empreintes SHA-256 et
    /// structurelles de tous les livres locaux et fichiers de la liseuse) est
    /// calculé HORS thread UI — sur une collection USB, le calcul synchrone
    /// gelait la fenêtre plusieurs secondes. Une génération invalide les
    /// résultats devenus périmés (changement de liseuse ou de catalogue).</summary>
    private async void RefreshSyncSummary()
    {
        var generation = ++_summaryGeneration;
        if (DeviceCombo.SelectedItem is not KoboDeviceInfo device)
        {
            SyncSummaryText.Text =
                $"Sélection : {_selectedBooks.Count} livre(s). Aucune liseuse détectée — synchronisation indisponible.";
            return;
        }
        var catalog = _lastCatalog;
        var selectedCount = _selectedBooks.Count;
        try
        {
            var text = await Task.Run(() =>
            {
                var secondPassPending = false;
                try
                {
                    secondPassPending =
                        _library.Settings.Get(SettingsRepository.KoboSyncSecondPassPending) == "1";
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                    or Microsoft.Data.Sqlite.SqliteException)
                {
                    // Réglage local indisponible : pas de rappel.
                }
                var pendingPrefix = secondPassPending
                    ? "⚠ UNE SECONDE PASSE EST REQUISE : des fichiers/EPUB ont été modifiés. Débranchez la liseuse, " +
                      "laissez l'import Nickel se terminer, ÉTEIGNEZ COMPLÈTEMENT la liseuse puis RALLUMEZ-LA, " +
                      "rebranchez, puis relancez « Synchroniser » pour réappliquer séries et métadonnées de base " +
                      "(aucun EPUB ne sera modifié).\n"
                    : "";
                var localBooks = _library.Books.GetAll();
                if (catalog is null)
                {
                    return pendingPrefix +
                           $"Livres locaux : {localBooks.Count} · Sélection : {selectedCount} livre(s). " +
                           "Catalogue physique de la liseuse non chargé — lancez « Diagnostic + import » puis choisissez une synchronisation.";
                }
                var plan = BuildPlan(localBooks, catalog, device);
                var indexedPhysicalCount = catalog.MatchedBooks
                    .Select(m => Path.GetFullPath(m.PhysicalBook.FullPath))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();
                return pendingPrefix +
                    $"Livres locaux : {localBooks.Count} · Livres physiquement présents sur la Kobo : {catalog.PhysicalCount} " +
                    $"(fichiers réels hors .kobo ; indexés dans la base Kobo / reconnus Nickel : {indexedPhysicalCount} · " +
                    $"non indexés, intégration Nickel non encore constatée : {catalog.UnindexedCount})\n" +
                    $"Nouveaux livres à envoyer : {plan.NewCount} · Livres déjà présents : {plan.AlreadyPresentCount} " +
                    $"(identiques binaire {plan.AlreadyPresentBinaryCount}, contenu identique {plan.AlreadyPresentStructuralCount}) · " +
                    $"Livres probablement identiques : {plan.ProbableMatchCount} · Conflits : {plan.ConflictCount} · " +
                    $"Ambigus : {plan.AmbiguousCount} · Impossibles : {plan.ImpossibleCount} · Sélection : {selectedCount} livre(s)\n" +
                    $"Entrées SQL sans fichier physique (orphelines : {catalog.OrphanedCount}, distantes : {catalog.RemoteCount}) : " +
                    "jamais comptées comme livres physiques et jamais bloquantes pour l'envoi. Les nouveaux livres sont copiés " +
                    "dans KoboLibrary ; pour tous (y compris les livres déjà présents), la synchronisation met à jour les " +
                    "métadonnées et couvertures locales via le writer de remplacement contrôlé et les fichiers EPUB/caches " +
                    "de couverture — jamais de déplacement ni de suppression, données de lecture jamais modifiées.";
            });
            if (generation != _summaryGeneration)
                return; // un rafraîchissement plus récent a pris le relais
            SyncSummaryText.Text = text;
        }
        catch (Exception ex)
        {
            if (generation == _summaryGeneration)
                SyncSummaryText.Text = $"Résumé de synchronisation indisponible : {ex.Message}";
        }
    }

    private async void SyncSelectionButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunFileSyncAsync(_selectedBooks.ToList());
        }
        catch (Exception ex)
        {
            ShowUnexpectedError("la synchronisation", ex);
        }
    }

    private async void SyncAllButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await RunFileSyncAsync(_library.Books.GetAll().ToList());
        }
        catch (Exception ex)
        {
            ShowUnexpectedError("la synchronisation", ex);
        }
    }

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

        // Relecture indépendante systématique juste avant de construire le plan :
        // après copie ou reconnexion USB, aucune ancienne lecture n'est réutilisée.
        SetBusy(true);
        KoboPlacementPlan plan;
        KoboMetadataUpdatePlan metaPlan;
        try
        {
            var refresh = await Task.Run(() => _sync.RunReadOnlySync(device));
            if (refresh.Success && refresh.Catalog is not null)
            {
                _lastCatalog = refresh.Catalog;
                _lastSyncedDevice = refresh.Device;
                ShowSyncResult(refresh);
            }
            else
            {
                MessageBox.Show(this,
                    "Impossible de lire le catalogue physique de la liseuse :\n" + refresh.Message,
                    "Synchronisation", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // Plan (empreintes de tous les livres locaux et fichiers de la
            // liseuse) hors thread UI : sur USB, le calcul synchrone gelait la fenêtre.
            // Les objets sont relus depuis la base locale : le diagnostic vient
            // d'actualiser les liens KoboContentId (identité binaire incluse).
            var catalog = refresh.Catalog;
            var requestedIds = books.Select(b => b.Id).ToHashSet();
            var freshBooks = await Task.Run(() =>
                _library.Books.GetAll().Where(b => requestedIds.Contains(b.Id)).ToList());
            plan = await Task.Run(() => _sync.BuildSyncPlan(freshBooks, catalog, device));
            metaPlan = await Task.Run(() => _sync.BuildMetadataUpdatePlan(device, freshBooks, catalog));
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Échec inattendu de la synchronisation :\n{ex.Message}",
                "Synchronisation", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        finally
        {
            SetBusy(false);
        }

        SyncResultText.Text = "";
        SyncProgressBar.Value = 0;

        var recap =
            $"Récapitulatif — {books.Count} livre(s) :\n" +
            $"  Nouveaux fichiers à copier : {plan.NewCount}\n" +
            $"  Métadonnées base Kobo à mettre à jour (livres déjà présents) : {metaPlan.MetadataUpdateCount}\n" +
            $"  EPUB (métadonnées + couverture intégrées) à mettre à jour : {metaPlan.EpubUpdateCount}\n" +
            $"  Couvertures (cache Kobo) à mettre à jour : {metaPlan.CoverUpdateCount}\n" +
            $"  Livres déjà présents (binaire) : {plan.AlreadyPresentBinaryCount}\n" +
            $"  Contenus identiques (structurel) : {plan.AlreadyPresentStructuralCount}\n" +
            $"  Livres probablement identiques : {plan.ProbableMatchCount}\n" +
            $"  Ambigus : {plan.AmbiguousCount}\n" +
            $"  Conflits : {plan.ConflictCount}\n" +
            $"  Impossibles : {plan.ImpossibleCount}\n\n" +
            "Les nouveaux livres sont copiés dans KoboLibrary puis leurs métadonnées/couverture y sont intégrées. " +
            "Pour les livres déjà présents : les métadonnées bibliographiques de la base Kobo sont mises à jour par le " +
            "writer de remplacement contrôlé (sauvegarde vérifiée obligatoire), les métadonnées et la couverture sont " +
            "intégrées dans l'EPUB de la liseuse (original sauvegardé sur le PC) et les caches de couverture Kobo sont " +
            "mis à jour. Les données de lecture, annotations et progression ne sont jamais modifiées ; aucun livre " +
            "n'est déplacé ni supprimé. Les références SQL orphelines ou distantes ne bloquent aucun envoi.";
        if (metaPlan.Warnings.Count > 0)
            recap += "\n\nAvertissements : " + string.Join(" ; ", metaPlan.Warnings);

        var metadataOnlyPass = plan.NewCount == 0 && metaPlan.EpubUpdateCount == 0 &&
                               metaPlan.CoverUpdateCount == 0 && metaPlan.MetadataUpdateCount > 0;
        if (metadataOnlyPass)
            recap += "\n\nType : mise à jour des métadonnées de la base Kobo uniquement " +
                     "(séries/auteurs) — aucun fichier ni EPUB modifié, donc pas de réimport Kobo.";
        else if (plan.NewCount > 0 || metaPlan.EpubUpdateCount > 0 || metaPlan.CoverUpdateCount > 0)
            recap += "\n\nAprès cette synchronisation : débranchez la liseuse, laissez l'import Nickel se terminer, " +
                     "ÉTEIGNEZ COMPLÈTEMENT la liseuse puis RALLUMEZ-LA, rebranchez puis relancez « Synchroniser » " +
                     "une seconde fois (mise à jour base uniquement) pour réappliquer séries et métadonnées de base " +
                     "que Nickel réinitialise.";

        if (plan.NewCount == 0 && metaPlan.ActionableCount == 0)
        {
            SyncSummaryText.Text = recap;
            MessageBox.Show(this, recap + "\n\nAucun nouveau fichier ni métadonnée/couverture à synchroniser.",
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
            KoboFileSyncResult? fileResult = null;
            KoboMetadataSyncResult? metaResult = null;
            var epubChangedCount = 0;
            if (plan.NewCount > 0)
            {
                fileResult = await Task.Run(() => _sync.SynchronizeBooks(plan, device, progress));
                if (fileResult.CopiedCount > 0)
                    epubChangedCount += fileResult.CopiedCount;
                var summary = fileResult.FailedCount == 0
                    ? $"Copie terminée : {fileResult.CopiedCount} fichier(s) copié(s) et vérifié(s) (taille + SHA-256), aucun échec. " +
                      "Intégration Nickel non encore constatée — déconnectez/rebranchez la liseuse puis relancez « Diagnostic + import »."
                    : $"Copie terminée avec {fileResult.FailedCount} échec(s) sur {fileResult.Items.Count} tentative(s). " +
                      "Intégration Nickel non encore constatée pour les fichiers non copiés.";
                SyncResultText.Text += "\n" + summary + "\n";
                foreach (var item in fileResult.Items)
                {
                    if (!item.Success)
                        SyncResultText.Text += $"  ✗ « {item.Book.Title} » — échec de copie : {item.Message}\n";
                    else if (item.Kind == KoboPlacementKind.NewToSend)
                        SyncResultText.Text += $"  ✓ « {item.Book.Title} » — {item.OutcomeLabel} " +
                                               $"(SHA-256 {item.Sha256}, {item.SizeBytes} octets)\n";
                    else
                        SyncResultText.Text += $"  • « {item.Book.Title} » — {item.OutcomeLabel}\n";
                }

                // Intègre métadonnées locales + couverture dans les nouveaux
                // EPUB avant le scan Nickel (aucune base/cache à ce stade).
                var embedItems = fileResult.Items;
                var embedResult = await Task.Run(() => _sync.EmbedMetadataInNewFiles(embedItems));
                if (embedResult.EpubUpdatedCount > 0)
                    epubChangedCount += embedResult.EpubUpdatedCount;
                if (embedResult.Items.Count > 0)
                {
                    SyncResultText.Text +=
                        $"\nMétadonnées/couverture intégrées aux nouveaux EPUB : " +
                        $"{embedResult.EpubUpdatedCount} mis à jour, {embedResult.FailedCount} échec(s).\n";
                    foreach (var item in embedResult.Items)
                        SyncResultText.Text +=
                            $"  {(item.Success ? "✓" : "✗")} « {item.Title} » — {item.Message}\n";
                }
            }
            else
            {
                SyncResultText.Text += "Aucun nouveau fichier à copier.\n";
            }

            if (metaPlan.ActionableCount > 0)
            {
                SyncProgressBar.Value = 0;
                SyncResultText.Text += "\nMise à jour des métadonnées et couvertures des livres déjà présents :\n";
                var metaProgress = new Progress<KoboMetadataSyncProgress>(p =>
                {
                    SyncProgressBar.Value = p.Total == 0 ? 0 : p.Index * 100.0 / p.Total;
                    SyncResultText.Text += $"{p.Index}/{p.Total} « {p.Title} » — {p.Status}\n";
                });
                metaResult = await Task.Run(() =>
                    _sync.SynchronizeMetadataAndCovers(device, metaPlan, metaProgress));
                if (metaResult.EpubUpdatedCount > 0)
                    epubChangedCount += metaResult.EpubUpdatedCount;
                SyncResultText.Text +=
                    $"Métadonnées/couvertures : {metaResult.SuccessCount} livre(s) traité(s) — " +
                    $"{metaResult.MetadataUpdatedCount} base Kobo, {metaResult.EpubUpdatedCount} EPUB, " +
                    $"{metaResult.CoverUpdatedCount} couverture(s), {metaResult.FailedCount} échec(s).\n";
                foreach (var item in metaResult.Items)
                    SyncResultText.Text +=
                        $"  {(item.Success ? "✓" : "✗")} « {item.Title} » — {item.Message}\n";
            }

            // Drapeau de seconde passe : une modification d'EPUB/fichier déclenche
            // un réimport Nickel qui réinitialise les séries (SeriesID etc.) ;
            // la seconde synchronisation (base uniquement) les réapplique.
            try
            {
                if (epubChangedCount > 0)
                {
                    _library.Settings.Set(SettingsRepository.KoboSyncSecondPassPending, "1");
                    SyncResultText.Text +=
                        "\n⚠ IMPORTANT — Des fichiers/EPUB ont été modifiés : débranchez la liseuse, laissez " +
                        "l'import Nickel se terminer complètement, ÉTEIGNEZ COMPLÈTEMENT la liseuse puis RALLUMEZ-LA, " +
                        "rebranchez, puis relancez « Synchroniser ». Cette seconde passe réappliquera séries et " +
                        "métadonnées de base sans modifier les EPUB.\n";
                }
                else if (metaResult is { FailedCount: 0, EpubUpdatedCount: 0 } && metaPlan.ActionableCount > 0)
                {
                    _library.Settings.Delete(SettingsRepository.KoboSyncSecondPassPending);
                    SyncResultText.Text +=
                        "\n✓ Seconde passe effectuée (base uniquement) : les séries et métadonnées de base sont " +
                        "réappliquées sans réimport Nickel.\n";
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or Microsoft.Data.Sqlite.SqliteException)
            {
                // Réglage local indisponible : le rappel affiché dans le résultat suffit.
            }

            // Relecture indépendante immédiate du volume (lecture seule) pour
            // montrer les fichiers copiés comme présents physiquement et non
            // encore indexés dans KoboReader.sqlite — jamais « intégrés Nickel ».
            try
            {
                var refreshed = await Task.Run(() => _sync.RunReadOnlySync(device));
                if (refreshed.Success && refreshed.Catalog is not null)
                    ShowSyncResult(refreshed);
                else
                    _lastCatalog = null;
            }
            catch
            {
                _lastCatalog = null;
            }
            RefreshHistory();
            RefreshSyncSummary();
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

        var matchedByPath = catalog.MatchedBooks
            .GroupBy(m => Path.GetFullPath(m.PhysicalBook.FullPath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
        var matchedPhysicalCount = matchedByPath.Count;
        var duplicateMatchedCount = matchedByPath.Count(kv => kv.Value.Count > 1);

        CatalogSummaryText.Text =
            $"LIVRES PHYSIQUEMENT PRÉSENTS SUR LA LISEUSE : {catalog.PhysicalCount} " +
            "(fichiers réels énumérés sur le volume, hors .kobo — source unique du comptage)\n" +
            $"Indexés dans la base Kobo (reconnus Nickel) : {matchedPhysicalCount} fichier(s) / {catalog.MatchedCount} entrée(s)" +
            (duplicateMatchedCount > 0 ? $" — ⚠ {duplicateMatchedCount} doublon(s) de base" : "") +
            $"  ·  Non indexés (intégration Nickel non encore constatée) : {catalog.UnindexedCount}\n" +
            $"Entrées orphelines sans fichier physique : {catalog.OrphanedCount}  ·  " +
            $"Références distantes / sans fichier local : {catalog.RemoteCount}  ·  " +
            $"Contenus techniques exclus : {catalog.Technical.Count}";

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

        CatalogFilterNoteText.Text = filter switch
        {
            0 => "Fichiers EPUB/KEPUB réellement énumérés sur le volume (hors .kobo). Chaque fichier n'est compté qu'une fois ; l'intégration Nickel est indiquée séparément (entrée ContentType=6 correspondante).",
            1 => "Correspondances entre une entrée de la base Kobo (ContentType=6) et un fichier physique réellement présent (reconnus/indexés par Nickel).",
            2 => "Fichiers physiquement présents sur le volume mais sans entrée correspondante dans KoboReader.sqlite : copie vérifiée, intégration Nickel non encore constatée.",
            3 => "Entrées ContentType=6 avec chemin fichier mais aucun fichier physique correspondant (références obsolètes) — jamais comptées comme livres physiques, ne bloquent aucun envoi.",
            4 => "Références ContentType=6 sans chemin fichier (UUID distant/non téléchargé) — jamais comptées comme livres physiques, ne bloquent aucun envoi.",
            _ => "",
        };
        CatalogEmptyText.Text = filter switch
        {
            0 => "Aucun fichier EPUB/KEPUB physiquement présent sur la liseuse (hors .kobo).",
            1 => "Aucune entrée de la base Kobo ne correspond à un fichier physique présent.",
            2 => "Aucun fichier physique non indexé : tous les fichiers présents sont référencés dans la base Kobo (ou aucun fichier).",
            3 => "Aucune entrée orpheline dans la base Kobo.",
            4 => "Aucune référence distante ou sans fichier local.",
            _ => "",
        };

        switch (filter)
        {
            case 0:
                foreach (var physical in catalog.PhysicalBooks)
                {
                    matchedByPath.TryGetValue(Path.GetFullPath(physical.FullPath), out var matches);
                    var indexed = matches is { Count: > 0 };
                    var color = indexed ? "#82C99D" : "#E5C07B";
                    var title = indexed
                        ? $"✓ {physical.FileName} — indexé dans la base Kobo (reconnu Nickel)"
                        : $"○ {physical.FileName} — non indexé dans la base Kobo (intégration Nickel non encore constatée)";
                    CatalogList.Items.Add(CreateListCard(
                        title,
                        FormatPhysicalDetails(physical, matches, indexed),
                        color));
                }
                break;

            case 1:
                foreach (var match in catalog.MatchedBooks)
                {
                    var book = match.DatabaseBook;
                    var details = new List<string>
                    {
                        $"Fichier physique : {match.PhysicalBook.RelativePath}",
                        $"{FormatSize(match.PhysicalBook.SizeBytes)} · SHA-256 {match.PhysicalBook.BinarySha256}",
                        "Indexé dans la base Kobo (reconnu Nickel)",
                    };
                    AppendDatabaseBookDetails(details, book);
                    CatalogList.Items.Add(CreateListCard(
                        $"✓ {book.Title} — fichier présent sur la liseuse",
                        string.Join(" · ", details),
                        "#82C99D"));
                }
                break;

            case 2:
                foreach (var physical in catalog.UnindexedFiles)
                {
                    CatalogList.Items.Add(CreateListCard(
                        $"○ {physical.FileName} — intégration Nickel non encore constatée",
                        FormatPhysicalDetails(physical, null, indexed: false),
                        "#E5C07B"));
                }
                break;

            case 3:
                foreach (var book in catalog.OrphanedEntries)
                    AddDatabaseBookCard(book);
                break;

            case 4:
                foreach (var book in catalog.RemoteBooks)
                    AddDatabaseBookCard(book);
                break;
        }

        CatalogEmptyText.Visibility = CatalogList.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static string FormatPhysicalDetails(
        KoboPhysicalBook physical,
        IReadOnlyList<KoboMatchedCatalogBook>? matches,
        bool indexed)
    {
        var details = new List<string>
        {
            $"Chemin : {physical.RelativePath}",
            $"{FormatSize(physical.SizeBytes)} ({physical.SizeBytes} octets) · extension {physical.Extension} · " +
            (physical.Readable ? "lisible" : "illisible"),
            $"SHA-256 : {physical.BinarySha256}",
        };
        if (physical.Fingerprint is null)
        {
            details.Add("empreinte EPUB indisponible (archive illisible ou non EPUB)");
        }
        else
        {
            details.Add($"empreinte structurelle {physical.Fingerprint.StructuralSha256[..12]}… · " +
                        $"textuelle {physical.Fingerprint.TextSha256[..12]}… " +
                        $"({physical.Fingerprint.ChapterCount} chapitre(s), {physical.Fingerprint.ResourceCount} ressource(s))");
        }
        if (indexed && matches is not null)
        {
            details.Add("Base Kobo : " + string.Join(" ; ",
                matches.Select(m => $"« {m.DatabaseBook.Title} » ({m.DatabaseBook.ContentId})")));
            if (matches.Count > 1)
                details.Add($"⚠ {matches.Count} entrées de la base pointent vers ce même fichier (pas de double comptage physique)");
        }
        else
        {
            details.Add("Non référencé dans KoboReader.sqlite : copie présente sur le volume, intégration Nickel non encore constatée");
        }
        return string.Join(" · ", details);
    }

    private static void AppendDatabaseBookDetails(List<string> details, KoboCatalogBook book)
    {
        details.Add($"[{book.StatusLabel}] {book.StatusDetail}");
        if (!string.IsNullOrWhiteSpace(book.LocalRelativePath))
            details.Add($"Chemin fichier : {book.LocalRelativePath}");
        if (book.Status == KoboCatalogItemStatus.PresentOnDevice)
            details.Add($"Format : {KoboCatalogStatusText.FormatLabel(book.Format)}");
        if (book.IsDownloaded is not null)
            details.Add($"IsDownloaded={(book.IsDownloaded.Value ? "true" : "false")}");
        if (!string.IsNullOrWhiteSpace(book.MimeType)) details.Add(book.MimeType);
        if (!string.IsNullOrWhiteSpace(book.Author)) details.Add(book.Author);
        if (!string.IsNullOrWhiteSpace(book.SeriesLabel)) details.Add(book.SeriesLabel);
        if (book.PercentRead > 0 || !string.IsNullOrWhiteSpace(book.DateLastRead))
            details.Add($"progression {book.PercentRead} %");
        if (!string.IsNullOrWhiteSpace(book.DateLastRead)) details.Add($"dernière lecture {book.DateLastRead}");
        if (book.AnnotationCount > 0) details.Add($"{book.AnnotationCount} annotation(s)");
        if (!string.IsNullOrWhiteSpace(book.Isbn)) details.Add($"ISBN {book.Isbn}");
        details.Add($"ContentType={book.ContentType}");
        details.Add(book.ContentId);
    }

    private void AddDatabaseBookCard(KoboCatalogBook book)
    {
        var details = new List<string>();
        AppendDatabaseBookDetails(details, book);
        CatalogList.Items.Add(CreateListCard(
            $"{StatusSymbol(book.Status)} {book.StatusLabel} — " +
            (string.IsNullOrWhiteSpace(book.Title) ? "(sans titre)" : book.Title),
            string.Join(" · ", details),
            StatusColor(book.Status)));
    }

    private void PopulateComparison(KoboLibraryComparison comparison)
    {
        ComparisonList.Items.Clear();
        ComparisonSummaryText.Text =
            $"COMPARAISON bibliothèque locale ↔ base Kobo (livres indexés reconnus Nickel) — " +
            $"{comparison.Matched.Count} associé(s) physiquement présent(s) · " +
            $"{comparison.MatchedNonPhysicalList.Count} lien(s) vers entrée non physique · " +
            $"{comparison.LocalOnly.Count} local(aux) seul(s) · {comparison.DeviceOnly.Count} présent(s) seul(s) · " +
            $"{comparison.ReferenceOnlyList.Count} référence(s) seule(s) · " +
            $"{comparison.UncertainDeviceList.Count} incertain(s) · {comparison.Suggestions.Count} suggestion(s). " +
            "Les fichiers physiques non encore indexés dans la base figurent dans l'onglet Catalogue liseuse et sont pris en compte par la synchronisation.";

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
        TransferDisclaimerText.Text = plan.Disclaimer +
            " Plan indicatif basé sur la base Kobo : la synchronisation de fichiers (« Tout synchroniser ») " +
            "utilise uniquement les fichiers physiques réels et n'est jamais bloquée par une entrée SQL obsolète ou distante.";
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
        try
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or Microsoft.Data.Sqlite.SqliteException)
        {
            HistoryList.Items.Clear();
            HistoryEmptyText.Text = $"Historique indisponible : {ex.Message}";
            HistoryEmptyText.Visibility = Visibility.Visible;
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
