namespace VideoFileMonitor.Services;

public sealed class MultiFileQueueEntry
{
    public string SourcePath { get; init; } = string.Empty;
    public string DestinationPath { get; init; } = string.Empty;
    public string SubfolderPath { get; init; } = string.Empty;
    public DateTime DetectedAt { get; init; } = DateTime.UtcNow;
}

/// <summary>
/// Singleton service that holds files detected in subfolders containing more than one
/// matching file. These are surfaced in the UI for manual review rather than being
/// automatically transferred.
/// </summary>
public sealed class MultiFileQueueService
{
    private readonly List<MultiFileQueueEntry> _entries = [];
    private readonly object _lock = new();

    public event Action? QueueChanged;

    public int Count
    {
        get { lock (_lock) { return _entries.Count; } }
    }

    /// <summary>Returns true if the given subfolder already has entries in this queue.</summary>
    public bool ContainsSubfolder(string subfolderPath)
    {
        lock (_lock)
        {
            return _entries.Any(e => PathsEqual(e.SubfolderPath, subfolderPath));
        }
    }

    /// <summary>Adds entries, ignoring duplicates by source path.</summary>
    public void AddRange(IEnumerable<MultiFileQueueEntry> entries)
    {
        bool added = false;
        lock (_lock)
        {
            foreach (MultiFileQueueEntry entry in entries)
            {
                if (!_entries.Any(x => PathsEqual(x.SourcePath, entry.SourcePath)))
                {
                    _entries.Add(entry);
                    added = true;
                }
            }
        }
        if (added) QueueChanged?.Invoke();
    }

    /// <summary>Returns a snapshot of all entries grouped by subfolder.</summary>
    public List<MultiFileQueueEntry> GetAll()
    {
        lock (_lock) { return [.. _entries]; }
    }

    /// <summary>Removes all entries for a given source path. Returns true if anything was removed.</summary>
    public bool Remove(string sourcePath)
    {
        bool removed;
        lock (_lock)
        {
            removed = _entries.RemoveAll(e => PathsEqual(e.SourcePath, sourcePath)) > 0;
        }
        if (removed) QueueChanged?.Invoke();
        return removed;
    }

    /// <summary>Removes all entries for a given subfolder.</summary>
    public void RemoveSubfolder(string subfolderPath)
    {
        bool removed;
        lock (_lock)
        {
            removed = _entries.RemoveAll(e => PathsEqual(e.SubfolderPath, subfolderPath)) > 0;
        }
        if (removed) QueueChanged?.Invoke();
    }

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
