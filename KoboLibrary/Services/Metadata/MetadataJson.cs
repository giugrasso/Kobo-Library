using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace KoboLibrary.Services.Metadata;

/// <summary>
/// Lectures JSON tolérantes partagées par les fournisseurs de métadonnées
/// (chaîne absente/vide → null, tableau absent → liste vide) et création des
/// clients HTTP communs.
/// </summary>
internal static class MetadataJson
{
    public static string? ReadString(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.String)
            return null;

        var text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    public static IReadOnlyList<string> ReadStringArray(JsonElement parent, string property)
    {
        if (!parent.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Array)
            return [];

        return value.EnumerateArray()
            .Where(element => element.ValueKind == JsonValueKind.String)
            .Select(element => element.GetString()!)
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim())
            .ToList();
    }

    /// <summary>
    /// Passe une URL en https : Google Books renvoie ses miniatures en
    /// « http://books.google.com/... » alors que l'hôte sert déjà le https.
    /// Toute autre URL (dont les null) est retournée telle quelle. Fonction
    /// pure, testable sans réseau.
    /// </summary>
    public static string? UpgradeToHttps(string? url) =>
        url is not null && url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ? "https://" + url["http://".Length..]
            : url;

    public static HttpClient CreateHttp()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("KoboLibrary/1.0 (application de bureau personnelle)");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }
}