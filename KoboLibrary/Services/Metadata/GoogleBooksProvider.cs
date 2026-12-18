using System.Net;
using System.Net.Http;
using System.Text.Json;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Metadata;

/// <summary>
/// API Google Books (officielle). L'accès anonyme est aujourd'hui très bridé
/// par Google (429 « quota épuisé », souvent dès la première requête) : une
/// clé API personnelle gratuite (Google Cloud Console → Books API) lève cette
/// limite. Elle est optionnelle, saisie dans la fenêtre Paramètres (stockée
/// dans la base SQLite) ou, en repli, dans la variable d'environnement
/// <see cref="ApiKeyEnvironmentVariable"/>.
/// Règle projet : seul le titre ou l'ISBN est envoyé en texte de recherche,
/// jamais le fichier EPUB ; la clé n'est envoyée qu'à googleapis.com.
/// </summary>
public sealed class GoogleBooksProvider : IMetadataProvider
{
    public const string ProviderName = "Google Books";

    /// <summary>Variable d'environnement optionnelle contenant la clé API Google Books
    /// (repli si aucune clé n'est enregistrée dans la base).</summary>
    public const string ApiKeyEnvironmentVariable = "KOBO_LIBRARY_GOOGLE_BOOKS_API_KEY";

    private const string Endpoint = "https://www.googleapis.com/books/v1/volumes";

    // Client statique partagé (pas d'épuisement de sockets), délai de 15 s.
    private static readonly HttpClient Http = MetadataJson.CreateHttp();

    private readonly string? _apiKey;

