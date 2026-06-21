namespace VideoFileMonitor.Services;

public enum TransferStatus
{
    Queued,
    Copying,
    Paused,
    RwHold
}

public sealed class ActiveTransfer
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string FileName { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string DestinationPath { get; set; } = string.Empty;
    public string? SubfolderPath { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Queued;
    public long BytesCopied { get; set; }
    public long TotalBytes { get; set; }
    public DateTime? StartedAt { get; set; }
    public string? FrozenRateDisplay { get; set; }
    public string? ErrorMessage { get; set; }
}

/// <summary>
/// Singleton service that holds live transfer state and notifies Blazor components.
/// </summary>
public sealed class MonitorStateService
{
    private readonly List<ActiveTransfer> _transfers = [];
    private readonly object _lock = new();

    public event Action? TransfersChanged;

    public IReadOnlyList<ActiveTransfer> GetTransfers()
    {
        lock (_lock)
        {
            return _transfers.ToList();
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_lock)
            {
                return _transfers.Count(t => t.Status is TransferStatus.Copying or TransferStatus.Queued or TransferStatus.Paused);
            }
        }
    }

    public void AddTransfer(ActiveTransfer transfer)
    {
        lock (_lock)
        {
            _transfers.Add(transfer);
        }
        TransfersChanged?.Invoke();
    }

    public void UpdateTransfer(Guid id, Action<ActiveTransfer> update)
    {
        lock (_lock)
        {
            ActiveTransfer? t = _transfers.FirstOrDefault(x => x.Id == id);
            if (t is not null)
            {
                update(t);
            }
        }
        TransfersChanged?.Invoke();
    }

    /// <summary>
    /// Updates a transfer's progress counters without firing <see cref="TransfersChanged"/>.
    /// The Transfers page timer will pick up the new values on its next tick.
    /// Use this in hot copy loops to avoid flooding the UI with re-render requests.
    /// </summary>
    public void UpdateProgress(Guid id, long bytesCopied)
    {
        lock (_lock)
        {
            ActiveTransfer? t = _transfers.FirstOrDefault(x => x.Id == id);
            if (t is not null)
            {
                t.BytesCopied = bytesCopied;
            }
        }
    }

    public void RemoveTransfer(Guid id)
    {
        lock (_lock)
        {
            ActiveTransfer? t = _transfers.FirstOrDefault(x => x.Id == id);
            if (t is not null)
            {
                _transfers.Remove(t);
            }
        }
        TransfersChanged?.Invoke();
    }
}
