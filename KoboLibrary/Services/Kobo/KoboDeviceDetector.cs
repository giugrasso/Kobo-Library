using System.IO;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Détecte les liseuses Kobo branchées : tout lecteur prêt contenant
/// <c>.kobo\KoboReader.sqlite</c>. La détection ne fait AUCUNE écriture et
/// n'ouvre jamais la base (voir <see cref="KoboConnectionManager"/>). Elle lit
/// seulement le fichier texte <c>.kobo\version</c> (série, firmware) et les
/// métadonnées du volume (libellé, système de fichiers) pour l'identification.
/// </summary>
public sealed class KoboDeviceDetector
{
    /// <summary>Inventaire des périphériques Kobo disponibles. Un lecteur
    /// prêt mais sans base Kobo est ignoré ; une erreur d'accès (média
    /// débranché entre l'énumération et le test) est avalée en silence.</summary>
    public IReadOnlyList<KoboDeviceInfo> Detect()
    {
        var devices = new List<KoboDeviceInfo>();
        foreach (var drive in GetDrives())
        {
            try
            {
                if (!drive.IsReady)
                    continue;

                var root = drive.RootDirectory.FullName;
                var info = TryInspectRoot(root, drive.VolumeLabel, SafeDriveFormat(drive));
                if (info is not null)
                    devices.Add(info);
            }
            catch (IOException)
            {
                // Périphérique débranché entre l'énumération et l'inspection : ignorer.
            }
            catch (UnauthorizedAccessException)
            {
                // Lecteur sans accès : ignorer.
            }
        }
        return devices;
    }

    /// <summary>Inspection d'une racine de volume (sans énumération de
    /// lecteurs) : retourne l'identité du périphérique si
    /// <c>.kobo\KoboReader.sqlite</c> existe, sinon null. Méthode interne
    /// utilisée par <see cref="Detect"/> et testable sur un dossier
    /// synthétique.</summary>
    internal static KoboDeviceInfo? TryInspectRoot(string root, string volumeLabel, string fileSystem)
    {
        if (string.IsNullOrWhiteSpace(root))
            return null;

        var databasePath = Path.Combine(root, ".kobo", "KoboReader.sqlite");
        if (!File.Exists(databasePath))
            return null;

        var identity = KoboVersionFile.Read(root);
        var drivePath = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return new KoboDeviceInfo(
            drivePath,
            volumeLabel ?? "",
            databasePath,
            identity.SerialNumber,
            identity.FirmwareVersion,
            identity.FirmwareBuild,
            fileSystem ?? "");
    }

    private static string SafeDriveFormat(DriveInfo drive)
    {
        try
        {
            return drive.DriveFormat;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>Énumération des lecteurs — injectable pour les tests.</summary>
    internal Func<IReadOnlyList<DriveInfo>>? DriveEnumerator { get; set; }

    private IReadOnlyList<DriveInfo> GetDrives() =>
        DriveEnumerator?.Invoke() ?? DriveInfo.GetDrives();
}
