namespace VideoFileMonitor.Services;

public sealed class FileWatcherService : BackgroundService
{
    #region Construction

    public FileWatcherService(AppConfigService config, 
                                FileProcessingService processor, 
                                MultiFileQueueService multiFileQueue, 
                                ILogger<FileWatcherService> logger)
    {
        _config = config;
        _processor = processor;
        _multiFileQueue = multiFileQueue;
        _logger = logger;
    }

    #endregion

    #region Fields

    private readonly AppConfigService _config;
    private readonly FileProcessingService _processor;
    private readonly MultiFileQueueService _multiFileQueue;
    private readonly ILogger<FileWatcherService> _logger;
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly object _watcherLock = new();
    private readonly HashSet<string> _inFlight = [];

    #endregion

    #region Methods

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _config.ConfigChanged += ReloadWatchers;
        ReloadWatchers();

        stoppingToken.Register(DisposeAllWatchers);

        return Task.CompletedTask;
    }

    private void ReloadWatchers()
    {
        DisposeAllWatchers();

        List<string> folders = _config.GetMonitoredFolders();
        List<string> extensions = _config.GetExtensions();

        lock (_watcherLock) 
        { 
            _inFlight.Clear(); 
        }

        foreach (string folder in folders)
        {
            if (!Directory.Exists(folder))
            {
                _logger.LogWarning("Monitored folder does not exist, skipping: {Folder}", folder);
                continue;
            }

            // Scan existing 1-level-deep subfolders on startup
            string destFolder = _config.Current.DestinationFolder;
            foreach (string subDir in Directory.EnumerateDirectories(folder))
            {
                // Skip the destination folder — it lives inside the monitored folder
                if (PathsEqual(subDir, destFolder)) 
                    continue;

                List<string> matchingFiles = Directory.EnumerateFiles(subDir, "*", SearchOption.TopDirectoryOnly)
                    .Where(f => IsMatchingExtension(f, extensions))
                    .ToList();

                if (matchingFiles.Count == 1)
                {
                    EnqueueFile(matchingFiles[0], subDir);
                }
                else if (matchingFiles.Count > 1)
                {
                    AddToMultiFileQueue(matchingFiles, subDir);
                }
            }

            // Watch the source folder with subdirectory support; depth filtering is done in event handlers
            FileSystemWatcher watcher = new(folder)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true
            };

            foreach (string ext in extensions) 
                watcher.Filters.Add($"*.{ext}");

            watcher.Created += OnFileEvent;
            watcher.Renamed += OnFileRenamed;
            watcher.Error += OnWatcherError;

            lock (_watcherLock) 
            { 
                _watchers.Add(watcher); 
            }

            _logger.LogInformation("Watching subfolders of: {Folder}", folder);
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs args)
    {
        if (sender is not FileSystemWatcher watcher) 
            return;

        string? parentDir = Path.GetDirectoryName(args.FullPath);
        if (parentDir is null) 
            return;

        string? grandParentDir = Path.GetDirectoryName(parentDir);

        // Only process files that are exactly 1 level inside the watched folder
        if (grandParentDir is null || !PathsEqual(grandParentDir, watcher.Path)) 
            return;

        // Skip the destination folder when it lives inside a monitored folder
        if (PathsEqual(parentDir, _config.Current.DestinationFolder)) 
            return;

        ProcessFileEvent(args.FullPath, parentDir);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs args)
    {
        lock (_watcherLock) 
        { 
            _inFlight.Remove(args.OldFullPath); 
        }

        if (sender is not FileSystemWatcher watcher) 
            return;

        string? parentDir = Path.GetDirectoryName(args.FullPath);
        if (parentDir is null) 
            return;

        string? grandParentDir = Path.GetDirectoryName(parentDir);
        if (grandParentDir is null || !PathsEqual(grandParentDir, watcher.Path)) 
            return;

        // Skip the destination folder when it lives inside a monitored folder
        if (PathsEqual(parentDir, _config.Current.DestinationFolder)) 
            return;

        ProcessFileEvent(args.FullPath, parentDir);
    }

    private void ProcessFileEvent(string fullPath, string parentDir)
    {
        List<string> extensions = _config.GetExtensions();

        // Check how many matching files currently exist in this subfolder
        List<string> matchingFiles = Directory.EnumerateFiles(parentDir, "*", SearchOption.TopDirectoryOnly)
            .Where(f => IsMatchingExtension(f, extensions))
            .ToList();

        // If this subfolder already has queued multi-file entries, add the new file too
        if (_multiFileQueue.ContainsSubfolder(parentDir))
        {
            AddToMultiFileQueue(matchingFiles, parentDir);
            return;
        }

        if (matchingFiles.Count > 1)
        {
            // Multiple files detected — move any already-enqueued files from this subfolder
            // to the multi-file queue and hold the new one too
            AddToMultiFileQueue(matchingFiles, parentDir);
        }
        else
        {
            EnqueueFile(fullPath, parentDir);
        }
    }

    public void OnFileProcessed(string fullPath)
    {
        lock (_watcherLock) 
        { 
            _inFlight.Remove(fullPath); 
        }
    }

    private void EnqueueFile(string fullPath, string subfolderPath)
    {
        lock (_watcherLock)
        {
            if (!_inFlight.Add(fullPath)) 
                return;
        }

        string dest = BuildDestinationPath(fullPath, subfolderPath);
        _processor.Enqueue(new FileJob
        {
            SourcePath = fullPath,
            DestinationPath = dest,
            SubfolderPath = subfolderPath,
            OnComplete = () => OnFileProcessed(fullPath)
        });
        _logger.LogInformation("Enqueued file: {Path}", fullPath);
    }

    private void AddToMultiFileQueue(List<string> files, string subfolderPath)
    {
        List<MultiFileQueueEntry> entries = files
            .Select(f => new MultiFileQueueEntry
            {
                SourcePath = f,
                DestinationPath = BuildDestinationPath(f, subfolderPath),
                SubfolderPath = subfolderPath
            })
            .ToList();
        _multiFileQueue.AddRange(entries);
        _logger.LogInformation("Multi-file subfolder detected ({Count} files), held for review: {Subfolder}", files.Count, subfolderPath);
    }

    /// <summary>Enqueues a file that was manually selected from the multi-file queue.</summary>
    public void EnqueueFromMultiFileQueue(string sourcePath, string destinationPath, string subfolderPath)
    {
        _multiFileQueue.Remove(sourcePath);
        lock (_watcherLock)
        {
            _inFlight.Add(sourcePath);
        }
        _processor.Enqueue(new FileJob
        {
            SourcePath = sourcePath,
            DestinationPath = destinationPath,
            SubfolderPath = subfolderPath,
            OnComplete = () => OnFileProcessed(sourcePath)
        });
        _logger.LogInformation("Manually enqueued from multi-file queue: {Path}", sourcePath);
    }

    private string BuildDestinationPath(string sourcePath, string subfolderPath)
    {
        string destFolder = _config.Current.DestinationFolder;
        string subfolderName = Path.GetFileName(subfolderPath);
        string ext = Path.GetExtension(sourcePath);
        return Path.Combine(destFolder, subfolderName + ext);
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsMatchingExtension(string filePath, List<string> extensions)
    {
        string ext = Path.GetExtension(filePath).TrimStart('.').ToLowerInvariant();
        return extensions.Contains(ext);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e) =>
        _logger.LogError(e.GetException(), "FileSystemWatcher error.");

    private void DisposeAllWatchers()
    {
        lock (_watcherLock)
        {
            foreach (FileSystemWatcher w in _watchers) 
            { 
                w.EnableRaisingEvents = false; 
                w.Dispose(); 
            }
            _watchers.Clear();
        }
    }

    public override void Dispose()
    {
        _config.ConfigChanged -= ReloadWatchers;
        DisposeAllWatchers();
        base.Dispose();
    }

    #endregion
}
