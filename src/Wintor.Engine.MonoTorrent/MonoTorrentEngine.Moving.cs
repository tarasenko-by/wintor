using System.Text.Json;
using System.Text.Json.Serialization;
using MonoTorrent;
using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent;

// Moving the files of torrents to another folder, and using them from where the user has moved them.
public sealed partial class MonoTorrentEngine
{
    // One torrent at a time, as with checks. Taken before a torrent's gate.
    private readonly SemaphoreSlim _moveRoom = new(1, 1);

    // Torrents that stand still because their files are being moved, or are about to be. Guarded by _idsLock.
    private readonly Dictionary<string, MoveJob> _moveJobs = [];

    // What moves.json holds: enough to go on, or back, after a crash at any point. Guarded by _filesLock.
    private readonly List<FilesMove> _moves = [];
    private bool _cleaningLater;

    private string MovesPath => Path.Combine(_options.DataDirectory, "moves.json");

    // Tests stop here and there, and pretend there are two drives.
    internal Func<FilesMoveStep, Task>? MoveReached { get; set; }

    internal bool MoveCopies { get; set; }

    internal TimeSpan CleanAgainAfter { get; set; } = TimeSpan.FromSeconds(30);

    private sealed class MoveJob(FilesMove move)
    {
        public FilesMove Move { get; } = move;

        public CancellationTokenSource Ended { get; } = new();

        /// <summary>Null until it is this torrent's turn.</summary>
        public double? Progress { get; set; }
    }

    public Task MoveAsync(IReadOnlyCollection<string> ids, string saveDirectory)
    {
        string folder = Path.GetFullPath(saveDirectory);
        return MoveAsync(ids, id => new FilesMove { Id = id, SavePath = folder });
    }

    private Task MoveAsync(IReadOnlyCollection<string> ids, Func<string, FilesMove> moveOf)
    {
        var jobs = new Dictionary<string, MoveJob>();
        return ForEachAsync(
            ids,
            id => jobs[id] = BeginMove(id, moveOf(id)),
            (id, manager) => MoveAsync(id, manager, jobs[id]),
            SaveIdsAsync,
            takesGate: false);
    }

    public Task CancelMoveAsync(IReadOnlyCollection<string> ids) =>
        ForEachAsync(ids, EndMove, (_, _) => Task.CompletedTask, SaveIdsAsync, takesGate: false);

    public async Task LocateFilesAsync(IReadOnlyCollection<string> ids, string directory)
    {
        string folder = Path.GetFullPath(directory);
        var jobs = new Dictionary<string, MoveJob>();
        await ForEachAsync(
            ids,
            id => jobs[id] = BeginMove(id, new FilesMove { Id = id, SavePath = folder }),
            async (id, manager) =>
            {
                try
                {
                    await WithGateAsync(id, async () =>
                    {
                        await StandStillAsync(id, manager);
                        if (Managers().Contains(manager) && !jobs[id].Ended.IsCancellationRequested)
                        {
                            await UseFilesInAsync(id, manager, folder);
                        }
                    });
                }
                finally
                {
                    EndMove(id, jobs[id]);
                    await WithGateAsync(id, () => GoOnAsync(id, manager));
                }

                // The names and sizes are right, but only this tells what is in the files.
                if (IsToBeChecked(id))
                {
                    await CheckAsync(id, manager);
                }
            },
            SaveAfterCheckAsync,
            takesGate: false);
    }

    /// <summary>For the holder of <see cref="_idsLock"/>. A move that is still underway to another folder ends.</summary>
    private MoveJob BeginMove(string id, FilesMove move)
    {
        EndMove(id);
        InterruptCheck(id);

        // The player holds the file open.
        _streams.Remove(id);
        return _moveJobs[id] = new MoveJob(move);
    }

    /// <summary>For the holder of <see cref="_idsLock"/>.</summary>
    private void EndMove(string id)
    {
        if (_moveJobs.Remove(id, out MoveJob? job))
        {
            job.Ended.Cancel();
        }
    }

    private void EndMove(string id, MoveJob job)
    {
        lock (_idsLock)
        {
            if (_moveJobs.GetValueOrDefault(id) == job)
            {
                _moveJobs.Remove(id);
            }
        }
    }

    /// <summary>Wintor is being closed: copying stops at once and goes on at the next launch.</summary>
    private void InterruptMoves()
    {
        lock (_idsLock)
        {
            foreach (MoveJob job in _moveJobs.Values)
            {
                job.Ended.Cancel();
            }
        }
    }

    private bool IsToBeMoved(string id)
    {
        lock (_idsLock)
        {
            return _moveJobs.ContainsKey(id);
        }
    }