    public GoogleBooksProvider()
        : this(Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable))
    {
    }

    public GoogleBooksProvider(string? apiKey) =>
        _apiKey = string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();

    /// <summary>
    /// Résout la clé API à utiliser : la clé enregistrée dans la base
    /// (fenêtre Paramètres) prime sur la variable d'environnement. Fonction
    /// pure — les deux sources sont passées en paramètres, testable sans état.
    /// Retourne null si aucune des deux ne fournit de clé.
    /// </summary>
    public static string? ResolveApiKey(string? storedApiKey, string? environmentApiKey)
    {
        if (!string.IsNullOrWhiteSpace(storedApiKey))
            return storedApiKey.Trim();
        if (!string.IsNullOrWhiteSpace(environmentApiKey))
            return environmentApiKey.Trim();
        return null;
    }

    /// <summary>Indique si une clé API est configurée (affiché dans l'interface).</summary>
    public bool HasApiKey => _apiKey is not null;

    public string Name => ProviderName;

    public async Task<IReadOnlyList<MetadataMatch>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var url = BuildSearchUrl(query, _apiKey);
        using var response = await Http.GetAsync(url, cancellationToken);

        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(DescribeHttpError(response.StatusCode, ReadRetryAfterSeconds(response)));

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseSearchResults(json);
    }

    /// <summary>
    /// Construit l'URL de recherche ; une requête « ISBN-like » devient « isbn:… ».
    /// La clé API (si fournie) est ajoutée en paramètre « key ».
    /// </summary>
    public static string BuildSearchUrl(string query, string? apiKey = null)
    {
        var term = MetadataQuery.IsIsbnLike(query)
            ? $"isbn:{MetadataQuery.CompactIsbn(query)}"
            : query.Trim();

        var url = $"{Endpoint}?q={Uri.EscapeDataString(term)}&maxResults=20";
        if (!string.IsNullOrWhiteSpace(apiKey))
            url += $"&key={Uri.EscapeDataString(apiKey!)}";
        return url;
    }

    /// <summary>
    /// Message d'erreur français pour les codes HTTP des fournisseurs.
    /// Fonction pure, testable sans réseau. Le 429 Google Books (quota anonyme
    /// épuisé) renvoie vers la clé API personnelle ; le délai « Retry-After »
    /// annoncé par le serveur est mentionné quand il existe.
    /// </summary>
    public static string DescribeHttpError(HttpStatusCode statusCode, int? retryAfterSeconds = null)
    {
        if ((int)statusCode == 429)
        {
            var retry = retryAfterSeconds is > 0
                ? $" Réessaie dans {retryAfterSeconds} seconde(s)."
                : "";
            return $"Trop de requêtes (429) : quota Google Books épuisé.{retry} " +
                   "Une clé API personnelle gratuite lève cette limite : « ⚙ Paramètres » dans l'application.";
        }

        if (statusCode == HttpStatusCode.Forbidden)
            return "Accès refusé (403) : vérifie la clé API Google Books configurée.";

        if (statusCode == HttpStatusCode.BadRequest)
            return "Requête refusée (400) : clé API invalide ou recherche mal formée.";

        return $"Erreur HTTP {(int)statusCode}.";
    }

    private static int? ReadRetryAfterSeconds(HttpResponseMessage response)
    {
        var delta = response.Headers.RetryAfter?.Delta;
        return delta is null ? null : (int)Math.Ceiling(delta.Value.TotalSeconds);
    }

    /// <summary>Parse la réponse de l'API (« items[].volumeInfo »). Fonction pure, testable sans réseau.</summary>
    public static IReadOnlyList<MetadataMatch> ParseSearchResults(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("items", out var items)
            || items.ValueKind != JsonValueKind.Array)
            return [];

        var matches = new List<MetadataMatch>();
        foreach (var item in items.EnumerateArray())
        {
            if (!item.TryGetProperty("volumeInfo", out var volumeInfo))
                continue;

            matches.Add(new MetadataMatch
            {
                Provider = ProviderName,
                Title = MetadataJson.ReadString(volumeInfo, "title"),
                Authors = MetadataJson.ReadStringArray(volumeInfo, "authors"),
                Publisher = MetadataJson.ReadString(volumeInfo, "publisher"),
                PublishedDate = MetadataJson.ReadString(volumeInfo, "publishedDate"),
                Description = MetadataJson.ReadString(volumeInfo, "description"),
                Language = MetadataJson.ReadString(volumeInfo, "language"),
                Isbn = ReadIsbn(volumeInfo),
                CoverImageUrl = ReadCoverUrl(volumeInfo)
            });
        }

        return matches;
    }

    /// <summary>
    /// URL de couverture la plus grande annoncée par « imageLinks »
    /// (large &gt; medium &gt; thumbnail), passée en https. Fonction pure.
    /// </summary>
    private static string? ReadCoverUrl(JsonElement volumeInfo)
    {
        if (!volumeInfo.TryGetProperty("imageLinks", out var imageLinks)
            || imageLinks.ValueKind != JsonValueKind.Object)
            return null;

        foreach (var key in new[] { "large", "medium", "thumbnail" })
        {
            var url = MetadataJson.ReadString(imageLinks, key);
            if (url is not null)
                return MetadataJson.UpgradeToHttps(url);
        }

        return null;
    }

    /// <summary>ISBN-13 préféré, puis ISBN-10, puis aucun identifiant connu.</summary>
    private static string? ReadIsbn(JsonElement volumeInfo)
    {
        if (!volumeInfo.TryGetProperty("industryIdentifiers", out var identifiers)
            || identifiers.ValueKind != JsonValueKind.Array)
            return null;

        string? isbn10 = null;
        foreach (var identifier in identifiers.EnumerateArray())
        {
            if (identifier.ValueKind != JsonValueKind.Object)
                continue;

            var type = MetadataJson.ReadString(identifier, "type");
            var value = MetadataJson.ReadString(identifier, "identifier");
            if (value is null)
                continue;

            if (string.Equals(type, "ISBN_13", StringComparison.OrdinalIgnoreCase))
                return value;
            if (string.Equals(type, "ISBN_10", StringComparison.OrdinalIgnoreCase))
                isbn10 ??= value;
        }

        return isbn10;
    }
}