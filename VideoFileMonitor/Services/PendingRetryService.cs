using Microsoft.EntityFrameworkCore;
using VideoFileMonitor.Data;
using VideoFileMonitor.Data.Models;

namespace VideoFileMonitor.Services;

/// <summary>
/// Background service that retries locked files every 30 seconds and
/// expires entries that have been pending for more than 24 hours.
/// </summary>
public sealed class PendingRetryService : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ExpiryLimit = TimeSpan.FromHours(24);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly FileProcessingService _processor;
    private readonly ILogger<PendingRetryService> _logger;

    /// <summary>The UTC time at which the next retry cycle will fire. Updated every cycle.</summary>
    public DateTime NextRetryAt { get; private set; } = DateTime.UtcNow.Add(RetryInterval);

    public PendingRetryService(
        IDbContextFactory<AppDbContext> dbFactory,
        FileProcessingService processor,
        ILogger<PendingRetryService> logger)
    {
        _dbFactory = dbFactory;
        _processor = processor;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NextRetryAt = DateTime.UtcNow.Add(RetryInterval);
            await Task.Delay(RetryInterval, stoppingToken);
            await ProcessPendingFilesAsync(stoppingToken);
        }
    }

    private async Task ProcessPendingFilesAsync(CancellationToken stoppingToken)
    {
        await using AppDbContext db = _dbFactory.CreateDbContext();
        List<PendingFile> pending = await db.PendingFiles.ToListAsync(stoppingToken);
        DateTime utcNow = DateTime.UtcNow;

        foreach (PendingFile pf in pending)
        {
            // Expire files pending more than 24 hours
            if (utcNow - pf.FirstSeen > ExpiryLimit)
            {
                _logger.LogWarning("Pending file expired (24h): {Path}", pf.SourcePath);
                db.OperationHistory.Add(new OperationHistory
                {
                    FileName = Path.GetFileName(pf.SourcePath),
                    SourcePath = pf.SourcePath,
                    DestinationPath = pf.DestinationPath,
                    Action = OperationAction.Error,
                    SizeBytes = null,
                    Timestamp = utcNow,
                    Note = "File in use — exceeded 24h limit"
                });
                db.PendingFiles.Remove(pf);
                await db.SaveChangesAsync(stoppingToken);
                continue;
            }

            // Remove if the source file no longer exists
            if (!File.Exists(pf.SourcePath))
            {
                _logger.LogWarning("Pending file no longer exists, removing: {Path}", pf.SourcePath);
                db.OperationHistory.Add(new OperationHistory
                {
                    FileName = Path.GetFileName(pf.SourcePath),
                    SourcePath = pf.SourcePath,
                    DestinationPath = pf.DestinationPath,
                    Action = OperationAction.Error,
                    SizeBytes = null,
                    Timestamp = utcNow,
                    Note = "Source file no longer exists"
                });
                db.PendingFiles.Remove(pf);
                await db.SaveChangesAsync(stoppingToken);
                continue;
            }

            // Try to open the file exclusively to see if the lock has been released
            if (!IsFileFree(pf.SourcePath))
            {
                _logger.LogDebug("File still locked: {Path}", pf.SourcePath);
                continue;
            }

            // File is free — remove the pending entry immediately so it no longer
            // shows on the Pending page, then enqueue for processing.
            db.PendingFiles.Remove(pf);
            await db.SaveChangesAsync(stoppingToken);

            _logger.LogInformation("Re-queuing previously locked file: {Path}", pf.SourcePath);
            _processor.Enqueue(new FileJob
            {
                SourcePath = pf.SourcePath,
                DestinationPath = pf.DestinationPath,
                SubfolderPath = pf.SubfolderPath,
                RetryCount = pf.RetryCount
            });
        }
    }

    private static bool IsFileFree(string path)
    {
        try
        {
            using FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.None, 1, FileOptions.None);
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
