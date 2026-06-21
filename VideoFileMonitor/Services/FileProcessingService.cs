using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using VideoFileMonitor.Data;
using VideoFileMonitor.Data.Models;

namespace VideoFileMonitor.Services;

public sealed class FileJob
{
    public Guid TransferId { get; init; } = Guid.NewGuid();
    public string SourcePath { get; init; } = string.Empty;
    public string DestinationPath { get; init; } = string.Empty;
    /// <summary>When set this is a retry of a previously-pending file.</summary>
    public int? PendingFileId { get; init; }
    /// <summary>Retry count carried forward from the previous pending entry so the counter doesn't reset to zero.</summary>
    public int RetryCount { get; init; }
    /// <summary>The subfolder the source file lives in. After transfer or deletion the whole subfolder will be removed.</summary>
    public string? SubfolderPath { get; init; }
    /// <summary>Called by the processor when the job finishes (success, error, or hold) so the watcher can clear its in-flight set.</summary>
    public Action? OnComplete { get; init; }
}

/// <summary>
/// Background service that reads <see cref="FileJob"/> items from a channel and
/// performs the copy/delete operations, enforcing the configured concurrency limit.
/// </summary>
public sealed class FileProcessingService : BackgroundService
{
    private const int BufferSize = 128 * 1024; // 128 KB
    private const string SampleKeyword = "sample";

    private readonly Channel<FileJob> _channel = Channel.CreateUnbounded<FileJob>(new UnboundedChannelOptions { SingleReader = false });
    private readonly MonitorStateService _state;
    private readonly AppConfigService _config;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<FileProcessingService> _logger;
    private readonly DbReadySignal _dbReady;
    private readonly ConcurrentDictionary<Guid, TaskCompletionSource> _pauseGates = new();
    private readonly HashSet<string> _pausedSourcePaths = [];
    private readonly SemaphoreSlim _pausedPathsLock = new(1, 1);

    private SemaphoreSlim _semaphore;

    public FileProcessingService(
        MonitorStateService state,
        AppConfigService config,
        IDbContextFactory<AppDbContext> dbFactory,
        ILogger<FileProcessingService> logger,
        DbReadySignal dbReady)
    {
        _state = state;
        _config = config;
        _dbFactory = dbFactory;
        _logger = logger;
        _dbReady = dbReady;
        _semaphore = new SemaphoreSlim(config.Current.ConcurrentTransfers, config.Current.ConcurrentTransfers);
        _config.ConfigChanged += OnConfigChanged;
    }

    public void Enqueue(FileJob job)
    {
        _channel.Writer.TryWrite(job);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Wait until migrations have been applied before querying the DB
        _logger.LogInformation("FileProcessingService waiting for DB ready signal…");
        await _dbReady.WhenReady.WaitAsync(stoppingToken);
        _logger.LogInformation("DB ready signal received. Loading paused transfer paths.");

        // Load previously paused source paths from DB
        await using (AppDbContext db = _dbFactory.CreateDbContext())
        {
            List<string> paths = await db.PausedTransfers.Select(p => p.SourcePath).ToListAsync(stoppingToken);
            foreach (string p in paths) 
                _pausedSourcePaths.Add(p);
        }

        List<Task> runningTasks = [];

        await foreach (FileJob job in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            // Clean up completed tasks
            runningTasks.RemoveAll(t => t.IsCompleted);

            await _semaphore.WaitAsync(stoppingToken);

            Task task = Task.Run(async () =>
            {
                try
                {
                    await ProcessJobAsync(job, stoppingToken);
                }
                finally
                {
                    _semaphore.Release();
                }
            }, stoppingToken);

            runningTasks.Add(task);
        }

        // Wait for all in-flight jobs on shutdown
        await Task.WhenAll(runningTasks);
    }

