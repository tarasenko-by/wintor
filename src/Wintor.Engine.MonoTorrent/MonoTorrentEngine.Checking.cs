using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent;

// Checking the files of torrents because the user asked for it.
public sealed partial class MonoTorrentEngine
{
    // One torrent at a time: several on one disk would only slow each other down. Taken before a torrent's gate.
    private readonly SemaphoreSlim _checkRoom = new(1, 1);

    // Being checked or waiting for their turn, also after a restart. Guarded by _idsLock, as is _check.
    private HashSet<string> _checkIds = [];
    private HashSet<string> _savedCheckIds = [];
    private FileCheck? _check;

    // Torrents are being stopped because the network went away. MonoTorrent closes its listeners only when no torrent is
    // doing anything, so nothing is checked until they have stopped.
    private int _holding;

    private string ChecksPath => Path.Combine(_options.DataDirectory, "checks.txt");

    /// <summary>The check that is underway, and what the torrent had before it.</summary>
    private sealed class FileCheck(string id, double knownProgress)
    {
        public string Id { get; } = id;

        public double KnownProgress { get; } = knownProgress;

        public double Progress { get; set; }

        public bool IsEnded { get; set; }
    }

    public Task RecheckAsync(IReadOnlyCollection<string> ids) =>
        ForEachAsync(ids, id => _checkIds.Add(id), CheckAsync, SaveAfterCheckAsync, SaveIdsAsync, takesGate: false);

    public Task CancelRecheckAsync(IReadOnlyCollection<string> ids) =>
        ForEachAsync(ids, EndCheck, GoOnAsync, SaveIdsAsync);

    private async Task SaveAfterCheckAsync()
    {
        await SaveIdsAsync();
        if (!_closing)
        {
            await SaveStateAsync();
        }
    }

    /// <summary>For the holder of <see cref="_idsLock"/>.</summary>
    private void EndCheck(string id)
    {
        _checkIds.Remove(id);
        InterruptCheck(id);
    }

    /// <summary>Breaks off the check that is underway; its torrent stays on the list and is checked again later.</summary>
    private void InterruptCheck()
    {
        lock (_idsLock)
        {
            if (_check is { } check)
            {
                check.IsEnded = true;
            }
        }
    }

    /// <summary>The same for one torrent, by the holder of <see cref="_idsLock"/>.</summary>
    private void InterruptCheck(string id)
    {
        if (_check is { } check && check.Id == id)
        {
            check.IsEnded = true;
        }
    }

    private bool IsToBeChecked(string id)
    {
        lock (_idsLock)
        {
            return _checkIds.Contains(id);
        }
    }

    /// <summary>
    /// Checks a torrent when it is its turn, and lets it go on as what is wanted of it by then. It stands still from the
    /// start (see <see cref="SettleAsync"/>).
    /// </summary>
    private async Task CheckAsync(string id, TorrentManager manager)
    {
        await WithGateAsync(id, () => SettleAsync(id, manager));
        try
        {
            while (IsToBeChecked(id) && !_closing)
            {
                if (IsToBeMoved(id))
                {
                    await Task.Delay(100);
                    continue;
                }

                // Looks up now and then, because its check may be called off meanwhile.
                if (!await _checkRoom.WaitAsync(100))
                {
                    continue;
                }

                try
                {
                    await WithGateAsync(id, () => CheckNowAsync(id, manager));
                }
                finally
                {
                    _checkRoom.Release();
                }

                if (IsToBeChecked(id))
                {
                    await Task.Delay(100);
                }
            }
        }
        finally
        {
            await WithGateAsync(id, () => GoOnAsync(id, manager));
        }
    }

    /// <summary>
    /// After it stood still: what is wanted of it by now. One whose files are gone waits for the user, because starting
    /// it would download everything again. Only for the holder of the torrent's gate.
    /// </summary>
    private Task GoOnAsync(string id, TorrentManager manager) =>
        LookUp(id).Missing ? Task.CompletedTask : SettleAsync(id, manager);

    private async Task WithGateAsync(string id, Func<Task> action)
    {
        SemaphoreSlim gate = GateOf(id);
        await gate.WaitAsync();
        try
        {
            await action();
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task CheckNowAsync(string id, TorrentManager manager)
    {
        if (!Managers().Contains(manager))
        {
            lock (_idsLock)
            {
                EndCheck(id);
            }

            return;
        }

        // Something may have started it while it waited for its turn.
        await SettleAsync(id, manager);
        if (!IsToBeChecked(id) || _closing)
        {
            return;
        }

        if (!manager.HasMetadata || FilesMissing(manager))
        {
            lock (_idsLock)
            {
                EndCheck(id);
                if (manager.HasMetadata)
                {
                    // Nothing to read. It says so instead of forgetting what it had.
                    _missingIds.Add(id);
                    return;
                }
            }

            throw new InvalidOperationException("The torrent's files are not known yet.");
        }

        var check = new FileCheck(id, SelectedProgress(manager) / 100.0);
        lock (_idsLock)
        {
            if (!_checkIds.Contains(id) || _moveJobs.ContainsKey(id) || _holding > 0 || _closing)
            {
                return;
            }

            _check = check;
        }

        // The check starts by forgetting this, so that a check broken off can go back to it.
        FastResume? known = manager.HashChecked ? await manager.SaveFastResumeAsync() : null;
        bool done = false;
        void Report(object? sender, PieceHashedEventArgs e) => check.Progress = e.Progress;
        manager.PieceHashed += Report;
        try
        {
            await manager.SetNeedsHashCheckAsync();
            Task hashing = manager.HashCheckAsync(autoStart: false);
            while (!hashing.IsCompleted)
            {
                if (check.IsEnded)
                {
                    await StopNowAsync(manager);
                }

                await Task.WhenAny(hashing, Task.Delay(50));
            }

            try
            {
                await hashing;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && manager.HashChecked)
            {
                // Checked, but what it found could not be written down at that moment. SaveStateAsync does that anyway.
            }

            Exception? failure = manager.Error?.Exception;
            if (manager.State != TorrentState.Stopped)
            {
                await StopNowAsync(manager);
            }

            done = manager.HashChecked;
            if (!done && !check.IsEnded)
            {
                throw new IOException(failure?.Message ?? "The files could not be read.", failure);
            }
        }
        finally
        {
            manager.PieceHashed -= Report;
            if (!done && known is not null)
            {
                await manager.LoadFastResumeAsync(known);
            }

            lock (_idsLock)
            {
                _check = null;
                if (done)
                {
                    _missingIds.Remove(id);
                    _startedIds.Add(id);
                }

                if (done || !check.IsEnded)
                {
                    _checkIds.Remove(id);
                }
            }
        }
    }
}
