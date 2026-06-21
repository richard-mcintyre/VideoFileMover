namespace VideoFileMonitor.Data.Models;

public sealed class PendingFile
{
    public int Id { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public string? SubfolderPath { get; set; }
    public DateTime FirstSeen { get; set; }
    public DateTime LastAttempt { get; set; }
    public int RetryCount { get; set; }
}
