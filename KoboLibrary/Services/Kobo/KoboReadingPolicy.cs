using System.Globalization;

namespace KoboLibrary.Services.Kobo;

/// <summary>Décision d'import d'un état de lecture depuis la liseuse.</summary>
public enum KoboImportDecision
{
    /// <summary>La valeur appareil est appliquée (première importation, ou
    /// date appareil strictement plus récente que la valeur stockée — règle
    /// fiable : seule la plus récente gagne).</summary>
    Applied,

    /// <summary>Conflit certain : la valeur appareil est PLUS ANCIENNE que la
    /// valeur stockée. La valeur stockée est conservée ; le conflit est
    /// enregistré et présenté à l'utilisateur.</summary>
    Conflict,

    /// <summary>Résolution impossible de façon fiable : date absente, invalide
    /// ou identique d'un côté avec des valeurs différentes. Rien n'est
    /// écrasé ; le conflit est enregistré et présenté à l'utilisateur.</summary>
    Uncertain,
}

/// <summary>
/// Règles PURES de résolution entre la progression stockée localement et la
/// progression observée sur la liseuse (testables sans base ni périphérique).
/// Principe impératif : ne jamais écraser une progression ou une donnée
/// utilisateur sans règle de résolution fiable — dans le moindre doute, rien
/// n'est modifié et le conflit est présenté à l'utilisateur.
/// </summary>
public static class KoboReadingPolicy
{
    /// <summary>Horodatages Kobo observés : ISO 8601 UTC (« 2026-12-18T23:15:44Z »)
    /// et format SQLite (« 2026-12-01 10:00:00 »). Toute autre forme est
    /// considérée non fiable (jamais devinée).</summary>
    private static readonly string[] AcceptedFormats =
    [
        "yyyy-MM-ddTHH:mm:ssZ",
        "yyyy-MM-ddTHH:mm:ss.fffZ",
        "yyyy-MM-ddTHH:mm:ssK",
        "yyyy-MM-dd HH:mm:ss",
        "yyyy-MM-dd HH:mm:ss.fff",
        "yyyy-MM-dd HH:mm:ssZ",
    ];

    /// <summary>Interprète un horodatage appareil. Les formats non reconnus
    /// (ou vides) renvoient false — une date invalide ne doit jamais être
    /// comparée comme si elle était fiable.</summary>
    public static bool TryParseKoboDate(string? value, out DateTime utc)
    {
        utc = default;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var text = value.Trim();
        if (DateTime.TryParse(text, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed))
        {
            // TryParse accepte trop de formes : on exige l'un des formats
            // observés (ou un roundtrip « O ») pour considérer la date fiable.
            if (DateTime.TryParseExact(text, AcceptedFormats, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var exact)
                || DateTime.TryParseExact(text, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out exact))
            {
                utc = exact.ToUniversalTime();
                return true;
            }
            return false;
        }
        return false;
    }

    /// <summary>Décide de l'application (ou non) d'un état de lecture appareil.
    /// <paramref name="stored"/> est la ligne déjà présente localement (null à
    /// la première importation). Renvoie la décision + la raison en français.</summary>
    public static KoboImportDecision Decide(KoboReadingState? stored, KoboReadingState incoming, out string reason)
    {
        var valuesDiffer = ValuesDiffer(stored, incoming);

        if (stored is null)
        {
            // Première importation : rien à écraser.
            if (!TryParseKoboDate(incoming.DeviceUpdatedAt, out _))
            {
                reason = "première importation, mais date appareil absente ou invalide — valeur appliquée sans référence temporelle";
                return KoboImportDecision.Uncertain;
            }
            reason = "première importation";
            return KoboImportDecision.Applied;
        }

        if (!valuesDiffer)
        {
            reason = "";
            return KoboImportDecision.Applied; // rafraîchissement sans changement
        }

        var incomingValid = TryParseKoboDate(incoming.DeviceUpdatedAt, out var incomingDate);
        var storedValid = TryParseKoboDate(stored.DeviceUpdatedAt, out var storedDate);

        if (!incomingValid)
        {
            reason = "date appareil absente ou invalide — aucune écrasement de la valeur stockée";
            return KoboImportDecision.Uncertain;
        }

        if (!storedValid)
        {
            reason = "date stockée absente ou invalide — résolution impossible, valeur stockée conservée";
            return KoboImportDecision.Uncertain;
        }

        if (incomingDate > storedDate)
        {
            reason = "progression appareil plus récente — appliquée";
            return KoboImportDecision.Applied;
        }

        if (incomingDate < storedDate)
        {
            reason = "progression appareil plus ancienne que la valeur stockée — conservée";
            return KoboImportDecision.Conflict;
        }

        reason = "dates identiques mais valeurs différentes — résolution impossible";
        return KoboImportDecision.Uncertain;
    }

    /// <summary>Les valeurs de lecture utiles diffèrent-elles entre la ligne
    /// stockée et la ligne entrante ?</summary>
    public static bool ValuesDiffer(KoboReadingState? stored, KoboReadingState incoming)
    {
        if (stored is null)
            return true;
        return stored.PercentRead != incoming.PercentRead
            || stored.ReadStatus != incoming.ReadStatus
            || stored.DateLastRead != incoming.DateLastRead
            || stored.TimeSpentReading != incoming.TimeSpentReading
            || stored.LastTimeStartedReading != incoming.LastTimeStartedReading
            || stored.ChapterId != incoming.ChapterId
            || stored.ParagraphOffset != incoming.ParagraphOffset
            || stored.WordOffset != incoming.WordOffset;
    }

    /// <summary>Vérification de cohérence ReadStatus ↔ ___PercentRead.
    /// La signification des valeurs ReadStatus n'est PAS validée (seule la
    /// valeur 0 a été observée, sur des livres non lus) : on ne fait donc
    /// signaler que les combinaisons manifestement incohérentes, sans jamais
    /// corriger ni deviner une correspondance. Renvoie un avertissement ou
    /// null.</summary>
    public static string? CheckCoherence(int percentRead, int readStatus)
    {
        // 100 % lu avec un statut « 0 » (seule valeur observée, sur des livres
        // non lus) : incohérence apparente — à vérifier sur la liseuse.
        if (percentRead >= 100 && readStatus == 0)
            return "progression 100 % mais ReadStatus 0 — incohérence apparente, à vérifier sur la liseuse (aucune correction automatique)";

        // Progression nulle avec un statut non observé : idem, sans présumer
        // la signification de ReadStatus.
        if (percentRead == 0 && readStatus != 0)
            return $"ReadStatus {readStatus} mais progression 0 % — incohérence apparente, à vérifier sur la liseuse (aucune correction automatique)";

        return null;
    }
}
