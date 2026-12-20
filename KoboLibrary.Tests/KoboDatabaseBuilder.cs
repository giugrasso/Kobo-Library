using System.IO;
using KoboLibrary.Services.Kobo;
using Microsoft.Data.Sqlite;

namespace KoboLibrary.Tests;

/// <summary>
/// Construit des copies SYNTHÉTIQUES de KoboReader.sqlite dans un dossier
/// temporaire simulant la clé USB de la liseuse (`.kobo\KoboReader.sqlite`).
/// Le schéma reproduit la famille observée sur une Kobo Clara BW
/// (DbVersion 176, décembre 2026) : tables content, Bookmark, WordList,
/// DbVersion — colonnes réellement observées, anonymisées.
/// Permet de fabriquer les cas du cahier des charges : plusieurs DbVersion,
/// tables/colonnes absentes, base corrompue, base verrouillée.
/// </summary>
public sealed class KoboDatabaseBuilder : IDisposable
{
    /// <summary>Dossier simulant la racine de la liseuse.</summary>
    public string DeviceDirectory { get; }

    public string DatabasePath => Path.Combine(DeviceDirectory, ".kobo", "KoboReader.sqlite");

    /// <summary>Valeur insérée dans DbVersion.version.</summary>
    public int DbVersionValue { get; set; } = 176;

    /// <summary>Colonnes à OMETTRE du schéma (table, colonne) — simule un
    /// firmware avec schéma incomplet.</summary>
    public HashSet<(string Table, string Column)> ExcludedColumns { get; } = new();

    /// <summary>Tables à ne pas créer du tout.</summary>
    public HashSet<string> ExcludedTables { get; } = new();

