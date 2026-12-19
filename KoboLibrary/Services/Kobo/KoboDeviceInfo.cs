namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Périphérique Kobo détecté : lecteur amovible contenant
/// <c>.kobo\KoboReader.sqlite</c>. immuable, sans état — la connexion SQLite
/// n'est jamais portée par cette classe (voir <see cref="KoboConnectionManager"/>).
/// </summary>
public sealed record KoboDeviceInfo(string DrivePath, string VolumeLabel, string DatabasePath)
{
    /// <summary>Libellé affiché dans l'interface (ex. « KOBOeReader (D:) »).</summary>
    public string DisplayLabel =>
        string.IsNullOrEmpty(VolumeLabel) ? $"Kobo ({DrivePath})" : $"{VolumeLabel} ({DrivePath})";
}

/// <summary>Périphérique disparu pendant une opération (débranché, éjecté,
/// hub instable) : l'opération doit être abandonnée proprement, jamais
/// réessaurée en boucle ni considérée comme réussie.</summary>
public sealed class KoboDeviceDisconnectedException : Exception
{
    public KoboDeviceDisconnectedException(string message) : base(message) { }
}
