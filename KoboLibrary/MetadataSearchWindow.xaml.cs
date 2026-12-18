using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KoboLibrary.Models;
using KoboLibrary.Services;
using KoboLibrary.Services.Metadata;

namespace KoboLibrary;

/// <summary>
/// Recherche de métadonnées chez les fournisseurs officiels (Google Books,
/// Open Library). Le résultat sélectionné est renvoyé à la fiche ouvrage,
/// qui remplit ses champs — l'utilisateur valide ensuite avec « Enregistrer ».
/// Chaque résultat affiche un aperçu de la couverture annoncée par le
/// fournisseur (chargée en arrière-plan ; voir MetadataResultRow). La
/// couverture peut être téléchargée dans la bibliothèque (« 🖼 Couverture ») ;
/// elle n'est appliquée à l'ouvrage que si le même résultat est ensuite
/// validé par « Appliquer ».
/// Règle projet : seul le titre/ISBN est envoyé, jamais le fichier EPUB.
/// </summary>
public partial class MetadataSearchWindow : Window
{
    private readonly MetadataSearchService _searchService;
    private readonly LibraryService _library;
    private readonly CoverDownloader _coverDownloader = new();

    /// <summary>Résultat pour lequel la couverture a été téléchargée (null si aucun).</summary>
    private MetadataMatch? _downloadedFor;
    private string? _downloadedCoverPath;

    /// <summary>Résultat sélectionné, renseigné quand la fenêtre se valide (DialogResult = true).</summary>
    public MetadataMatch? SelectedMatch { get; private set; }

    /// <summary>
    /// Chemin de la couverture téléchargée pour le résultat sélectionné au
    /// moment de valider, ou null si aucune couverture n'a été téléchargée
    /// pour ce résultat.
    /// </summary>
    public string? SelectedCoverPath => ReferenceEquals(_downloadedFor, SelectedMatch) ? _downloadedCoverPath : null;

    public MetadataSearchWindow(string initialQuery, MetadataSearchService searchService, LibraryService library)
    {
        InitializeComponent();
        _searchService = searchService;
        _library = library;
        QueryBuilder.Text = initialQuery;
        QueryBuilder.SelectAll();
        StatusText.Text = "Saisis un titre, un auteur ou un ISBN, puis clique « Rechercher ».";
    }

    private async void SearchButton_Click(object sender, RoutedEventArgs e)
    {
        var query = QueryBuilder.Text.Trim();
        if (query.Length == 0)
        {
            StatusText.Text = "Saisis un titre, un auteur ou un ISBN.";
            QueryBuilder.Focus();
            return;
        }

        SetSearching(true);
        try
        {
            var result = await _searchService.SearchAsync(query);

            // Chaque résultat devient une ligne avec sa vignette : l'aperçu de
            // la couverture annoncée se charge en arrière-plan (MetadataResultRow).
            var rows = new List<MetadataResultRow>(result.Matches.Count);
            foreach (var match in result.Matches)
                rows.Add(new MetadataResultRow(match));
            ResultsList.ItemsSource = rows;

            // Bilan ligne par ligne : ce que chaque fournisseur a réellement
            // renvoyé (résultats ou erreur), pas seulement un compte global.
            var lines = result.PerProvider.Select(status => status.Error is null
                ? $"✓ {status.ProviderName} : {status.MatchCount} résultat(s)"
                : $"⚠ {status.ProviderName} : {status.Error}");

            StatusText.Text = result.Matches.Count > 0
                ? $"{result.Matches.Count} résultat(s) — sélectionne-le puis clique « Appliquer ».\n{string.Join("\n", lines)}"
                : $"Aucun résultat.\n{string.Join("\n", lines)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Erreur inattendue :\n{ex.Message}";
        }
        finally
        {
            SetSearching(false);
        }
    }

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var match = (ResultsList.SelectedItem as MetadataResultRow)?.Match;
        ApplyButton.IsEnabled = match is not null;
        DownloadCoverButton.IsEnabled = match?.CoverImageUrl is not null;
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is MetadataResultRow row)
            ApplySelection(row.Match);
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is MetadataResultRow row)
            ApplySelection(row.Match);
    }

    /// <summary>
    /// Télécharge la couverture du résultat sélectionné et l'enregistre dans
    /// le dossier Covers de la bibliothèque (jamais d'écrasement : renommage
    /// automatique). L'ouvrage n'est pas modifié tant que « Appliquer » n'est
    /// pas cliqué sur le même résultat.
    /// </summary>
    private async void DownloadCoverButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is not MetadataResultRow row || row.Match.CoverImageUrl is null)
            return;
        var match = row.Match;

        DownloadCoverButton.IsEnabled = false;
        DownloadCoverButton.Content = "Téléchargement…";
        try
        {
            var cover = await _coverDownloader.FetchAsync(match.CoverImageUrl);
            _downloadedCoverPath = _library.SaveDownloadedCover(
                cover.Data, cover.ContentType, match.Title ?? "couverture");
            _downloadedFor = match;

            StatusText.Text = $"✓ Couverture téléchargée pour « {match.Title} » — " +
                              "elle sera appliquée à l'ouvrage si tu valides ce résultat (« Appliquer »).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Échec du téléchargement de la couverture :\n{ex.Message}";
        }
        finally
        {
            DownloadCoverButton.Content = "🖼  Couverture";
            DownloadCoverButton.IsEnabled = (ResultsList.SelectedItem as MetadataResultRow)?.Match.CoverImageUrl is not null;
        }
    }

    private void ApplySelection(MetadataMatch match)
    {
        SelectedMatch = match;
        DialogResult = true;
        Close();
    }

    private void SetSearching(bool searching)
    {
        SearchButton.IsEnabled = !searching;
        QueryBuilder.IsEnabled = !searching;
        SearchButton.Content = searching ? "Recherche en cours…" : "Rechercher";

        if (searching)
        {
            ResultsList.ItemsSource = null;
            ApplyButton.IsEnabled = false;
            DownloadCoverButton.IsEnabled = false;
            StatusText.Text = "Recherche en cours chez Google Books et Open Library…";
        }
    }
}