    /// <summary>It is this torrent's turn, and it has stopped.</summary>
    private bool IsMoving(string id)
    {
        lock (_idsLock)
        {
            return _moveJobs.GetValueOrDefault(id)?.Progress is not null;
        }
    }

    /// <summary>For the holder of <see cref="_idsLock"/>.</summary>
    private bool StandsStill(string id) => _checkIds.Contains(id) || _moveJobs.ContainsKey(id);

    private bool MustStandStill(string id)
    {
        lock (_idsLock)
        {
            return StandsStill(id);
        }
    }

    /// <summary>Stops a torrent whose files are to be moved. Only for the holder of its gate.</summary>
    private async Task StandStillAsync(string id, TorrentManager manager)
    {
        await SettleAsync(id, manager);
        if (manager is { StreamProvider: not null, State: TorrentState.Stopped })
        {
            // The player's link has ended.
            await manager.ChangePickerAsync(CreateRequester(_orders.GetValueOrDefault(id, DownloadOrder.Default)));
        }
    }

    private async Task MoveAsync(string id, TorrentManager manager, MoveJob job)
    {
        FilesMove move = job.Move;
        try
        {
            // Wintor may be closed before it is this torrent's turn.
            await SaveMovesAsync(() =>
            {
                if (!_moves.Contains(move))
                {
                    _moves.Add(move);
                }
            });
            await WithGateAsync(id, () => StandStillAsync(id, manager));
            await _moveRoom.WaitAsync(job.Ended.Token);
            try
            {
                bool isDone = false;
                while (!isDone)
                {
                    await WithGateAsync(id, async () => isDone = await MoveNowAsync(id, manager, job));
                    if (!isDone)
                    {
                        await Task.Delay(100, job.Ended.Token);
                    }
                }
            }
            finally
            {
                _moveRoom.Release();
            }
        }
        catch (OperationCanceledException) when (job.Ended.IsCancellationRequested)
        {
            // Called off, or Wintor is being closed.
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw FilesMoveException.From(e, move.SavePath);
        }
        finally
        {
            if (move.Step == FilesMoveStep.Waiting && !_closing)
            {
                await SaveMovesAsync(() => _moves.Remove(move));
            }

            EndMove(id, job);
            await WithGateAsync(id, () => GoOnAsync(id, manager));
        }
    }

    /// <summary>False when it has to wait a moment longer.</summary>
    private async Task<bool> MoveNowAsync(string id, TorrentManager manager, MoveJob job)
    {
        job.Ended.Token.ThrowIfCancellationRequested();
        await StandStillAsync(id, manager);
        if (!Managers().Contains(manager))
        {
            return true;
        }

        lock (_idsLock)
        {
            if (_holding > 0)
            {
                // Whoever stops all torrents waits for this one too, unless it says that it has stopped.
                return false;
            }

            job.Progress = 0;
        }

        FilesMove move = job.Move;
        bool isUsed = false;
        try
        {
            if (!await PrepareAsync(manager, move))
            {
                move.Step = FilesMoveStep.Waiting;
                return true;
            }

            await ReachedAsync(FilesMoveStep.Copying);
            await move.CopyAsync(progress => job.Progress = progress, job.Ended.Token);
            job.Ended.Token.ThrowIfCancellationRequested();

            // Somebody may have put something there meanwhile.
            await Task.Run(() => move.Check());
            await SaveMovesAsync(() => move.Step = FilesMoveStep.Placing);
            await ReachedAsync(FilesMoveStep.Placing);
            await Task.Run(move.Place);
            TorrentPaths.Set(manager, move.SavePath, TorrentPaths.FolderIn(manager, move.SavePath));
            isUsed = true;
        }
        catch (Exception)
        {
            // Copies stay for the next launch when Wintor is being closed.
            if (!isUsed && !(_closing && move.Step == FilesMoveStep.Copying))
            {
                await TakeBackAsync(move);
            }

            throw;
        }

        try
        {
            await SaveStateAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The torrent uses the new files. The old ones stay, and the next launch finishes this.
            Log?.Invoke("A move could not be written down.", e);
            return true;
        }

        await ReachedAsync(FilesMoveStep.Cleaning);
        await SaveMovesAsync(() =>
        {
            move.Step = FilesMoveStep.Cleaning;

            // Of a move that could not be written down: this one has replaced it.
            _moves.RemoveAll(m => m.Id == id && m != move && m.Step == FilesMoveStep.Placing);
        });
        await CleanAsync();
        return true;
    }

