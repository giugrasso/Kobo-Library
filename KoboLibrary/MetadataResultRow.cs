using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using KoboLibrary.Models;

namespace KoboLibrary;

/// <summary>
/// Une ligne de la liste des résultats de recherche de métadonnées : le
/// résultat fournisseur, plus l'aperçu de la couverture qu'il annonce.
/// L'aperçu est téléchargé en arrière-plan dès la création de la ligne ;
/// tout échec (URL hors http/https, réponse HTTP en erreur, image illisible,
/// réseau coupé) laisse simplement la vignette vide — le glyphe « 🖼 » de
/// repli reste affiché.
///
/// On télécharge soi-même les octets (HttpClient) plutôt que de confier
/// l'<c>UriSource</c> à WPF : un échec de téléchargement différé d'un
/// BitmapImage alimenté par UriSource remonte comme exception non gérée du
/// dispatcher, et BitmapImage n'expose aucun événement public pour le
/// neutraliser (vérifié par le compilateur : aucun membre « InitFailed »).
/// </summary>
public sealed class MetadataResultRow : INotifyPropertyChanged
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    public MetadataResultRow(MetadataMatch match)
    {
        ArgumentNullException.ThrowIfNull(match);
        Match = match;

        // Fire-and-forget : la ligne s'affiche immédiatement avec le glyphe
        // de repli, l'aperçu arrive en arrière-plan. LoadCoverAsync (void)
        // avale toute erreur — rien à attendre ni à surveiller.
        LoadCoverAsync(match.CoverImageUrl);
    }

    /// <summary>Le résultat fournisseur tel que renvoyé par les API.</summary>
    public MetadataMatch Match { get; }

    private ImageSource? _cover;

    /// <summary>
    /// Aperçu de la couverture (fichier figé, partageable entre vignettes),
    /// ou null tant qu'il n'est pas chargé — ou si le chargement a échoué.
    /// </summary>
    public ImageSource? Cover
    {
        get => _cover;
        private set
        {
            if (ReferenceEquals(_cover, value))
                return;
            _cover = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Cover)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Seuls les schémas http/https sont téléchargés (jamais file:, ftp:…).
    /// Fonction pure, testable.
    /// </summary>
    public static bool IsPreviewableCoverUrl(string? url) =>
        !string.IsNullOrWhiteSpace(url)
        && Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// Télécharge la couverture annoncée et la décode depuis les octets
    /// (CacheOption.OnLoad : décodage immédiat, flux libérable ensuite).
    /// Toute erreur est avalée — la vignette reste au glyphe de repli.
    /// Démarré depuis le thread UI, la suite revient sur ce thread pour
    /// setter la propriété notifiée.
    /// </summary>
    private async void LoadCoverAsync(string? url)
    {
        if (!IsPreviewableCoverUrl(url))
            return; // rejet synchrone : aucune requête émise

        try
        {
            using var response = await Http.GetAsync(url!, HttpCompletionOption.ResponseHeadersRead);
            if (!response.IsSuccessStatusCode)
                return;

            var bytes = await response.Content.ReadAsByteArrayAsync();

            var image = new BitmapImage();
            using (var stream = new MemoryStream(bytes))
            {
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
            }
            image.Freeze();
            Cover = image;
        }
        catch
        {
            // Réseau coupé, délai dépassé, HTTP en erreur, image illisible… :
            // un aperçu manquant ne doit jamais gêner la liste des résultats.
        }
    }
}