    private async Task ProcessJobAsync(FileJob job, CancellationToken stoppingToken)
    {
        string fileName = Path.GetFileName(job.SourcePath);

        // Register in active state
        ActiveTransfer transfer = new()
        {
            Id = job.TransferId,
            FileName = fileName,
            SourcePath = job.SourcePath,
            DestinationPath = job.DestinationPath,
            SubfolderPath = job.SubfolderPath,
            Status = TransferStatus.Copying
        };
        _state.AddTransfer(transfer);

        // Re-apply pause if this file was paused before a service restart
        bool wasPaused;
        await _pausedPathsLock.WaitAsync(stoppingToken);
        try 
        { 
            wasPaused = _pausedSourcePaths.Contains(job.SourcePath); 
        }
        finally 
        { 
            _pausedPathsLock.Release(); 
        }

        if (wasPaused)
        {
            _pauseGates.GetOrAdd(job.TransferId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            _state.UpdateTransfer(job.TransferId, t => t.Status = TransferStatus.Paused);
        }

        // Sample keyword check — delete in-place, no move
        if (fileName.Contains(SampleKeyword, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                long size = new FileInfo(job.SourcePath).Length;
                File.Delete(job.SourcePath);
                await DeleteSubfolderAsync(fileName, job.SourcePath, job.SubfolderPath);
                await RemovePendingBySourcePathAsync(job.SourcePath);
                await WriteHistoryAsync(fileName, job.SourcePath, string.Empty, OperationAction.Deleted, size, $"(contains \"{SampleKeyword}\")");
                _logger.LogInformation("Deleted sample file: {Path}", job.SourcePath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to delete sample file: {Path}", job.SourcePath);
                await WriteHistoryAsync(fileName, job.SourcePath, string.Empty, OperationAction.Error, null, ex.Message);
            }
            finally
            {
                _state.RemoveTransfer(job.TransferId);
                ClearPauseGate(job.TransferId, job.SourcePath);
                job.OnComplete?.Invoke();
            }
            return;
        }

        // If this is a retry of a pending file, remove the pending entry now so it
        // no longer shows on the Pending page while it is copying. If the file is
        // still locked we will re-add it below.
        if (job.PendingFileId.HasValue)
        {
            await RemovePendingFileAsync(job.PendingFileId.Value);
        }

        // If the file no longer exists it was a transient temp file created by
        // the download client and subsequently renamed/deleted — skip silently.
        if (!File.Exists(job.SourcePath))
        {
            _logger.LogInformation("Source file no longer exists (transient temp file), skipping: {Path}", job.SourcePath);
            _state.RemoveTransfer(job.TransferId);
            ClearPauseGate(job.TransferId, job.SourcePath);
            job.OnComplete?.Invoke();
            return;
        }

        // Determine file size
        long totalBytes = 0;
        try
        {
            totalBytes = new FileInfo(job.SourcePath).Length;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Cannot read file size for {Path}", job.SourcePath);
        }

        _state.UpdateTransfer(job.TransferId, t =>
        {
            t.TotalBytes = totalBytes;
            // Only set Copying if not already re-paused from a service restart
            if (t.Status != TransferStatus.Paused)
                t.Status = TransferStatus.Copying;
            t.StartedAt = DateTime.UtcNow;
        });

        // Stream copy
        try
        {
            string actualDest = ResolveDestinationPath(job.DestinationPath);
            if (actualDest != job.DestinationPath)
            {
                _state.UpdateTransfer(job.TransferId, t => t.DestinationPath = actualDest);
            }

            await CopyFileAsync(job.SourcePath, actualDest, job.TransferId, totalBytes, stoppingToken);

            // Delete the source file now that it has been successfully copied
            File.Delete(job.SourcePath);

            await WriteHistoryAsync(fileName, job.SourcePath, actualDest, OperationAction.Moved, totalBytes, string.Empty);
            _logger.LogInformation("Moved {Source} → {Dest}", job.SourcePath, actualDest);
            _state.RemoveTransfer(job.TransferId);
            ClearPauseGate(job.TransferId, job.SourcePath);
            job.OnComplete?.Invoke();

            // Delete source subfolder after reporting success so the UI clears immediately
            await DeleteSubfolderAsync(fileName, job.SourcePath, job.SubfolderPath);
            await RemovePendingBySourcePathAsync(job.SourcePath);
        }
        catch (UnauthorizedAccessException ex)
        {
            HandleRwHold(job, transfer, ex.Message);
        }
        catch (IOException ex) when (IsAccessDenied(ex))
        {
            HandleRwHold(job, transfer, ex.Message);
        }
        catch (FileNotFoundException)
        {
            // File was renamed/deleted by the download client between enqueue and processing — skip silently
            _logger.LogInformation("Source file no longer exists at copy time (transient temp file), skipping: {Path}", job.SourcePath);
            _state.RemoveTransfer(job.TransferId);
            ClearPauseGate(job.TransferId, job.SourcePath);
            job.OnComplete?.Invoke();
        }
        catch (IOException ex) when (IsFileLocked(ex))
        {
            _logger.LogWarning("File locked, adding to pending: {Path}", job.SourcePath);
            await AddOrUpdatePendingAsync(job, null, job.RetryCount + 1);
            _state.RemoveTransfer(job.TransferId);
            ClearPauseGate(job.TransferId, job.SourcePath);
            job.OnComplete?.Invoke();
        }
        catch (OperationCanceledException)
        {
            _state.RemoveTransfer(job.TransferId);
            ClearPauseGate(job.TransferId, job.SourcePath);
            job.OnComplete?.Invoke();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error processing {Path}", job.SourcePath);
            await WriteHistoryAsync(fileName, job.SourcePath, job.DestinationPath, OperationAction.Error, null, ex.Message);
            _state.RemoveTransfer(job.TransferId);
            ClearPauseGate(job.TransferId, job.SourcePath);
            job.OnComplete?.Invoke();
        }
    }

    private void ClearPauseGate(Guid transferId, string sourcePath)
    {
        if (_pauseGates.TryRemove(transferId, out TaskCompletionSource? tcs))
        {
            tcs.TrySetResult();
        }
        _ = RemovePausedPathAsync(sourcePath);
    }

    private async Task SavePausedPathAsync(string sourcePath)
    {
        await _pausedPathsLock.WaitAsync();
        try
        {
            if (!_pausedSourcePaths.Add(sourcePath)) return;
        }
        finally { _pausedPathsLock.Release(); }

        await using AppDbContext db = _dbFactory.CreateDbContext();
        if (!await db.PausedTransfers.AnyAsync(p => p.SourcePath == sourcePath))
        {
            db.PausedTransfers.Add(new Data.Models.PausedTransfer { SourcePath = sourcePath });
            await db.SaveChangesAsync();
        }
    }

    private async Task RemovePausedPathAsync(string sourcePath)
    {
        await _pausedPathsLock.WaitAsync();
        try { _pausedSourcePaths.Remove(sourcePath); }
        finally { _pausedPathsLock.Release(); }

        await using AppDbContext db = _dbFactory.CreateDbContext();
        Data.Models.PausedTransfer? row = await db.PausedTransfers.FirstOrDefaultAsync(p => p.SourcePath == sourcePath);
        if (row is not null)
        {
            db.PausedTransfers.Remove(row);
            await db.SaveChangesAsync();
        }
    }

    private static string ComputeRate(ActiveTransfer t)
    {
        if (t.StartedAt is null || t.BytesCopied <= 0) 
            return string.Empty;

        double seconds = (DateTime.UtcNow - t.StartedAt.Value).TotalSeconds;
        if (seconds < 0.5) 
            return string.Empty;

        double bps = t.BytesCopied / seconds;
        if (bps >= 1_073_741_824) 
            return $"{bps / 1_073_741_824.0:0.#} GB/s";

        if (bps >= 1_048_576) 
            return $"{bps / 1_048_576.0:0.#} MB/s";

        if (bps >= 1024) 
            return $"{bps / 1024.0:0.#} KB/s";

        return $"{bps:0} B/s";
    }

    private async Task CopyFileAsync(string sourcePath, string destPath, Guid transferId, long totalBytes, CancellationToken stoppingToken)
    {
        string? destDir = Path.GetDirectoryName(destPath);
        if (destDir is not null && !Directory.Exists(destDir))
        {
            Directory.CreateDirectory(destDir);
        }

        // Brief delay to let the source application (e.g. Explorer) finish writing before we open
        await Task.Delay(500, stoppingToken);

        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.None, BufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using FileStream dest = new(destPath, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous);

        byte[] buffer = new byte[BufferSize];
        long bytesCopied = 0;

        int read;
        while ((read = await source.ReadAsync(buffer, stoppingToken)) > 0)
        {
            await dest.WriteAsync(buffer.AsMemory(0, read), stoppingToken);
            bytesCopied += read;
            _state.UpdateProgress(transferId, bytesCopied);

            // Honour pause: wait until resumed or cancellation
            if (_pauseGates.TryGetValue(transferId, out TaskCompletionSource? gate))
            {
                await gate.Task.WaitAsync(stoppingToken);
            }
        }
    }

    private static string ResolveDestinationPath(string desiredPath)
    {
        if (!File.Exists(desiredPath)) 
            return desiredPath;

        string dir = Path.GetDirectoryName(desiredPath) ?? string.Empty;
        string nameNoExt = Path.GetFileNameWithoutExtension(desiredPath);
        string ext = Path.GetExtension(desiredPath);

        string copyPath = Path.Combine(dir, nameNoExt + "_copy" + ext);
        if (!File.Exists(copyPath)) 
            return copyPath;

        int n = 2;
        while (true)
        {
            string numberedPath = Path.Combine(dir, nameNoExt + "_copy" + n + ext);
            if (!File.Exists(numberedPath)) 
                return numberedPath;
            n++;
        }
    }

    private void HandleRwHold(FileJob job, ActiveTransfer transfer, string message)
    {
        _logger.LogWarning("R/W access denied for {Path}: {Message}", job.SourcePath, message);
        _state.UpdateTransfer(job.TransferId, t =>
        {
            t.Status = TransferStatus.RwHold;
            t.ErrorMessage = message;
        });
        // Transfer stays in _state with RwHold status — user must click Retry
    }

    public void RetryTransfer(Guid transferId)
    {
        ActiveTransfer? t = _state.GetTransfers().FirstOrDefault(x => x.Id == transferId);
        if (t is null) return;

        _state.UpdateTransfer(transferId, x =>
        {
            x.Status = TransferStatus.Queued;
            x.ErrorMessage = null;
            x.BytesCopied = 0;
        });

        _channel.Writer.TryWrite(new FileJob
        {
            TransferId = transferId,
            SourcePath = t.SourcePath,
            DestinationPath = t.DestinationPath,
            SubfolderPath = t.SubfolderPath
        });
    }

    public void PauseTransfer(Guid transferId)
    {
        _pauseGates.GetOrAdd(transferId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        _state.UpdateTransfer(transferId, t =>
        {
            // Freeze the current rate so it stays visible while paused
            t.FrozenRateDisplay = ComputeRate(t);
            t.Status = TransferStatus.Paused;
            // Fire-and-forget persistence
            _ = SavePausedPathAsync(t.SourcePath);
        });
    }

    public void ResumeTransfer(Guid transferId)
    {
        if (_pauseGates.TryRemove(transferId, out TaskCompletionSource? tcs))
        {
            tcs.TrySetResult();
        }
        _state.UpdateTransfer(transferId, t =>
        {
            _ = RemovePausedPathAsync(t.SourcePath);
            t.FrozenRateDisplay = null;
            t.Status = TransferStatus.Copying;
        });
    }

    private async Task DeleteSubfolderAsync(string fileName, string sourcePath, string? subfolderPath)
    {
        if (string.IsNullOrEmpty(subfolderPath) || !Directory.Exists(subfolderPath)) return;

        // Never delete the destination folder even if it happens to be a subfolder of a monitored folder
        if (string.Equals(subfolderPath, _config.Current.DestinationFolder, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogDebug("Subfolder matches destination folder, skipping delete: {Path}", subfolderPath);
            return;
        }

        // Only delete if no other files with configured extensions remain in the folder.
        // This handles multi-file folders where other jobs may still be in flight.
        List<string> extensions = _config.GetExtensions();
        bool hasRemainingFiles = Directory.EnumerateFiles(subfolderPath, "*", SearchOption.TopDirectoryOnly)
            .Any(f => extensions.Contains(
                Path.GetExtension(f).TrimStart('.'),
                StringComparer.OrdinalIgnoreCase));

        if (hasRemainingFiles)
        {
            _logger.LogDebug("Subfolder still contains unprocessed files, skipping delete: {Path}", subfolderPath);
            return;
        }

        // Retry up to 5 times with increasing delays — handles the folder being
        // open in Windows Explorer, which releases the handle within a few seconds.
        int[] delaysMs = [500, 1500, 3000, 5000, 10000];
        Exception? lastEx = null;

        foreach (int delayMs in delaysMs)
        {
            try
            {
                Directory.Delete(subfolderPath, true);
                _logger.LogInformation("Deleted subfolder: {Path}", subfolderPath);
                return;
            }
            catch (Exception ex)
            {
                // If the folder is already gone (deleted by a concurrent job) treat it as success
                if (!Directory.Exists(subfolderPath))
                {
                    _logger.LogDebug("Subfolder already removed by another job: {Path}", subfolderPath);
                    return;
                }
                lastEx = ex;
                _logger.LogDebug("Subfolder delete attempt failed ({Delay}ms delay next): {Path} — {Message}", delayMs, subfolderPath, ex.Message);
                await Task.Delay(delayMs);
            }
        }

        _logger.LogWarning(lastEx, "Failed to delete subfolder after retries: {Path}", subfolderPath);
        await WriteHistoryAsync(fileName, sourcePath, subfolderPath, OperationAction.Error, null, $"Failed to delete subfolder: {lastEx!.Message}");
    }

    private async Task AddOrUpdatePendingAsync(FileJob job, int? existingId, int retryCount = 0)
    {
        await using AppDbContext db = _dbFactory.CreateDbContext();

        if (existingId.HasValue)
        {
            PendingFile? existing = await db.PendingFiles.FindAsync(existingId.Value);
            if (existing is not null)
            {
                existing.LastAttempt = DateTime.UtcNow;
                existing.RetryCount++;
                db.PendingFiles.Update(existing);
                await db.SaveChangesAsync();
                return;
            }
        }

        db.PendingFiles.Add(new PendingFile
        {
            SourcePath = job.SourcePath,
            DestinationPath = job.DestinationPath,
            SubfolderPath = job.SubfolderPath,
            FirstSeen = DateTime.UtcNow,
            LastAttempt = DateTime.UtcNow,
            RetryCount = retryCount
        });
        await db.SaveChangesAsync();
    }

    private async Task RemovePendingFileAsync(int id)
    {
        await using AppDbContext db = _dbFactory.CreateDbContext();
        PendingFile? pf = await db.PendingFiles.FindAsync(id);
        if (pf is not null)
        {
            db.PendingFiles.Remove(pf);
            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// Removes any pending entry whose SourcePath matches — catches orphaned entries
    /// created before a service restart that were re-enqueued by the file watcher
    /// without a PendingFileId.
    /// </summary>
    private async Task RemovePendingBySourcePathAsync(string sourcePath)
    {
        await using AppDbContext db = _dbFactory.CreateDbContext();
        PendingFile? pf = await db.PendingFiles.FirstOrDefaultAsync(p => p.SourcePath == sourcePath);
        if (pf is not null)
        {
            db.PendingFiles.Remove(pf);
            await db.SaveChangesAsync();
        }
    }

    private async Task WriteHistoryAsync(string fileName, string source, string dest, OperationAction action, long? sizeBytes, string note)
    {
        await using AppDbContext db = _dbFactory.CreateDbContext();
        db.OperationHistory.Add(new OperationHistory
        {
            FileName = fileName,
            SourcePath = source,
            DestinationPath = dest,
            Action = action,
            SizeBytes = sizeBytes,
            Timestamp = DateTime.UtcNow,
            Note = note
        });
        await db.SaveChangesAsync();
    }

    private void OnConfigChanged()
    {
        int newLimit = _config.Current.ConcurrentTransfers;
        SemaphoreSlim old = _semaphore;
        _semaphore = new SemaphoreSlim(newLimit, newLimit);
        old.Dispose();
    }

    private static bool IsFileLocked(IOException ex)
    {
        // HResult 0x80070020 = ERROR_SHARING_VIOLATION
        // HResult 0x80070021 = ERROR_LOCK_VIOLATION
        int hResult = ex.HResult & 0xFFFF;
        return hResult is 0x0020 or 0x0021 or 32 or 33;
    }

    private static bool IsAccessDenied(IOException ex)
    {
        int hResult = ex.HResult & 0xFFFF;
        return hResult is 0x0005 or 5; // ERROR_ACCESS_DENIED
    }

    public override void Dispose()
    {
        _config.ConfigChanged -= OnConfigChanged;
        _semaphore.Dispose();
        base.Dispose();
    }
}
