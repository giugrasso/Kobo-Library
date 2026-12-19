using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using KoboLibrary.Data;
using KoboLibrary.Services;
using KoboLibrary.Services.Kobo;

namespace KoboLibrary;

/// <summary>
/// Fenêtre de synchronisation Kobo — phase LECTURE SEULE : diagnostic du
/// schéma, import de la progression / signets / annotations / mots, sauvegarde
/// vérifiée, historique. Toute la logique SQLite sur la base de la liseuse
/// passe par <see cref="KoboSyncService"/> (l'interface n'exécute jamais de
/// SQL sur la liseuse).
/// </summary>
public partial class KoboSyncWindow : Window
{
    private readonly LibraryService _library;
    private readonly KoboSyncService _sync;
    private readonly List<KoboDeviceInfo> _devices = new();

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
        _sync = new KoboSyncService(
            new KoboDeviceDetector(),
            connections,
            inspector,
            new KoboSchemaAdapter(),
            new KoboBackupService(connections),
            new KoboReadingDataImporter(connections, inspector),
            new KoboSyncRepository(database),
            new KoboSyncHistoryService(database),
            library);

        RefreshDevices();
        RefreshHistory();
    }

    private void RefreshDevices()
    {
        _devices.Clear();
        _devices.AddRange(_sync.DetectDevices());
        DeviceCombo.ItemsSource = null;
        DeviceCombo.ItemsSource = _devices;
        if (_devices.Count > 0)
            DeviceCombo.SelectedIndex = 0;
    }

    private void RefreshDevicesButton_Click(object sender, RoutedEventArgs e) => RefreshDevices();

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

        SetBusy(true);
        try
        {
            // Inspection + import hors thread UI : la lecture USB peut douter.
            var result = await Task.Run(() => _sync.RunReadOnlySync(device));
            ShowSyncResult(result);
        }
        finally
        {
            SetBusy(false);
        }

        RefreshHistory();
        SyncCompleted?.Invoke();
    }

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
        try
        {
            var backup = await Task.Run(() => _sync.CreateVerifiedBackup(device));
            ResultText.Text = backup.Message;
            ResultText.Foreground = CreateBrush(backup.Success ? "#82C99D" : "#E58A8A");
        }
        finally
        {
            SetBusy(false);
        }

        RefreshHistory();
    }

    private void ShowSyncResult(KoboSyncResult result)
    {
        if (result.Success)
        {
            var schema = result.Schema!;
            var assessment = result.Assessment!;
            var import = result.Import!;

            ResultText.Foreground = CreateBrush("#82C99D");
            ResultText.Text =
                $"Diagnostic réussi — {result.Device?.DisplayLabel}\n" +
                $"Schéma : {assessment.Family} (DbVersion {schema.DbVersion?.ToString() ?? "?"}), " +
                $"intégrité {(schema.IntegrityOk ? "ok" : "EN ÉCHEC")}, journal {schema.JournalMode}\n" +
                $"Importés : {import.ReadingStates} état(s) de lecture, {import.Annotations} annotation(s), " +
                $"{import.Words} mot(s) du dictionnaire\n" +
                $"Liens automatique(s) : {import.AutoLinks.Count}, suggestion(s) à vérifier : {import.Suggestions.Count}\n" +
                $"Écritures sur la liseuse : refusées (phase lecture seule).";

            foreach (var warning in import.Warnings)
                ResultText.Text += $"\n⚠ {warning}";

            // Conflits détectés (jamais résolus automatiquement — aucune
            // valeur n'a été écrasée sans règle de résolution fiable).
            foreach (var conflict in result.Conflicts)
                ResultText.Text += $"\n⚖ Conflit — {conflict}";

            // Suggestions d'association incertaines (jamais appliquées automatiquement).
            SuggestionsList.Items.Clear();
            foreach (var suggestion in import.Suggestions)
            {
                SuggestionsList.Items.Add(new TextBlock
                {
                    Text = $"« {suggestion.LocalTitle} » ↔ « {suggestion.DeviceTitle} » — score {suggestion.Score} : {suggestion.Reason}",
                    FontSize = 11,
                    Foreground = CreateBrush("#8FD2FA"),
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 0, 4),
                });
            }
        }
        else
        {
            ResultText.Foreground = CreateBrush("#E58A8A");
            ResultText.Text = result.Message;
            SuggestionsList.Items.Clear();
        }
    }

    private void RefreshHistory()
    {
        var database = new LibraryDatabase(_library.DatabasePath);
        var history = new KoboSyncHistoryService(database);

        HistoryList.Items.Clear();
        foreach (var entry in history.GetRecent(50))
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

    private static string FormatDate(string iso) =>
        DateTime.TryParse(iso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
            ? when.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss")
            : iso;

    private void SetBusy(bool busy)
    {
        SyncButton.IsEnabled = !busy;
        BackupButton.IsEnabled = !busy;
        RefreshDevicesButton.IsEnabled = !busy;
        DeviceCombo.IsEnabled = !busy;
    }

    private static Brush CreateBrush(string hex) => (Brush)new BrushConverter().ConvertFromString(hex)!;
}
