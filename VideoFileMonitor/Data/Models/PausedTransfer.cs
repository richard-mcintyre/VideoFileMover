namespace VideoFileMonitor.Data.Models;

public sealed class PausedTransfer
{
    public int Id { get; set; }
    public string SourcePath { get; set; } = string.Empty;
}
