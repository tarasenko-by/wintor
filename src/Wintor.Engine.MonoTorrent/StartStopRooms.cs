namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// Lets any number of torrents start together, or stop together, but never both at once. When its last torrent stops,
/// MonoTorrent shuts its listeners and DHT down, and a torrent that starts in the middle of that is left without them.
/// Starting and stopping do not wait for trackers here, so the other side's turn comes within moments.
/// </summary>
internal sealed class StartStopRooms
{
    private readonly Lock _lock = new();
    private TaskCompletionSource _empty = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _stopping;
    private int _inside;

    public Task RunStartAsync(Func<Task> start) => RunAsync(stopping: false, start);

    public Task RunStopAsync(Func<Task> stop) => RunAsync(stopping: true, stop);

    private async Task RunAsync(bool stopping, Func<Task> action)
    {
        while (true)
        {
            Task empty;
            lock (_lock)
            {
                if (_inside == 0 || _stopping == stopping)
                {
                    _stopping = stopping;
                    _inside++;
                    break;
                }

                empty = _empty.Task;
            }

            await empty.ConfigureAwait(false);
        }

        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (--_inside == 0)
                {
                    _empty.SetResult();
                    _empty = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }
    }
}
