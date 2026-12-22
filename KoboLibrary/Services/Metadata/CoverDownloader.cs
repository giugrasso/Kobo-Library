using System.Net.Http;

namespace KoboLibrary.Services.Metadata;

/// <summary>Couverture téléchargée : octets bruts et type MIME annoncé (peut être null).</summary>
/// <param name="Data">Octets de l'image.</param>
/// <param name="ContentType">Type MIME annoncé par le serveur, ou null.</param>
public sealed record DownloadedCover(byte[] Data, string? ContentType);

/// <summary>
/// Télécharge l'image de couverture annoncée par un fournisseur de
/// métadonnées (URL renvoyée par l'API officielle : books.google.com,
/// covers.openlibrary.org…). Ne fait QUE le téléchargement : le nommage et
/// l'écriture dans le dossier Covers sont la responsabilité de
/// <c>LibraryService.SaveDownloadedCover</c>.
/// </summary>
public sealed class CoverDownloader
{
    /// <summary>Plafond de taille d'une image de couverture (10 Mo).</summary>
    public const long MaxImageBytes = 10 * 1024 * 1024;

    // Client statique partagé (comme les fournisseurs) : un HttpClient par
    // fenêtre de recherche n'était jamais disposé et accumulait les sockets.
    private static readonly HttpClient SharedHttp = CreateHttp();

    private readonly HttpClient _http;

    public CoverDownloader() => _http = SharedHttp;

    /// <summary>Constructeur de test : injecte le handler HTTP (aucun réseau).</summary>
    internal CoverDownloader(HttpMessageHandler handler) =>
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Télécharge l'image et retourne ses octets. Le schéma doit être
    /// http(s), la réponse un succès, le contenu une image non vide dans la
    /// limite de <see cref="MaxImageBytes"/>.
    /// </summary>
    public async Task<DownloadedCover> FetchAsync(string imageUrl, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(imageUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            throw new ArgumentException("URL de couverture invalide (http/https attendu).", nameof(imageUrl));

        using var response = await _http.GetAsync(uri, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"Téléchargement de la couverture refusé (HTTP {(int)response.StatusCode}).");

        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (contentType is not null && !contentType.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            throw new HttpRequestException($"La réponse n'est pas une image ({contentType}).");

        if (response.Content.Headers.ContentLength > MaxImageBytes)
            throw new HttpRequestException(
                $"Image trop volumineuse (max {MaxImageBytes / 1024 / 1024} Mo).");

        var data = await response.Content.ReadAsByteArrayAsync(cancellationToken);
        if (data.Length == 0)
            throw new HttpRequestException("La réponse est vide.");
        if (data.Length > MaxImageBytes)
            throw new HttpRequestException(
                $"Image trop volumineuse (max {MaxImageBytes / 1024 / 1024} Mo).");

        return new DownloadedCover(data, contentType);
    }

    private static HttpClient CreateHttp()
    {
        // Même client que les fournisseurs (User-Agent + délai 15 s) mais sans
        // l'en-tête Accept JSON : on attend une image.
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KoboLibrary/1.0 (application de bureau personnelle)");
        return http;
    }
}