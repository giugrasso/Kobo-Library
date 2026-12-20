using System.IO;

namespace KoboLibrary.Services.Kobo;

/// <summary>Identité matérielle/logicielle lue dans <c>.kobo\version</c> de la
/// liseuse (lecture simple du fichier, aucune ouverture SQLite). Champs vides
/// si le fichier est absent ou illisible — ils restent informatifs et ne
/// bloquent jamais la lecture seule.</summary>
public sealed record KoboDeviceIdentityInfo(
    string SerialNumber,
    string FirmwareVersion,
    string FirmwareBuild);

/// <summary>
/// Parseur PUR du fichier <c>.kobo\version</c> : aucune E/S, testable. Le
/// format observé/attendu est une ligne de champs séparés par des virgules
/// (série appareil, version firmware, build, …) ; les jetons ressemblant à des
/// versions (<c>x.y.z</c>) sont interprétés comme firmware puis build, le
/// premier jeton alphanumérique non-version comme numéro de série. En cas de
/// format inattendu, les champs restent vides plutôt que d'inventer une
/// valeur.
/// </summary>
public static class KoboDeviceIdentityParser
{
    public static KoboDeviceIdentityInfo ParseVersionFile(string? content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new KoboDeviceIdentityInfo("", "", "");

        var tokens = content.Split(
            [',', ';', '\t', '\r', '\n', ' '],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        var versions = new List<string>();
        string? serial = null;
        foreach (var token in tokens)
        {
            if (token.Length == 0)
                continue;
            if (LooksLikeVersion(token))
            {
                if (!versions.Contains(token, StringComparer.Ordinal))
                    versions.Add(token);
                continue;
            }

            if (serial is null && token.Length >= 6 && token.All(char.IsLetterOrDigit) &&
                token.Any(char.IsLetter) && token.Any(char.IsDigit))
            {
                serial = token;
            }
        }

        return new KoboDeviceIdentityInfo(
            serial ?? "",
            versions.Count > 0 ? versions[0] : "",
            versions.Count > 1 ? versions[1] : "");
    }

    private static bool LooksLikeVersion(string token)
    {
        if (token.Length < 5 || !char.IsDigit(token[0]) || !token.Contains('.'))
            return false;
        foreach (var c in token)
        {
            if (!char.IsDigit(c) && c != '.')
                return false;
        }
        return token.Split('.').Length >= 3;
    }
}

/// <summary>Lecture du fichier <c>.kobo\version</c> d'une racine de volume
/// (lecture seule, erreurs avalées en silence).</summary>
internal static class KoboVersionFile
{
    public static KoboDeviceIdentityInfo Read(string volumeRoot)
    {
        try
        {
            var path = Path.Combine(volumeRoot, ".kobo", "version");
            if (!File.Exists(path))
                return new KoboDeviceIdentityInfo("", "", "");
            return KoboDeviceIdentityParser.ParseVersionFile(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new KoboDeviceIdentityInfo("", "", "");
        }
    }
}
