using System.Windows;
using KoboLibrary.Data;
using KoboLibrary.Services.Metadata;

namespace KoboLibrary;

/// <summary>
/// Paramètres de l'application : clé API Google Books, enregistrée en clair
/// dans la base SQLite de la bibliothèque (table Settings) — même modèle de
/// menace qu'une variable d'environnement Windows. La clé est lue à chaque
/// ouverture de la recherche de métadonnées ; la clé de la base prime sur la
/// variable d'environnement <see cref="GoogleBooksProvider.ApiKeyEnvironmentVariable"/>.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly SettingsRepository _settings;

    public SettingsWindow(SettingsRepository settings)
    {
        InitializeComponent();
        _settings = settings;
        ApiKeyBox.Text = _settings.Get(SettingsRepository.GoogleBooksApiKey) ?? "";
        RefreshStatus();
    }

    /// <summary>Indique d'où proviendra la clé lors de la prochaine recherche.</summary>
    private void RefreshStatus()
    {
        var hasStored = !string.IsNullOrWhiteSpace(
            _settings.Get(SettingsRepository.GoogleBooksApiKey));
        var hasEnvironment = !string.IsNullOrWhiteSpace(
            Environment.GetEnvironmentVariable(GoogleBooksProvider.ApiKeyEnvironmentVariable));

        StatusText.Text = hasStored
            ? "✓ Une clé Google Books est enregistrée dans la base de la bibliothèque."
            : hasEnvironment
                ? $"ℹ Aucune clé dans la base — la variable d'environnement {GoogleBooksProvider.ApiKeyEnvironmentVariable} est utilisée."
                : "Aucune clé configurée : Google Books répondra « 429 » (quota anonyme épuisé). Open Library fonctionne sans clé.";
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var key = ApiKeyBox.Text.Trim();
        if (key.Length == 0)
        {
            MessageBox.Show(this,
                "Saisis une clé API, ou clique « Effacer » pour retirer la clé enregistrée.",
                "Champ manquant", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            _settings.Set(SettingsRepository.GoogleBooksApiKey, key);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Impossible d'enregistrer la clé :\n{ex.Message}",
                "Erreur d'enregistrement", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        DialogResult = true;
        Close();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _settings.Delete(SettingsRepository.GoogleBooksApiKey);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this,
                $"Impossible d'effacer la clé :\n{ex.Message}",
                "Erreur", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        ApiKeyBox.Text = "";
        RefreshStatus();
    }
}