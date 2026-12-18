using System.Net.Http;
using System.Text.Json;
using KoboLibrary.Models;

namespace KoboLibrary.Services.Metadata;

/// <summary>
/// API Google Books (officielle, sans clé pour un usage personnel — quota
/// quotidien par adresse IP). Règle projet : seul le titre ou l'ISBN est
/// envoyé en texte de recherche, jamais le fichier EPUB.
/// </summary>
public sealed class GoogleBooksProvider : IMetadataProvider
{
    public const string ProviderName = "Google Books";
    private const string Endpoint = "https://www.googleapis.com/books/v1/volumes";

    // Client statique partagé (pas d'épuisement de sockets), délai de 15 s.
    private static readonly HttpClient Http = MetadataJson.CreateHttp();

    public string Name => ProviderName;

    public async Task<IReadOnlyList<MetadataMatch>> SearchAsync(string query, CancellationToken cancellationToken = default)
    {
        var url = BuildSearchUrl(query);
        using var response = await Http.GetAsync(url, cancellationToken);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(cancellationToken);
        return ParseSearchResults(json);
    }

    /// <summary>Construit l'URL de recherche ; une requête « ISBN-like » devient « isbn:… ».</summary>
    public static string BuildSearchUrl(string query)
    {
        var term = MetadataQuery.IsIsbnLike(query)
            ? $"isbn:{MetadataQuery.CompactIsbn(query)}"
            : query.Trim();

        return $"{Endpoint}?q={Uri.EscapeDataString(term)}&maxResults=20";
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
                Isbn = ReadIsbn(volumeInfo)
            });
        }

        return matches;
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