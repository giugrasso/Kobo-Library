using System.IO;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Connexions SQLite vers la base de la liseuse — STRICTEMENT LECTURE SEULE
/// (phase courante ; les écritures viendront après validation du rapport de
/// schéma). Règles impératives :
/// <list type="bullet">
///   <item><description>Mode=ReadOnly + Pooling=False : aucune écriture, aucune
///   connexion conservée ouverte entre deux opérations.</description></item>
///   <item><description>Chaque opération ouvre sa propre connexion et la referme
///   (using) — jamais de connexion portée par un objet métier.</description></item>
///   <item><description>Le périphérique est vérifié présent avant l'ouverture ;
///   une IOException en cours de lecture est traduite en
///   <see cref="KoboDeviceDisconnectedException"/>.</description></item>
///   <item><description>Base en mode WAL : si les fichiers -wal/-shm existent et
///   que l'ouverture lecture seule échoue, repli sur une COPIE complète
///   (principal + -wal + -shm) dans un dossier temporaire — copier uniquement
///   le fichier principal serait insuffisant en mode WAL.</description></item>
/// </list>
/// </summary>
public sealed class KoboConnectionManager
{
    /// <summary>Ouvre la base de la liseuse en lecture seule. Lève
    /// <see cref="KoboDeviceDisconnectedException"/> si le fichier a disparu.</summary>
    public SqliteConnection OpenReadOnly(KoboDeviceInfo device)
    {
        EnsureDevicePresent(device);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = device.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };

        try
        {
            var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            return connection;
        }
        catch (SqliteException) when (HasWalSidecars(device))
        {
            // WAL avec -wal/-shm présents : l'ouverture lecture seule directe
            // peut échouer (SQLite ne peut pas recoverer en lecture seule).
            // Repli : copie complète et cohérente dans un dossier temporaire.
            return OpenWorkingCopy(device);
        }
    }

    /// <summary>Lève si le fichier de base a disparu (débranchement, éjection) —
    /// à appeler avant ET après une opération pour interrompre proprement.</summary>
    public void EnsureDevicePresent(KoboDeviceInfo device)
    {
        if (!File.Exists(device.DatabasePath))
            throw new KoboDeviceDisconnectedException(
                $"La liseuse « {device.DisplayLabel} » n'est plus accessible " +
                $"({device.DatabasePath} introuvable). Opération interrompue.");
    }

    /// <summary>Contrôle d'intégrité SQLite (« ok » ou message d'erreur). À
    /// appeler avant toute opération d'écriture future et après chaque
    /// opération d'écriture.</summary>
    public static (bool Ok, string Message) CheckIntegrity(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check;";
        var result = command.ExecuteScalar()?.ToString() ?? "";
        return (result.Equals("ok", StringComparison.OrdinalIgnoreCase), result);
    }

    private static bool HasWalSidecars(KoboDeviceInfo device) =>
        File.Exists(device.DatabasePath + "-wal") || File.Exists(device.DatabasePath + "-shm");

    /// <summary>Copie principale + -wal + -shm vers un dossier temporaire puis
    /// ouvre la copie en lecture seule. La copie est jetée par l'appelant
    /// (Dispose de la connexion + suppression best effort du dossier).</summary>
    private static SqliteConnection OpenWorkingCopy(KoboDeviceInfo device)
    {
        var copyDirectory = Path.Combine(Path.GetTempPath(), "KoboLibrary-ro-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(copyDirectory);
        var copyPath = Path.Combine(copyDirectory, "KoboReader.sqlite");

        // Copie avec deux tentatives : l'USB peut être brièvement instable.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                File.Copy(device.DatabasePath, copyPath, overwrite: true);
                foreach (var suffix in new[] { "-wal", "-shm" })
                {
                    var sidecar = device.DatabasePath + suffix;
                    if (File.Exists(sidecar))
                        File.Copy(sidecar, copyPath + suffix, overwrite: true);
                }
                break;
            }
            catch (IOException) when (attempt < 2)
            {
                Thread.Sleep(250);
            }
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = copyPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        connection.Open();
        return connection;
    }
}
