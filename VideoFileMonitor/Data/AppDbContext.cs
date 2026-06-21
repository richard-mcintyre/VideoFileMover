using Microsoft.EntityFrameworkCore;
using VideoFileMonitor.Data.Models;

namespace VideoFileMonitor.Data;

public sealed class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options) { }

    public DbSet<AppSettings> AppSettings => Set<AppSettings>();
    public DbSet<OperationHistory> OperationHistory => Set<OperationHistory>();
    public DbSet<PendingFile> PendingFiles => Set<PendingFile>();
    public DbSet<PausedTransfer> PausedTransfers => Set<PausedTransfer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AppSettings>().HasData(new AppSettings
        {
            Id = 1,
            MonitoredFoldersJson = "[]",
            DestinationFolder = string.Empty,
            ExtensionsJson = "[\"mkv\",\"mp4\",\"avi\",\"m4v\"]",
            ConcurrentTransfers = 2,
            HistoryRetentionDays = 3
        });
    }
}
