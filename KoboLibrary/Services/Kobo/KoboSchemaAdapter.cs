namespace KoboLibrary.Services.Kobo;

/// <summary>Verdict de compatibilité du schéma d'une KoboReader.sqlite.</summary>
public enum KoboSchemaStatus
{
    /// <summary>Schéma inconnu : ni la table content ni son identifiant n'ont
    /// été retrouvés. Lecture diagnostic seule, aucune opération possible.</summary>
    Unknown,

    /// <summary>Schéma reconnu mais incomplet ou altéré par rapport à la
    /// famille observée (colonnes manquantes) : lectures limitées aux éléments
    /// présents, écritures refusées.</summary>
    Incompatible,

    /// <summary>Schéma conforme à une famille connue : lectures complètes.</summary>
    Known,
}

/// <summary>Évaluation d'un <see cref="KoboSchemaReport"/> par
/// <see cref="KoboSchemaAdapter"/> — indépendante de la logique métier.</summary>
public sealed record KoboSchemaAssessment(
    KoboSchemaStatus Status,
    string Family,
    int? DbVersion,
    IReadOnlyList<string> MissingElements,
    /// <summary>Toujours false en phase lecture seule : les écritures sur la
    /// liseuse ne seront activées qu'après validation du rapport technique.</summary>
    bool DeviceWritesAllowed,
    string Explanation);

/// <summary>
/// Détection de compatibilité de schéma, indépendante de la logique métier.
/// La « famille » connue est celle observée sur une Kobo Clara BW (DbVersion
/// 176, décembre 2026) et stabilisée par calibre : table content avec
/// ContentID/ContentType/Title/Attribution, table Bookmark avec
/// BookmarkID/VolumeID/Type, table WordList avec Text. Aucune colonne n'est
/// présumée : tout ce qui manque est listé dans <see cref="KoboSchemaAssessment.MissingElements"/>.
/// </summary>
public sealed class KoboSchemaAdapter
{
    /// <summary>Nom de la famille de schéma observée (Clara BW, DbVersion 176).</summary>
    public const string KnownFamily = "kobo-content-v176";

    /// <summary>Colonnes minimales de content sans lesquelles rien n'est fiable
    /// (identification du livre impossible sans ContentID).</summary>
    private static readonly (string Table, string Column)[] CoreColumns =
    [
        ("content", "ContentID"),
        ("content", "ContentType"),
        ("content", "Title"),
        ("Bookmark", "BookmarkID"),
        ("Bookmark", "VolumeID"),
    ];

    /// <summary>Colonnes utiles à la synchronisation : manquantes = avertissement,
    /// jamais un blocage (la lecture se limite à ce qui existe).</summary>
    private static readonly (string Table, string Column)[] UsefulColumns =
    [
        ("content", "Attribution"),
        ("content", "___PercentRead"),
        ("content", "ReadStatus"),
        ("content", "DateLastRead"),
        ("content", "TimeSpentReading"),
        ("content", "ChapterIDBookmarked"),
        ("content", "ISBN"),
        ("content", "Series"),
        ("content", "SeriesNumber"),
        ("content", "Publisher"),
        ("content", "ImageId"),
        ("WordList", "Text"),
    ];

    public KoboSchemaAssessment Assess(KoboSchemaReport report)
    {
        var missing = new List<string>();

        if (!report.HasTable("content"))
            return new KoboSchemaAssessment(KoboSchemaStatus.Unknown, "?", report.DbVersion,
                ["table content absente"], false,
                "Schéma inconnu : la table content est absente de cette base. " +
                "Aucune synchronisation n'est possible — base non Kobo ou schéma inédit.");

        // Identité de la table content : sans elle, rien d'identifiable.
        var coreMissing = CoreColumns
            .Where(c => !ColumnExists(report, c.Table, c.Column))
            .Select(c => $"{c.Table}.{c.Column}")
            .ToList();

        if (!report.HasColumn("content", "ContentID") || !report.HasColumn("content", "ContentType") || !report.HasColumn("content", "Title"))
            return new KoboSchemaAssessment(KoboSchemaStatus.Incompatible, "?", report.DbVersion,
                coreMissing.Count > 0 ? coreMissing : ["content.ContentID", "content.ContentType", "content.Title"], false,
                "La table content existe mais sans ses colonnes d'identification (ContentID/ContentType/Title) : " +
                "schéma altéré ou inédit. Écritures et synchronisation refusées.");

        if (!report.HasTable("Bookmark") || !report.HasColumn("Bookmark", "BookmarkID") || !report.HasColumn("Bookmark", "VolumeID"))
            coreMissing.AddRange(["Bookmark.BookmarkID", "Bookmark.VolumeID"]);

        foreach (var (table, column) in UsefulColumns)
        {
            if (!report.HasColumn(table, column))
                missing.Add($"{table}.{column}");
        }

        // Table Bookmark absente : les annotations ne pourront pas être lues.
        if (!report.HasTable("Bookmark"))
            missing.Add("table Bookmark absente");

        var status = missing.Count == 0 && coreMissing.Count == 0
            ? KoboSchemaStatus.Known
            : KoboSchemaStatus.Incompatible;

        var explanation = status == KoboSchemaStatus.Known
            ? $"Schéma conforme à la famille {KnownFamily} (DbVersion {report.DbVersion?.ToString() ?? "?"}) — " +
              "lectures complètes. Écritures sur la liseuse : phase lecture seule (rapport technique à valider)."
            : $"Schéma de la famille {KnownFamily} mais incomplet : {missing.Count} élément(s) manquant(s). " +
              "Lectures limitées au présent, écritures refusées.";

        return new KoboSchemaAssessment(status, status == KoboSchemaStatus.Known ? KnownFamily : KnownFamily + "?",
            report.DbVersion, missing, false, explanation);
    }

    private static bool ColumnExists(KoboSchemaReport report, string table, string column) =>
        report.HasColumn(table, column);
}
