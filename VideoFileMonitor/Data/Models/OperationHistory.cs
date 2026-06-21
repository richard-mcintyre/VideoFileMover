namespace VideoFileMonitor.Data.Models;

public enum OperationAction
{
    Moved,
    Deleted,
    Error
}

public sealed class OperationHistory
{
    public int Id { get; set; }
    public string FileName { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public OperationAction Action { get; set; }
    public long? SizeBytes { get; set; }
    public DateTime Timestamp { get; set; }
    public string Note { get; set; } = string.Empty;
}
