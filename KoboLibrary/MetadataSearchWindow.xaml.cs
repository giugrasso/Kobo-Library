using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using KoboLibrary.Models;
using KoboLibrary.Services.Metadata;

namespace KoboLibrary;

/// <summary>
/// Recherche de métadonnées chez les fournisseurs officiels (Google Books,
/// Open Library). Le résultat sélectionné est renvoyé à la fiche ouvrage,
/// qui remplit ses champs — l'utilisateur valide ensuite avec « Enregistrer ».
/// Règle projet : seul le titre/ISBN est envoyé, jamais le fichier EPUB.
/// </summary>
public partial class MetadataSearchWindow : Window
{
    private readonly MetadataSearchService _searchService;

    /// <summary>Résultat sélectionné, renseigné quand la fenêtre se valide (DialogResult = true).</summary>
    public MetadataMatch? SelectedMatch { get; private set; }

    public MetadataSearchWindow(string initialQuery, MetadataSearchService searchService)
    {
        InitializeComponent();
        _searchService = searchService;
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
            ResultsList.ItemsSource = result.Matches;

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

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ApplyButton.IsEnabled = ResultsList.SelectedItem is MetadataMatch;

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultsList.SelectedItem is MetadataMatch match)
            ApplySelection(match);
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (ResultsList.SelectedItem is MetadataMatch match)
            ApplySelection(match);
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
            StatusText.Text = "Recherche en cours chez Google Books et Open Library…";
        }
    }
}