namespace VideoFileMonitor.Data.Models;

public sealed class AppSettings
{
    public int Id { get; set; }

    /// <summary>JSON-serialised list of absolute folder paths to monitor.</summary>
    public string MonitoredFoldersJson { get; set; } = "[]";

    public string DestinationFolder { get; set; } = string.Empty;

    /// <summary>JSON-serialised list of extensions without leading dot, e.g. ["mkv","mp4"].</summary>
    public string ExtensionsJson { get; set; } = "[\"mkv\",\"mp4\",\"avi\",\"m4v\"]";

    /// <summary>Maximum number of files copied in parallel. Range 1–10.</summary>
    public int ConcurrentTransfers { get; set; } = 2;

    /// <summary>Number of days history entries are retained. Range 1–365.</summary>
    public int HistoryRetentionDays { get; set; } = 3;
}
