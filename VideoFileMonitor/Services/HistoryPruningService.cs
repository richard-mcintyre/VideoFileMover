using Microsoft.EntityFrameworkCore;
using VideoFileMonitor.Data;
using VideoFileMonitor.Data.Models;

namespace VideoFileMonitor.Services;

/// <summary>
/// Background service that prunes <see cref="OperationHistory"/> rows older than
/// the configured retention window. Runs once per hour.
/// </summary>
public sealed class HistoryPruningService : BackgroundService
{
    private static readonly TimeSpan PruneInterval = TimeSpan.FromHours(1);

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly AppConfigService _config;
    private readonly ILogger<HistoryPruningService> _logger;

    public HistoryPruningService(
        IDbContextFactory<AppDbContext> dbFactory,
        AppConfigService config,
        ILogger<HistoryPruningService> logger)
    {
        _dbFactory = dbFactory;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await PruneAsync(stoppingToken);
            await Task.Delay(PruneInterval, stoppingToken);
        }
    }

    private async Task PruneAsync(CancellationToken stoppingToken)
    {
        int retentionDays = _config.Current.HistoryRetentionDays;
        DateTime cutoff = DateTime.UtcNow.AddDays(-retentionDays);

        await using AppDbContext db = _dbFactory.CreateDbContext();
        int deleted = await db.OperationHistory
            .Where(h => h.Timestamp < cutoff)
            .ExecuteDeleteAsync(stoppingToken);

        if (deleted > 0)
        {
            _logger.LogInformation("Pruned {Count} history entries older than {Days} days.", deleted, retentionDays);
        }
    }
}