    public KoboDatabaseBuilder()
    {
        DeviceDirectory = Path.Combine(Path.GetTempPath(), "kobolibrary-kobo-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(DeviceDirectory, ".kobo"));
    }

    private static readonly (string Table, (string Name, string Type)[] Columns)[] Schema =
    [
        ("content",
        [
            ("ContentID", "TEXT PRIMARY KEY"),
            ("ContentType", "TEXT"),
            ("MimeType", "TEXT"),
            ("BookID", "TEXT"),
            ("Title", "TEXT"),
            ("Attribution", "TEXT"),
            ("Description", "TEXT"),
            ("ISBN", "TEXT"),
            ("Series", "TEXT"),
            ("SeriesNumber", "TEXT"),
            ("Publisher", "TEXT"),
            ("ImageId", "TEXT"),
            ("DateCreated", "TEXT"),
            ("IsDownloaded", "BIT"),
            ("Accessibility", "INTEGER"),
            ("___PercentRead", "INTEGER"),
            ("ReadStatus", "INTEGER"),
            ("DateLastRead", "TEXT"),
            ("TimeSpentReading", "INTEGER"),
            ("LastTimeStartedReading", "TEXT"),
            ("ChapterIDBookmarked", "TEXT"),
            ("ParagraphBookmarked", "INTEGER"),
            ("BookmarkWordOffset", "INTEGER"),
        ]),
        ("Bookmark",
        [
            ("BookmarkID", "TEXT PRIMARY KEY"),
            ("VolumeID", "TEXT"),
            ("ContentID", "TEXT"),
            ("Type", "TEXT"),
            ("Text", "TEXT"),
            ("Annotation", "TEXT"),
            ("Color", "INTEGER"),
            ("ChapterProgress", "REAL"),
            ("StartContainerPath", "TEXT"),
            ("StartOffset", "INTEGER"),
            ("DateCreated", "TEXT"),
            ("DateModified", "TEXT"),
            ("Hidden", "INTEGER"),
        ]),
        ("WordList",
        [
            ("Text", "TEXT"),
            ("VolumeId", "TEXT"),
            ("DictSuffix", "TEXT"),
            ("DateCreated", "TEXT"),
        ]),
        ("DbVersion",
        [
            ("version", "INTEGER"),
        ]),
    ];

    private bool _schemaCreated;

    /// <summary>Crée la base (schéma + DbVersion) et retourne les
    /// informations du périphérique simulé. Idempotent : AddBook/AddBookmark/
    /// AddWord peuvent être appelés avant Build().</summary>
    public KoboDeviceInfo Build()
    {
        EnsureSchema();
        return new KoboDeviceInfo(DeviceDirectory, "KOBOeReader-simulee", DatabasePath);
    }

    private void EnsureSchema()
    {
        if (_schemaCreated)
            return;

        using var connection = OpenWrite();

        foreach (var (table, columns) in Schema)
        {
            if (ExcludedTables.Contains(table))
                continue;

            var kept = columns.Where(c => !ExcludedColumns.Contains((table, c.Name))).ToList();
            var columnSql = string.Join(", ", kept.Select(c => $"\"{c.Name}\" {c.Type}"));
            Execute(connection, $"CREATE TABLE IF NOT EXISTS \"{table}\" ({columnSql});");
        }

        if (!ExcludedTables.Contains("DbVersion") && !ExcludedColumns.Contains(("DbVersion", "version")))
        {
            using var check = connection.CreateCommand();
            check.CommandText = "SELECT COUNT(*) FROM DbVersion;";
            if (Convert.ToInt64(check.ExecuteScalar()) == 0)
                Execute(connection, $"INSERT INTO DbVersion (version) VALUES ({DbVersionValue});");
        }

        _schemaCreated = true;
    }

    /// <summary>Ajoute un livre (ContentType = 6) dans content.</summary>
    public void AddBook(
        string contentId,
        string title,
        string author = "",
        string isbn = "",
        int percentRead = 0,
        int readStatus = 0,
        string dateLastRead = "",
        int timeSpentReading = 0,
        string lastTimeStartedReading = "",
        string chapterId = "",
        string imageId = "",
        string series = "",
        string seriesNumber = "",
        bool? isDownloaded = null,
        bool createLocalFile = true,
        string mimeType = "application/x-kobo-epub+zip",
        string dateCreated = "")
    {
        EnsureSchema();
        using var connection = OpenWrite();

        // Ajout défensif : seulement les colonnes réellement créées dans le schéma.
        var optionals = new (string Column, string Parameter)[]
        {
            ("Title", "$title"),
            ("Attribution", "$author"),
            ("ISBN", "$isbn"),
            ("MimeType", "$mimeType"),
            ("IsDownloaded", "$isDownloaded"),
            ("DateCreated", "$dateCreated"),
            ("___PercentRead", "$percent"),
            ("ReadStatus", "$status"),
            ("DateLastRead", "$lastRead"),
            ("TimeSpentReading", "$time"),
            ("LastTimeStartedReading", "$started"),
            ("ChapterIDBookmarked", "$chapter"),
            ("ImageId", "$image"),
            ("Series", "$series"),
            ("SeriesNumber", "$seriesNumber"),
        };
        var columns = new List<string> { "ContentID", "ContentType" };
        var values = new List<string> { "$contentId", "'6'" };
        foreach (var (column, parameter) in optionals)
        {
            if (HasColumn(connection, "content", column))
            {
                columns.Add(column);
                values.Add(parameter);
            }
        }

        using var command = connection.CreateCommand();
        command.CommandText =
            $"INSERT INTO content ({string.Join(", ", columns)}) VALUES ({string.Join(", ", values)});";
        command.Parameters.AddWithValue("$contentId", contentId);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$author", author);
        command.Parameters.AddWithValue("$isbn", isbn);
        command.Parameters.AddWithValue("$mimeType", mimeType);
        command.Parameters.AddWithValue("$isDownloaded",
            isDownloaded.HasValue ? (object)(isDownloaded.Value ? "true" : "false") : DBNull.Value);
        command.Parameters.AddWithValue("$dateCreated", dateCreated);
        command.Parameters.AddWithValue("$percent", percentRead);
        command.Parameters.AddWithValue("$status", readStatus);
        command.Parameters.AddWithValue("$lastRead", dateLastRead);
        command.Parameters.AddWithValue("$time", timeSpentReading);
        command.Parameters.AddWithValue("$started", lastTimeStartedReading);
        command.Parameters.AddWithValue("$chapter", chapterId);
        command.Parameters.AddWithValue("$image", imageId);
        command.Parameters.AddWithValue("$series", series);
        command.Parameters.AddWithValue("$seriesNumber", seriesNumber);
        command.ExecuteNonQuery();

        // Un ContentID file:///mnt/onboard/... désigne un fichier réel sur le
        // volume : le builder crée un fichier factice non vide pour que la
        // présence physique soit vérifiable (sauf createLocalFile=false pour
        // simuler un fichier manquant).
        if (createLocalFile &&
            contentId.StartsWith(KoboCatalogClassifier.OnboardPrefix, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var relative = contentId[KoboCatalogClassifier.OnboardPrefix.Length..]
                    .Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);
                var full = Path.Combine(DeviceDirectory, relative);
                var dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllBytes(full, [0x50, 0x4B, 0x03, 0x04, 0x6B, 0x6F, 0x62, 0x6F]);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException)
            {
                // Chemin volontairement invalide pour un test : classé Indéterminé.
            }
        }
    }

