namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Périphérique Kobo détecté : lecteur amovible contenant
/// <c>.kobo\KoboReader.sqlite</c>. immuable, sans état — la connexion SQLite
/// n'est jamais portée par cette classe (voir <see cref="KoboConnectionManager"/>).
/// </summary>
public sealed record KoboDeviceInfo(
    string DrivePath,
    string VolumeLabel,
    string DatabasePath,
    string SerialNumber = "",
    string FirmwareVersion = "",
    string FirmwareBuild = "",
    string FileSystem = "")
{
    /// <summary>Libellé affiché dans l'interface (ex. « KOBOeReader (D:) »).</summary>
    public string DisplayLabel =>
        string.IsNullOrEmpty(VolumeLabel) ? $"Kobo ({DrivePath})" : $"{VolumeLabel} ({DrivePath})";

    /// <summary>Affichage par défaut du record dans les contrôles (ComboBox
    /// notamment) : le libellé lisible, jamais le « ToString » technique du
    /// record avec tous les champs.</summary>
    public override string ToString() => DisplayLabel;

    /// <summary>Version du firmware avec build si connus (ex. « 4.9.77 (build 4.46.23852) »).</summary>
    public string FirmwareLabel
    {
        get
        {
            if (string.IsNullOrWhiteSpace(FirmwareVersion))
                return "";
            return string.IsNullOrWhiteSpace(FirmwareBuild)
                ? FirmwareVersion
                : $"{FirmwareVersion} (build {FirmwareBuild})";
        }
    }

    /// <summary>Résumé d'identification matérielle en plusieurs lignes pour
    /// l'interface : volume, système de fichiers, série, firmware, base. Les
    /// informations absentes sont indiquées « inconnu(e) » — jamais inventées.</summary>
    public string IdentitySummary
    {
        get
        {
            var lines = new List<string>
            {
                $"Volume : {DisplayLabel}" +
                (string.IsNullOrWhiteSpace(FileSystem) ? "" : $" · {FileSystem}"),
                $"Numéro de série : {(string.IsNullOrWhiteSpace(SerialNumber) ? "inconnu" : SerialNumber)}",
                $"Firmware : {(string.IsNullOrWhiteSpace(FirmwareLabel) ? "inconnu" : FirmwareLabel)}",
                $"Base : {DatabasePath}",
            };
            return string.Join("\n", lines);
        }
    }
}

/// <summary>Périphérique disparu pendant une opération (débranché, éjecté,
/// hub instable) : l'opération doit être abandonnée proprement, jamais
/// réessaurée en boucle ni considérée comme réussie.</summary>
public sealed class KoboDeviceDisconnectedException : Exception
{
    public KoboDeviceDisconnectedException(string message) : base(message) { }
}

/// <summary>Base de la liseuse illisible (ouverture lecture seule impossible,
/// verrou WAL non libéré, E/S USB) : l'opération est INTERROMPUE — aucune
/// copie de fichiers de repli n'est produite (elle ne serait pas cohérente,
/// voir <see cref="KoboConnectionManager"/>). Jamais réessayée en boucle.</summary>
public sealed class KoboDeviceAccessException : Exception
{
    public KoboDeviceAccessException(string message) : base(message) { }
    public KoboDeviceAccessException(string message, Exception inner) : base(message, inner) { }
}