    /// <summary>Works out what goes where, and writes it down. False when there is nothing to do.</summary>
    private async Task<bool> PrepareAsync(TorrentManager manager, FilesMove move)
    {
        if (!TorrentPaths.IsSupported)
        {
            throw new NotSupportedException("This version of MonoTorrent keeps its paths elsewhere.");
        }

        if (FilesMissing(manager))
        {
            throw new FilesMoveException(FilesMoveProblem.NotFound, manager.ContainingDirectory);
        }

        string folder = TorrentPaths.FolderIn(manager, move.SavePath);
        List<MovedFile> files = await Task.Run(() => FilesToMove(manager, folder));
        if (files.Count == 0 && IsSamePath(manager.SavePath, move.SavePath))
        {
            return false;
        }

        // What an earlier move could not delete yet may be exactly where the files should go.
        await CleanAsync();

        await Task.Run(() => Directory.CreateDirectory(move.SavePath));
        bool copies = MoveCopies || files.Any(f => !FilesMove.IsSameDrive(f.From, f.To));
        if (move.Step == FilesMoveStep.Copying && (move.Copies != copies || !move.Files.SequenceEqual(files)))
        {
            // The files changed since Wintor was closed in the middle.
            await Task.Run(move.GiveUp);
        }

        await SaveMovesAsync(() =>
        {
            move.Files = files;
            move.Copies = copies;
            move.OldFolder = TorrentPaths.HasOwnFolder(manager) ? manager.ContainingDirectory : null;
            move.MadeFolder ??= TorrentPaths.HasOwnFolder(manager) && !Directory.Exists(folder) ? folder : null;
            move.Step = FilesMoveStep.Copying;
        });
        await Task.Run(() => move.Check());
        return true;
    }

    /// <summary>The torrent goes on with its files in the old place, and nothing of the move is left.</summary>
    private async Task TakeBackAsync(FilesMove move)
    {
        try
        {
            await Task.Run(move.GiveUp);
            await SaveMovesAsync(() => _moves.Remove(move));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It stays on the list, for the next launch.
            Log?.Invoke("A move could not be taken back.", e);
        }
    }

    private Task ReachedAsync(FilesMoveStep step) => MoveReached?.Invoke(step) ?? Task.CompletedTask;

    private static List<MovedFile> FilesToMove(TorrentManager manager, string folder)
    {
        var files = new List<MovedFile>();
        foreach (ITorrentManagerFile file in manager.HasMetadata ? manager.Files : [])
        {
            var from = new FileInfo(file.FullPath);
            string to = Path.Combine(folder, TorrentPaths.PathInFolder(file));
            if (from.Exists && !IsSamePath(from.FullName, to))
            {
                files.Add(new MovedFile(from.FullName, to, from.Length, from.LastWriteTimeUtc));
            }
        }

        return files;
    }

    private static bool IsSamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Deletes old files that are not needed any more; those in use later.</summary>
    private async Task CleanAsync()
    {
        FilesMove[] finished = [];
        await SaveMovesAsync(() => finished = [.. _moves.Where(m => m.Step == FilesMoveStep.Cleaning)]);
        if (finished.Length == 0)
        {
            return;
        }

        List<FilesMove> clean = await Task.Run(() => finished.Where(m => m.Clean()).ToList());
        await SaveMovesAsync(() => _moves.RemoveAll(clean.Contains));
        if (clean.Count < finished.Length && !_cleaningLater)
        {
            _cleaningLater = true;
            _ = CleanLaterAsync();
        }
    }

    private async Task CleanLaterAsync()
    {
        try
        {
            await Task.Delay(CleanAgainAfter);
            _cleaningLater = false;
            if (!_closing)
            {
                await CleanAsync();
            }
        }
        catch (Exception e)
        {
            Log?.Invoke("Old files of a move could not be deleted.", e);
        }
    }

    private async Task UseFilesInAsync(string id, TorrentManager manager, string directory)
    {
        if (!manager.HasMetadata)
        {
            throw new InvalidOperationException("The torrent's files are not known yet.");
        }

        // The folder that holds the torrent's folder, or the torrent's folder itself, whatever its name is now.
        string[] folders = [.. new[] { TorrentPaths.FolderIn(manager, directory), directory }.Distinct(StringComparer.OrdinalIgnoreCase)];
        FilesMoveException? different = null;
        (string Folder, int Found) best = ("", 0);
        foreach (string folder in folders)
        {
            try
            {
                int found = await Task.Run(() => CountFilesIn(manager, folder));
                if (found > best.Found)
                {
                    best = (folder, found);
                }
            }
            catch (FilesMoveException e)
            {
                different = e;
            }
        }

        if (best.Found == 0)
        {
            throw different ?? new FilesMoveException(FilesMoveProblem.NotFound, directory);
        }

        string savePath = best.Folder;
        if (TorrentPaths.HasOwnFolder(manager) && Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(best.Folder)) is { } parent
            && IsSamePath(TorrentPaths.FolderIn(manager, parent), best.Folder))
        {
            savePath = parent;
        }

