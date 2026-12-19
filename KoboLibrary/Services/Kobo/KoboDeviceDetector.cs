using System.IO;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Détecte les liseuses Kobo branchées : tout lecteur prêt contenant
/// <c>.kobo\KoboReader.sqlite</c>. La détection ne fait AUCUNE écriture et
/// n'ouvre jamais la base (voir <see cref="KoboConnectionManager"/>).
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

                var databasePath = Path.Combine(drive.RootDirectory.FullName, ".kobo", "KoboReader.sqlite");
                if (!File.Exists(databasePath))
                    continue;

                devices.Add(new KoboDeviceInfo(drive.RootDirectory.FullName.TrimEnd('\\'), drive.VolumeLabel, databasePath));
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

    /// <summary>Énumération des lecteurs — injectable pour les tests.</summary>
    internal Func<IReadOnlyList<DriveInfo>>? DriveEnumerator { get; set; }

    private IReadOnlyList<DriveInfo> GetDrives() =>
        DriveEnumerator?.Invoke() ?? DriveInfo.GetDrives();
}
