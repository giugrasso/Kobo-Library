using System.Net;
using System.Net.Http;
using System.Text.Json;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Metadata;

/// <summary>
/// API de recherche Open Library (officielle, sans clé). Le paramètre « fields »
/// allège la réponse. La recherche ne renvoie pas de description : elle reste
/// null. Règle projet : seul le titre ou l'ISBN est envoyé, jamais le fichier EPUB.
/// </summary>
public sealed class OpenLibraryProvider : IMetadataProvider
{
    public const string ProviderName = "Open Library";
    private const string Endpoint = "https://openlibrary.org/search.json";
    private const string CoverEndpoint = "https://covers.openlibrary.org/b/id";
    private const string Fields = "key,title,author_name,first_publish_year,publisher,isbn,language,cover_i";

    private static readonly HttpClient Http = MetadataJson.CreateHttp();

    public string Name => ProviderName;

    public async Task<IReadOnlyList<MetadataMatch>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var url = BuildSearchUrl(query);
        using var response = await Http.GetAsync(url, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(DescribeHttpError(response.StatusCode));

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        try
        {
            return ParseSearchResults(json);
        }
        catch (JsonException ex)
        {
            throw new HttpRequestException("Réponse d'Open Library illisible (JSON invalide).", ex);
        }
    }

    /// <summary>Message d'erreur français pour les codes HTTP d'Open Library
    /// (fonction pure, testable sans réseau) — jamais le message anglais brut
    /// de EnsureSuccessStatusCode à l'écran.</summary>
    public static string DescribeHttpError(HttpStatusCode statusCode) => statusCode switch
    {
        HttpStatusCode.TooManyRequests =>
            "Trop de requêtes (429) : Open Library limite temporairement les appels — réessaie plus tard.",
        HttpStatusCode.Forbidden => "Accès refusé (403) par Open Library.",
        HttpStatusCode.NotFound => "Ressource introuvable (404) sur Open Library.",
        HttpStatusCode.ServiceUnavailable => "Open Library est temporairement indisponible (503).",
        _ when (int)statusCode >= 500 =>
            $"Erreur du serveur Open Library ({(int)statusCode}) — réessaie plus tard.",
        _ => $"Erreur HTTP {(int)statusCode} lors de la requête Open Library.",
    };

    /// <summary>Construit l'URL de recherche ; une requête « ISBN-like » devient « isbn:… ».</summary>
    public static string BuildSearchUrl(string query)
    {
        var term = MetadataQuery.IsIsbnLike(query)
            ? $"isbn:{MetadataQuery.CompactIsbn(query)}"
            : query.Trim();

        return $"{Endpoint}?q={Uri.EscapeDataString(term)}&limit=20&fields={Fields}";
    }

    /// <summary>Parse la réponse de l'API (« docs[] »). Fonction pure, testable sans réseau.</summary>
    public static IReadOnlyList<MetadataMatch> ParseSearchResults(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("docs", out var docs)
            || docs.ValueKind != JsonValueKind.Array)
            return [];

        var matches = new List<MetadataMatch>();
        foreach (var doc in docs.EnumerateArray())
        {
            matches.Add(new MetadataMatch
            {
                Provider = ProviderName,
                Title = MetadataJson.ReadString(doc, "title"),
                Authors = MetadataJson.ReadStringArray(doc, "author_name"),
                Publisher = MetadataJson.ReadStringArray(doc, "publisher").FirstOrDefault(),
                PublishedDate = ReadYear(doc),
                Language = MetadataJson.ReadStringArray(doc, "language").FirstOrDefault(),
                Isbn = ReadIsbn(doc),
                CoverImageUrl = BuildCoverUrl(doc)
            });
        }

        return matches;
    }

    /// <summary>
    /// URL de la couverture Open Library (taille « M ») à partir de
    /// l'identifiant « cover_i » du document. Null si le document n'annonce
    /// pas de couverture. Fonction pure, testable sans réseau.
    /// </summary>
    public static string? BuildCoverUrl(JsonElement doc)
    {
        if (!doc.TryGetProperty("cover_i", out var value) || value.ValueKind != JsonValueKind.Number)
            return null;

        var id = value.GetInt64();
        return id > 0 ? $"{CoverEndpoint}/{id}-M.jpg" : null;
    }

    private static string? ReadYear(JsonElement doc)
    {
        if (!doc.TryGetProperty("first_publish_year", out var value) || value.ValueKind != JsonValueKind.Number)
            return null;

        var year = value.GetInt32();
        return year > 0 ? year.ToString() : null;
    }

    /// <summary>Un ISBN-13 valide (13 chiffres) est préféré, sinon le premier ISBN déclaré.</summary>
    private static string? ReadIsbn(JsonElement doc)
    {
        if (!doc.TryGetProperty("isbn", out var isbn) || isbn.ValueKind != JsonValueKind.Array)
            return null;

        string? first = null;
        foreach (var element in isbn.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.String)
                continue;

            var value = element.GetString();
            if (string.IsNullOrWhiteSpace(value))
                continue;

            value = value.Trim();
            first ??= value;
            if (value.Length == 13 && value.All(char.IsDigit))
                return value;
        }

        return first;
    }
}