    /// <summary>Ajoute une entrée non-livre (chapitre ContentType=9, ressource
    /// ContentType=899, ou autre type) dans content.</summary>
    public void AddTechnicalEntry(
        string contentId,
        string contentType,
        string title = "",
        string bookId = "",
        string mimeType = "application/xhtml+xml",
        string isDownloaded = "1")
    {
        EnsureSchema();
        using var connection = OpenWrite();
        var optionals = new (string Column, string Parameter)[]
        {
            ("ContentType", "$contentType"),
            ("Title", "$title"),
            ("MimeType", "$mimeType"),
            ("BookID", "$bookId"),
            ("IsDownloaded", "$isDownloaded"),
        };
        var columns = new List<string> { "ContentID" };
        var values = new List<string> { "$contentId" };
        foreach (var (column, parameter) in optionals)
        {
            if (HasColumn(connection, "content", column))
            {
                columns.Add(column);
                values.Add(parameter);
            }
        }
        using var command = connection.CreateCommand();
        command.CommandText =
            $"INSERT INTO content ({string.Join(", ", columns)}) VALUES ({string.Join(", ", values)});";
        command.Parameters.AddWithValue("$contentId", contentId);
        command.Parameters.AddWithValue("$contentType", contentType);
        command.Parameters.AddWithValue("$title", title);
        command.Parameters.AddWithValue("$mimeType", mimeType);
        command.Parameters.AddWithValue("$bookId", bookId);
        command.Parameters.AddWithValue("$isDownloaded", isDownloaded);
        command.ExecuteNonQuery();
    }

    /// <summary>Ajoute un signet/surlignage dans Bookmark. <paramref name="hidden"/>
    /// reproduit un signet masqué sur la liseuse (colonne observée Hidden) ;
    /// <paramref name="volumeId"/> permet de tester la conservation de
    /// VolumeID distinct du ContentID.</summary>
    public void AddBookmark(
        string bookmarkId,
        string contentId,
        string kind = "4",
        string text = "texte cités",
        string annotation = "note de l'utilisateur",
        string dateCreated = "2026-12-01 10:00:00",
        string dateModified = "2026-12-01 10:00:00",
        int hidden = 0,
        string? volumeId = null)
    {
        EnsureSchema();
        using var connection = OpenWrite();

        // Ajout défensif : la colonne Hidden n'existe que si le schéma la contient.
        var hasHidden = HasColumn(connection, "Bookmark", "Hidden");
        var columns = "BookmarkID, VolumeID, ContentID, Type, Text, Annotation, " +
                      "Color, ChapterProgress, StartContainerPath, StartOffset, DateCreated, DateModified";
        var values = "$id, $volumeId, $contentId, $type, $text, $annotation, " +
                     "3, 0.5, '/mnt/onboard/book.xhtml', 42, $created, $modified";
        if (hasHidden)
        {
            columns += ", Hidden";
            values += ", $hidden";
        }

        using var command = connection.CreateCommand();
        command.CommandText = $"INSERT INTO Bookmark ({columns}) VALUES ({values});";
        command.Parameters.AddWithValue("$id", bookmarkId);
        command.Parameters.AddWithValue("$volumeId", volumeId ?? contentId);
        command.Parameters.AddWithValue("$contentId", contentId);
        command.Parameters.AddWithValue("$type", kind);
        command.Parameters.AddWithValue("$text", text);
        command.Parameters.AddWithValue("$annotation", annotation);
        command.Parameters.AddWithValue("$created", dateCreated);
        command.Parameters.AddWithValue("$modified", dateModified);
        if (hasHidden)
            command.Parameters.AddWithValue("$hidden", hidden);
        command.ExecuteNonQuery();
    }

    /// <summary>Ajoute un mot du dictionnaire dans WordList.</summary>
    public void AddWord(string word, string volumeId = "", string dateCreated = "2026-12-01 10:00:00")
    {
        EnsureSchema();
        using var connection = OpenWrite();
        using var command = connection.CreateCommand();
        command.CommandText = "INSERT INTO WordList (Text, VolumeId, DictSuffix, DateCreated) VALUES ($word, $volumeId, '', $created);";
        command.Parameters.AddWithValue("$word", word);
        command.Parameters.AddWithValue("$volumeId", volumeId);
        command.Parameters.AddWithValue("$created", dateCreated);
        command.ExecuteNonQuery();
    }

    /// <summary>Corromp le fichier principal (en-tête illisible) — simule une
    /// base SQLite endommagée.</summary>
    public void Corrupt()
    {
        var garbage = new byte[1024];
        Random.Shared.NextBytes(garbage);
        File.WriteAllBytes(DatabasePath, garbage);
    }

    /// <summary>Garde la base verrouillée (transaction EXCLUSIVE) jusqu'au
    /// Dispose du retour — simule une base occupée par le firmware.</summary>
    public IDisposable Lock()
    {
        var connection = OpenWrite();
        Execute(connection, "BEGIN EXCLUSIVE;");
        return new LockGuard(connection);
    }

    private SqliteConnection OpenWrite()
    {
        var connection = new SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static bool HasColumn(SqliteConnection connection, string table, string column)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info(\"{table}\");";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private sealed class LockGuard(SqliteConnection connection) : IDisposable
    {
        public void Dispose()
        {
            connection.Dispose();
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(DeviceDirectory))
        {
            try
            {
                Directory.Delete(DeviceDirectory, recursive: true);
            }
            catch (IOException)
            {
                // Verrou résiduel : le dossier temporaire sera nettoyé par l'OS.
            }
        }
    }
}
