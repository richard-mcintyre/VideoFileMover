namespace VideoFileMonitor.Services;

/// <summary>
/// Provides a task that completes once EF migrations have been applied.
/// FileProcessingService (and any other service that queries the DB on startup)
/// must await <see cref="WhenReady"/> before issuing any queries.
/// </summary>
public sealed class DbReadySignal
{
    private readonly TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task WhenReady => _tcs.Task;

    public void SetReady() => _tcs.TrySetResult();
}
