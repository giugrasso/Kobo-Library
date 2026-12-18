using System.IO;
using KoboLibrary.Models;
using KoboLibrary.Services.Epub;

namespace KoboLibrary.Services;

/// <summary>
/// Surveille un dossier d'EPUB : tout nouveau fichier qui y apparaît est importé
/// automatiquement dans la bibliothèque ; les doublons sont ignorés en silence.
///
/// Détection par <see cref="FileSystemWatcher"/> (fichier *.epub uniquement),
/// mais l'import n'est déclenché qu'après une période d'accalmie (plus aucune
/// notification pendant <c>SettleTime</c>) et une vérification d'ouverture
/// exclusive du fichier : une copie encore en cours n'est jamais lue à moitié.
///
/// Les événements sont levés depuis des threads d'arrière-plan : l'interface
/// doit les retransmettre via son Dispatcher.
/// </summary>
public sealed class EpubFolderWatcher : IDisposable
{
    private readonly EpubImportService _import;
    private readonly TimeSpan _settleTime;
    private readonly TimeSpan _pollInterval;
    private readonly object _sync = new();
    private readonly HashSet<string> _pending = new(StringComparer.OrdinalIgnoreCase);

    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private DateTime _lastActivityUtc = DateTime.MinValue;
    private bool _running;

    /// <summary>Un ouvrage a été importé automatiquement (thread d'arrière-plan).</summary>
    public event Action<Book>? BookImported;

    /// <summary>Échec d'import automatique : message français nommant le fichier
    /// (thread d'arrière-plan).</summary>
    public event Action<string>? ImportFailed;

    /// <summary>Dossier surveillé, ou null si la surveillance est arrêtée.</summary>
    public string? FolderPath { get; private set; }

    public bool IsRunning
    {
        get { lock (_sync) return _running; }
    }

    /// <param name="library">Bibliothèque cible (copie + persistance).</param>
    /// <param name="epubService">Lecture des métadonnées (créé si omis).</param>
    /// <param name="settleTime">Période d'accalmie avant import — réduite dans les tests.</param>
    /// <param name="pollInterval">Période de la boucle de contrôle — réduite dans les tests.</param>
    public EpubFolderWatcher(
        LibraryService library,
        EpubService? epubService = null,
        TimeSpan? settleTime = null,
        TimeSpan? pollInterval = null)
    {
        _import = new EpubImportService(library, epubService);
        _settleTime = settleTime ?? TimeSpan.FromMilliseconds(1500);
        _pollInterval = pollInterval ?? TimeSpan.FromMilliseconds(250);
    }

    /// <summary>Démarre la surveillance. Les EPUB déjà présents au premier niveau
    /// du dossier sont importés immédiatement (doublons ignorés en silence) ;
    /// les nouveaux fichiers suivent au fil de l'eau.</summary>
    public void Start(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        lock (_sync)
        {
            if (_running)
                throw new InvalidOperationException("La surveillance est déjà active.");
            if (!Directory.Exists(folderPath))
                throw new DirectoryNotFoundException($"Dossier introuvable : {folderPath}");

            FolderPath = folderPath;
            _running = true;
            _pending.Clear();
            _lastActivityUtc = DateTime.MinValue;

            // Scan initial : les fichiers existants passent par la même file que
            // les notifications (importés au prochain tick, doublons ignorés).
            foreach (var file in EpubImportService.ListEpubFiles(folderPath))
                _pending.Add(file);

            _watcher = new FileSystemWatcher(folderPath, "*.epub");
            _watcher.Created += OnFileSystemEvent;
            _watcher.Changed += OnFileSystemEvent;
            _watcher.Renamed += OnRenamed;
            _watcher.EnableRaisingEvents = true;

            _timer = new Timer(_ => PollTick(), null, _pollInterval, _pollInterval);
        }
    }

    /// <summary>Arrête la surveillance (le dossier et les fichiers importés sont
    /// conservés). Sans effet si la surveillance est déjà arrêtée.</summary>
    public void Stop()
    {
        FileSystemWatcher? watcher;
        Timer? timer;
        lock (_sync)
        {
            if (!_running)
                return;
            _running = false;
            watcher = _watcher;
            timer = _timer;
            _watcher = null;
            _timer = null;
            _pending.Clear();
            FolderPath = null;
        }

        if (watcher is not null)
        {
            watcher.EnableRaisingEvents = false;
            watcher.Dispose();
        }
        timer?.Dispose();
    }

    public void Dispose() => Stop();

    private void OnFileSystemEvent(object sender, FileSystemEventArgs e)
    {
        if (e.ChangeType != WatcherChangeTypes.Deleted)
            Enqueue(e.FullPath);
    }

    private void OnRenamed(object sender, RenamedEventArgs e) => Enqueue(e.FullPath);

    private void Enqueue(string path)
    {
        lock (_sync)
        {
            if (!_running)
                return;
            _pending.Add(path);
            _lastActivityUtc = DateTime.UtcNow;
        }
    }

    private void PollTick()
    {
        List<string> candidates;
        lock (_sync)
        {
            if (!_running || _pending.Count == 0)
                return;
            // Accalmie : on n'importe qu'une fois les notifications retombées
            // (une copie en cours déclenche plusieurs événements).
            if (DateTime.UtcNow - _lastActivityUtc < _settleTime)
                return;

            candidates = _pending.ToList();
            _pending.Clear();
        }

        foreach (var path in candidates)
        {
            if (!File.Exists(path))
                continue;

            if (!IsCopyComplete(path))
            {
                // Copie encore en cours : on réessaie au tick suivant.
                lock (_sync)
                {
                    if (_running)
                        _pending.Add(path);
                }
                continue;
            }

            try
            {
                var book = _import.ImportOne(path);
                BookImported?.Invoke(book);
            }
            catch (DuplicateBookException)
            {
                // Déjà dans la bibliothèque (y compris au scan initial) : ignoré en silence.
            }
            catch (Exception ex)
            {
                ImportFailed?.Invoke($"{Path.GetFileName(path)} : {ex.Message}");
            }
        }
    }

    /// <summary>Vérifie que le fichier n'est plus en cours d'écriture : une
    /// ouverture exclusive réussie signifie que la copie est terminée.</summary>
    private static bool IsCopyComplete(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}