        // It may be the place an earlier move still wants to clear.
        await SaveMovesAsync(() => _moves.RemoveAll(m => m.Id == id));
        TorrentPaths.Set(manager, savePath, best.Folder);
        lock (_idsLock)
        {
            _missingIds.Remove(id);
            _checkIds.Add(id);
        }

        await SaveIdsAsync();
        await SaveStateAsync();
    }

    /// <summary>
    /// How many of the torrent's files are in a folder. A file of another size is somebody else's: the torrent would
    /// write over it.
    /// </summary>
    private static int CountFilesIn(TorrentManager manager, string folder)
    {
        int found = 0;
        foreach (ITorrentManagerFile file in manager.Files.Where(f => f.Length > 0))
        {
            var info = new FileInfo(Path.Combine(folder, TorrentPaths.PathInFolder(file)));
            if (!info.Exists)
            {
                continue;
            }

            // A file that is not whole yet may be shorter.
            if (info.Length > file.Length || (info.Length < file.Length && file.BitField.AllTrue))
            {
                throw new FilesMoveException(FilesMoveProblem.Different, info.FullName);
            }

            found++;
        }

        return found;
    }

    /// <summary>
    /// At launch, before any torrent does anything: finishes the moves that were at the point where files change places.
    /// </summary>
    private async Task PickUpMovesAsync()
    {
        await LoadMovesAsync();
        foreach (FilesMove move in _moves.ToArray())
        {
            TorrentManager? manager = Managers().FirstOrDefault(m => IdOf(m) == move.Id);
            if (manager is null && move.Step != FilesMoveStep.Cleaning)
            {
                // The torrent is gone.
                await TakeBackAsync(move);
            }
            else if (manager is not null && move.Step == FilesMoveStep.Placing)
            {
                try
                {
                    await Task.Run(move.Place);
                }
                catch (Exception e)
                {
                    Log?.Invoke("A move that Wintor's end broke off could not be finished.", e);
                    await TakeBackAsync(move);
                    continue;
                }

                TorrentPaths.Set(manager, move.SavePath, TorrentPaths.FolderIn(manager, move.SavePath));
                await SaveStateAsync();
                await SaveMovesAsync(() => move.Step = FilesMoveStep.Cleaning);
            }
        }
    }

    private async Task GoOnMovingAsync()
    {
        try
        {
            Dictionary<string, FilesMove> moves = _moves.Where(m => m.Step < FilesMoveStep.Placing)
                .GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.Last());

            // At once: the torrents must stand still before others start.
            Task moving = moves.Count > 0 ? MoveAsync(moves.Keys, id => moves[id]) : Task.CompletedTask;
            await CleanAsync();
            await moving;
        }
        catch (Exception e)
        {
            Log?.Invoke("Files could not be moved.", e);
        }
    }

    private async Task LoadMovesAsync()
    {
        if (!File.Exists(MovesPath))
        {
            return;
        }

        try
        {
            await using FileStream file = File.OpenRead(MovesPath);
            _moves.AddRange(await JsonSerializer.DeserializeAsync(file, MovesJsonContext.Default.ListFilesMove) ?? []);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            Log?.Invoke("The list of moves could not be read.", e);
        }
    }

    /// <summary>Changes the list and writes it down, whole: a crash leaves the earlier one or this one.</summary>
    private async Task SaveMovesAsync(Action change)
    {
        await _filesLock.WaitAsync();
        try
        {
            change();
            if (_moves.Count == 0)
            {
                File.Delete(MovesPath);
                return;
            }

            string path = MovesPath + ".new";
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await JsonSerializer.SerializeAsync(file, _moves, MovesJsonContext.Default.ListFilesMove);
                file.Flush(flushToDisk: true);
            }

            File.Move(path, MovesPath, overwrite: true);
        }
        finally
        {
            _filesLock.Release();
        }
    }

    /// <summary>For the holder of <see cref="_idsLock"/>.</summary>
    private FileWork? WorkOn(string id, bool thenRuns) =>
        _moveJobs.GetValueOrDefault(id) is { } job ? new FileWork(FileWorkKind.Move, job.Progress, thenRuns)
        : _checkIds.Contains(id) ? new FileWork(FileWorkKind.Check, _check is { } check && check.Id == id ? check.Progress : null, thenRuns)
        : null;
}

[JsonSerializable(typeof(List<FilesMove>))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class MovesJsonContext : JsonSerializerContext;
