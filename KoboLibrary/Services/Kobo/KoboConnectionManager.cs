using System.IO;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Services.Kobo;

/// <summary>
/// Connexions SQLite vers la base de la liseuse — STRICTEMENT LECTURE SEULE
/// (phase courante ; les écritures viendront après validation du rapport de
/// schéma). Règles impératives :
/// <list type="bullet">
///   <item><description>Ouverture lecture seule : Mode=ReadOnly +
///   Pooling=False — aucune écriture, aucune connexion conservée ouverte
///   entre deux opérations. <see cref="OpenForWrite"/> (écriture) est réservé
///   au mécanisme du lot A (<see cref="KoboContentWriter"/>) et n'est jamais
///   appelé par l'interface tant que la phase d'écriture n'est pas
///   activée.</description></item>
///   <item><description>Chaque opération ouvre sa propre connexion et la referme
///   (using) — jamais de connexion portée par un objet métier.</description></item>
///   <item><description>Le périphérique est vérifié présent avant l'ouverture ;
///   une IOException en cours de lecture est traduite en
///   <see cref="KoboDeviceDisconnectedException"/>.</description></item>
///   <item><description>AUCUNE copie de fichiers (principal + -wal + -shm) :
///   une copie effectuée pendant que la liseuse écrit n'est PAS cohérente,
///   quel que soit le soin apporté aux fichiers satellites. Si l'ouverture
///   lecture seule échoue, l'opération est INTERROMPUE
///   (<see cref="KoboDeviceAccessException"/>). Le seul snapshot fiable est
///   celui produit par sqlite3_backup (voir <see cref="KoboBackupService"/>).</description></item>
/// </list>
///
/// <para><b>Garanties et limites des méthodes de lecture/snapshot</b> (point 1
/// de la relecture technique, décembre 2026) :</para>
/// <list type="table">
///   <listheader><term>Méthode</term><description>Garantie / limite</description></listheader>
///   <item><term>Ouverture directe Mode=ReadOnly</term>
///     <description>Garantie : SQLite lit la base TELLE QU'ELLE EST à l'instant
///     de l'ouverture, en appliquant elle-même le WAL (les pages non
///     checkpointées sont lues depuis -wal). Limite : si la liseuse écrit
///     PENDANT la lecture, les pages lues peuvent mélanger deux états ;
///     l'USB d'une liseuse Kobo peut en outre refuser l'ouverture lecture
///     seule quand -wal/-shm sont présents et verrouillés. Dans ce cas :
///     interruption, jamais de repli par copie de fichiers.</description></item>
///   <item><term>sqlite3_backup (API BackupDatabase)</term>
///     <description>Garantie : snapshot COHÉRENT de la base source, WAL pris
///     en compte par SQLite elle-même, copie page à page sous contrôle ;
///     c'est la SEULE méthode de snapshot approuvée (sauvegardes datées et
///     vérifiées par <see cref="KoboBackupService"/>). Limite : suppose que
///     la connexion source puisse s'ouvrir — si l'ouverture échoue, le
///     snapshot est impossible et l'opération est interrompue.</description></item>
///   <item><term>Copie File.Copy de principal + -wal + -shm</term>
///     <description>REFUSÉE (supprimée de ce module) : aucune garantie de
///     cohérence si la base peut être modifiée pendant la copie — les trois
///     fichiers ne sont pas figés atomiquement, un checkpoint concurrent
///     pendant la copie produit un état impossible à réparer. Ne jamais
///     réintroduire.</description></item>
/// </list>
/// </summary>
public sealed class KoboConnectionManager
{
    /// <summary>Ouvre la base de la liseuse en lecture seule. Lève
    /// <see cref="KoboDeviceDisconnectedException"/> si le fichier a disparu,
    /// <see cref="KoboDeviceAccessException"/> si l'ouverture échoue (aucune
    /// copie de repli n'est produite — voir la documentation de classe).</summary>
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
        catch (SqliteException ex)
        {
            throw new KoboDeviceAccessException(
                $"Ouverture lecture seule de la base de « {device.DisplayLabel} » impossible " +
                $"({ex.Message}). Aucune copie de repli n'est produite : une copie de fichiers " +
                "pendant que la liseuse écrit ne serait pas cohérente. Opération interrompue ; " +
                "utilisez une sauvegarde vérifiée (sqlite3_backup) si un snapshot est nécessaire.",
                ex);
        }
        catch (IOException ex)
        {
            throw new KoboDeviceAccessException(
                $"Accès à la base de « {device.DisplayLabel} » impossible (E/S : {ex.Message}). " +
                "Opération interrompue.", ex);
        }
    }

    /// <summary>Délai d'attente EN SECONDES si la base de la liseuse est
    /// occupée (verrou maintenue par le firmware) lors d'une ouverture en
    /// écriture : 30 s par défaut (équivaut au délai par défaut de
    /// Microsoft.Data.Sqlite) — au-delà, l'opération est interrompue
    /// proprement, jamais d'attente infinie. Réglable pour les tests.
    /// NB : <c>SqliteConnection.DefaultTimeout</c> s'exprime en SECONDES.</summary>
    public int WriteBusyTimeoutSeconds { get; set; } = 30;

    /// <summary>Ouvre la base de la liseuse EN ÉCRITURE — réservé au mécanisme
    /// d'écriture du lot A (<see cref="KoboContentWriter"/>), JAMAIS appelé par
    /// l'interface tant que la phase d'écriture n'est pas activée après
    /// validation du rapport (<c>docs/kobo-rapport-ecriture.md</c>). Mêmes
    /// règles que l'ouverture lecture seule : périphérique vérifié,
    /// Pooling=False, échec traduit en exception métier (jamais de copie de
    /// repli).</summary>
    public SqliteConnection OpenForWrite(KoboDeviceInfo device)
    {
        EnsureDevicePresent(device);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = device.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        try
        {
            var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            connection.DefaultTimeout = WriteBusyTimeoutSeconds;
            return connection;
        }
        catch (SqliteException ex)
        {
            throw new KoboDeviceAccessException(
                $"Ouverture en écriture de la base de « {device.DisplayLabel} » impossible " +
                $"({ex.Message}). Opération interrompue ; aucune copie de repli n'est produite.",
                ex);
        }
        catch (IOException ex)
        {
            throw new KoboDeviceAccessException(
                $"Accès en écriture à la base de « {device.DisplayLabel} » impossible (E/S : {ex.Message}). " +
                "Opération interrompue.", ex);
        }
    }

    /// <summary>Ouvre la base de la liseuse en <c>ReadWrite</c> SANS ÉCRITURE,
    /// pour les diagnostics, sauvegardes et vérifications qui ne doivent pas
    /// laisser de sidecars. Sur une base WAL fermée propre, une connexion
    /// <c>ReadOnly</c> laisse <c>-wal</c> (0 o) et <c>-shm</c> après fermeture ;
    /// une connexion <c>ReadWrite</c> sans écriture refermée proprement ne
    /// laisse aucun sidecar et ne modifie ni le SHA ni le mtime du principal
    /// (validé par docs/kobo-validation-remplacement.md). Ne JAMAIS exécuter
    /// d'UPDATE/INSERT/DELETE ni de PRAGMA modifiant sur cette connexion :
    /// l'écriture de la liseuse passe exclusivement par un fichier de travail
    /// indépendant (lot A : <see cref="KoboContentWriter"/> ; remplacement
    /// contrôlé : futur writer de remplacement).</summary>
    public SqliteConnection OpenForDiagnostics(KoboDeviceInfo device)
    {
        EnsureDevicePresent(device);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = device.DatabasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };

        try
        {
            var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            connection.DefaultTimeout = WriteBusyTimeoutSeconds;
            return connection;
        }
        catch (SqliteException ex)
        {
            throw new KoboDeviceAccessException(
                $"Ouverture diagnostic de la base de « {device.DisplayLabel} » impossible " +
                $"({ex.Message}). Opération interrompue ; aucune copie de repli n'est produite.",
                ex);
        }
        catch (IOException ex)
        {
            throw new KoboDeviceAccessException(
                $"Accès diagnostic à la base de « {device.DisplayLabel} » impossible (E/S : {ex.Message}). " +
                "Opération interrompue.", ex);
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
}