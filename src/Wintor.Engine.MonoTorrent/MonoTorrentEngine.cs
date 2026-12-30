using System.Collections.Concurrent;
using System.Net;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using MonoTorrent.PiecePicking;
using MonoTorrent.Trackers;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Network;

namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// <see cref="ITorrentEngine"/> on top of MonoTorrent (https://github.com/alanmcgovern/monotorrent).
/// </summary>
public sealed partial class MonoTorrentEngine(EngineOptions options) : ITorrentEngine
{
    private EngineOptions _options = options;
    private ClientEngine? _engine;

    // Guards the sets of ids below: torrents start, stop and go away on several threads at once.
    private readonly Lock _idsLock = new();

    // What the user or the queue wants a torrent to be; in neither set, it should run. MonoTorrent has only "stopped"
    // for both, also after a restart.
    private HashSet<string> _pausedIds = [];
    private HashSet<string> _queuedIds = [];

    // Being removed: hidden at once, gone when its files are closed.
    private readonly HashSet<string> _removingIds = [];

    // How many actions are still bringing a torrent to what is wanted; meanwhile it already shows as that.
    private readonly Dictionary<string, int> _switching = [];

    // One change of a torrent's state at a time.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = [];
    private readonly StartStopRooms _rooms = new();
    private volatile bool _closing;

    // Every socket and DNS query of the engine goes through it.
    private EngineNetwork? _network;
    private LimitedTraffic? _limitedTraffic;

    // There is no network torrents may use: they all stay stopped, whatever is wanted of them, and what is wanted stays
    // as it is. Until InitializeAsync has read what is wanted (_loaded), a network that comes back only lifts this.
    private bool _held = true;
    private bool _loaded;

    // One writer at a time, and only what changed since the last time.
    private readonly SemaphoreSlim _filesLock = new(1, 1);
    private readonly SemaphoreSlim _addLock = new(1, 1);
    private HashSet<string> _savedPausedIds = [];
    private HashSet<string> _savedQueuedIds = [];

    // Monitor.DownloadRate/UploadRate include protocol overhead (handshakes, keep-alives, "have"
    // messages), so a finished torrent would show traffic. We measure payload bytes only.
    private readonly Dictionary<string, (RateMeter Down, RateMeter Up)> _rates = [];

    // Torrents whose downloaded files vanished (folder deleted or moved). MonoTorrent would quietly start over from
    // zero, so they are held back and shown as a problem; resuming one rechecks and downloads what is gone.
    private readonly HashSet<string> _missingIds = [];

    // Those of them the user started while there was no network.
    private readonly HashSet<string> _downloadAgainIds = [];

    // MonoTorrent loads a torrent's piece map only when it starts, so we remember which torrents had data.
    private HashSet<string> _hadDataIds = [];

    // Torrents started this session: their piece map is loaded and tells whether they have data.
    private readonly HashSet<string> _startedIds = [];

    // Since when a torrent looks as if its start had broken off (see IsStuck).
    private readonly Dictionary<string, long> _stuckSince = [];

    // MonoTorrent does not save which pieces a torrent asks for first, so the adapter does.
    private Dictionary<string, DownloadOrder> _orders = [];

    // The file "Play" opens, worked out once the file list is known (it never changes).
    private readonly Dictionary<string, int?> _mediaFiles = [];

    private readonly StreamServer _streams = new();
    private bool _endingIdleStreams;

    private static readonly TimeSpan RateWindow = TimeSpan.FromSeconds(5);

    // Players keep their connection open while paused, so a stream nobody reads for this long was closed.
    private static readonly TimeSpan StreamIdleTime = TimeSpan.FromMinutes(2);

    private string StatePath => Path.Combine(_options.DataDirectory, "engine.state");

    private string OrderPath => Path.Combine(_options.DataDirectory, "download-order.txt");

    private string PausedPath => Path.Combine(_options.DataDirectory, "paused.txt");

    private string QueuedPath => Path.Combine(_options.DataDirectory, "queued.txt");

    private string HadDataPath => Path.Combine(_options.DataDirectory, "had-data.txt");

    /// <summary>Where failures go that no caller waits for.</summary>
    public Action<string, Exception?>? Log { get; init; }

    // Tests plug adapters in and out.
    internal INetworkAdapters? Adapters { get; init; }

    internal IAdapterDns? Dns { get; init; }

    internal TimeSpan? SettleTime { get; init; }

    internal TimeSpan? CheckInterval { get; init; }

    internal TimeSpan ProxyRetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    internal NetworkGate? Gate => _network?.Gate;

    public event Action<NetworkStatus>? NetworkStatusChanged;

    public NetworkStatus NetworkStatus => _network?.Status
        ?? (_options.Binding is null && _options.Proxy is null ? NetworkStatus.Unrestricted : new NetworkStatus(NetworkState.WaitingForAdapter, _options.Binding));

    private ClientEngine Engine =>
        _engine ?? throw new InvalidOperationException("Call InitializeAsync first.");

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_engine is not null)
        {
            return;
        }

        Directory.CreateDirectory(_options.DataDirectory);
        var network = new EngineNetwork(HoldAllAsync, ResumeAllAsync, Adapters, Dns, Log, SettleTime, CheckInterval) { ProxyRetryDelay = ProxyRetryDelay };
        network.StatusChanged += status => NetworkStatusChanged?.Invoke(status);
        _network = network;
        try
        {
            await InitializeAsync(network, cancellationToken);
        }
        catch when (_engine is null)
        {
            _network = null;
            await network.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(EngineNetwork network, CancellationToken cancellationToken)
    {
        // Before the engine exists: it must not do anything on a network that was not chosen.
        network.Gate.Filter = _options.IpFilter;
        await network.ConfigureAsync(_options.Binding, _options.Proxy);

        EngineSettings settings = CreateSettings();
        ClientEngine engine;
        if (File.Exists(StatePath))
        {
            try
            {
                engine = await ClientEngine.RestoreStateAsync(StatePath, network.Factories);
                await engine.UpdateSettingsAsync(settings);
            }
            catch (Exception)
            {
                // A corrupt state file must not prevent the app from starting; keep it for diagnosis.
                File.Move(StatePath, StatePath + ".corrupt", overwrite: true);
                engine = new ClientEngine(settings, network.Factories);
            }
        }
        else
        {
            engine = new ClientEngine(settings, network.Factories);
        }

        cancellationToken.ThrowIfCancellationRequested();
        _engine = engine;
        _limitedTraffic = new LimitedTraffic(Log);
        _pausedIds = await LoadIdsAsync(PausedPath);
        _queuedIds = await LoadIdsAsync(QueuedPath);
        _savedPausedIds = [.. _pausedIds];
        _savedQueuedIds = [.. _queuedIds];
        _checkIds = await LoadIdsAsync(ChecksPath);
        _savedCheckIds = [.. _checkIds];
        _hadDataIds = await LoadIdsAsync(HadDataPath);
        _orders = await LoadOrdersAsync(OrderPath);

        await PickUpMovesAsync();
        foreach (TorrentManager manager in engine.Torrents)
        {
            string id = IdOf(manager);
            TorrentPaths.RestoreFolder(manager);
            HybridTorrents.DoWithoutV2Hashes(manager);
            await HybridTorrents.LoadFastResumeAsync(manager, settings);
            if (_orders.TryGetValue(id, out DownloadOrder? order))
            {
                // Restored torrents are stopped: the only state in which MonoTorrent lets the requester change.
                await manager.ChangePickerAsync(CreateRequester(order));
            }

            if (FilesMissing(manager))
            {
                _missingIds.Add(id);
            }
        }

        await RestoreTrackersAsync();
        await StartWatchingSeedingAsync();

        // Wintor was closed before they were done. Until they are, these torrents stand still.
        _ = GoOnMovingAsync();

        lock (_idsLock)
        {
            // From here on a network that comes back starts them itself.
            _loaded = true;
            _checkIds.IntersectWith(Managers().Select(IdOf));
        }

        foreach (TorrentManager manager in Managers().Where(m => !IsToBeMoved(IdOf(m))))
        {
            SemaphoreSlim gate = GateOf(IdOf(manager));
            await gate.WaitAsync();
            try
            {
                await StartIfWantedAsync(IdOf(manager), manager);
            }
            finally
            {
                gate.Release();
            }
        }

        if (_checkIds.Count > 0)
        {
            // Wintor was closed before they were done.
            _ = GoOnCheckingAsync([.. _checkIds]);
        }
    }

    private async Task GoOnCheckingAsync(string[] ids)
    {
        try
        {
            await RecheckAsync(ids);
        }
        catch (Exception e)
        {
            Log?.Invoke("Files could not be checked.", e);
        }
    }

    /// <summary>The network went away: stops every torrent, but not for good.</summary>
    private async Task HoldAllAsync()
    {
        lock (_idsLock)
        {
            _held = true;
            _holding++;
        }

        InterruptCheck();
        try
        {
            await StopAllAsync();
        }
        finally
        {
            lock (_idsLock)
            {
                _holding--;
            }
        }
    }

    private Task StopAllAsync()
    {
        // Paused ones too when they are in the middle of a check, and failed ones: MonoTorrent opens its listeners and
        // DHT anew, on the new address, only when it starts the first torrent after all were stopped.
        // Those whose files are on their way have stopped already, and copying can take long.
        return _engine is null
            ? Task.CompletedTask
            : ForEachAsync([.. PresentIds().Where(id => !IsMoving(id))], _ => { }, SettleAsync, () => Task.CompletedTask);
    }

    /// <summary>There is a network again: starts the torrents that are wanted running.</summary>
    private Task ResumeAllAsync()
    {
        lock (_idsLock)
        {
            _held = false;
            if (!_loaded)
            {
                return Task.CompletedTask;
            }
        }

        // Those being checked or moved start when that is done.
        List<string> ids = PresentIds().Where(id => LookUp(id) is { Wanted: Wanted.Running, Missing: false } && !MustStandStill(id)).ToList();
        return ForEachAsync(ids, _ => { }, StartIfWantedAsync, () => Task.CompletedTask);
    }

    private List<string> PresentIds()
    {
        List<string> ids = Managers().Select(IdOf).ToList();
        lock (_idsLock)
        {
            return ids.Where(id => !_removingIds.Contains(id)).ToList();
        }
    }

    /// <summary>
    /// Starts a torrent nobody clicked, at launch and when the network is back. One whose files are gone waits for the
    /// user instead. Only for the holder of the torrent's gate.
    /// </summary>
    private async Task StartIfWantedAsync(string id, TorrentManager manager)
    {
        if (_closing || manager.State != TorrentState.Stopped || MustStandStill(id) || !Managers().Contains(manager))
        {
            return;
        }

        bool downloadAgain;
        lock (_idsLock)
        {
            downloadAgain = _downloadAgainIds.Contains(id);
        }

        if (!downloadAgain && FilesMissing(manager))
        {
            lock (_idsLock)
            {
                _missingIds.Add(id);
            }
        }

        // Looked up last: whoever holds or removes torrents after this waits at the gate and stops it again.
        if (LookUp(id) is not { Wanted: Wanted.Running, Missing: false, Held: false })
        {
            return;
        }

        if (downloadAgain)
        {
            await StartNowAsync(manager, id);
        }
        else
        {
            await _rooms.RunStartAsync(manager.StartAsync);
            lock (_idsLock)
            {
                _startedIds.Add(id);
            }
        }
    }

    private bool IsHeld
    {
        get
        {
            lock (_idsLock)
            {
                return _held;
            }
        }
    }

    public Task<string> AddMagnetAsync(string magnetLink, string saveDirectory, AddAs addAs = AddAs.Started)
    {
        MagnetLink magnet = MagnetLink.Parse(magnetLink.Trim());
        return AddAsync(magnet.InfoHashes, () => Engine.AddAsync(magnet, saveDirectory), saveDirectory, null, addAs);
    }

    public async Task ApplyOptionsAsync(EngineOptions options)
    {
        _options = options;
        if (_network is { } network)
        {
            // First: choosing an adapter closes the old network at once, and new settings may open new sockets. Also
            // while the engine is still loading, or it would go on with the old choice.
            network.Gate.Filter = options.IpFilter;
            await network.ConfigureAsync(options.Binding, options.Proxy);
        }

        if (_engine is not null)
        {
            await _engine.UpdateSettingsAsync(CreateSettings());
        }
    }

    public async Task<TorrentMetadata> ReadTorrentFileAsync(string torrentFilePath)
    {
        Torrent torrent = await Torrent.LoadAsync(torrentFilePath);
        return new TorrentMetadata(
            torrent.Name,
            ContentSize(torrent),
            torrent.Files.Select((f, i) => new TorrentMetadataFile(i, f.Path, f.Length)).ToList());
    }

    public async Task<string> AddTorrentFileAsync(string torrentFilePath, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, AddAs addAs = AddAs.Started)
    {
        Torrent torrent = await Torrent.LoadAsync(torrentFilePath);

        // By its path: MonoTorrent then keeps the whole file for the next launch. Of a loaded torrent it keeps only the
        // trackers and the files, and loses the v2 hashes, the web seeds and the comment.
        return await AddAsync(torrent.InfoHashes, () => Engine.AddAsync(torrentFilePath, saveDirectory), saveDirectory, priorities, addAs);
    }

    public async Task<string> AddTorrentFileAsync(ReadOnlyMemory<byte> torrentFile, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, AddAs addAs = AddAs.Started)
    {
        string path = Path.Combine(_options.DataDirectory, $"adding-{Guid.NewGuid():N}.torrent");
        try
        {
            await File.WriteAllBytesAsync(path, torrentFile);
            return await AddTorrentFileAsync(path, saveDirectory, priorities, addAs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    public bool HasTorrent(string id) => _engine is not null && !IsRemoving(id) && Managers().Any(m => IdOf(m) == id);

    private async Task<string> AddAsync(
        InfoHashes infoHashes, Func<Task<TorrentManager>> add, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities, AddAs addAs)
    {
        TorrentManager manager;
        string id = infoHashes.V1OrV2.ToHex();

        // One at a time, or the same torrent from a feed and from the user would both be new.
        await _addLock.WaitAsync();
        try
        {
            if (await FindAsync(infoHashes) is { } existing)
            {
                return IdOf(existing);
            }

            Directory.CreateDirectory(saveDirectory);

            // Before it is there: a network that comes back starts whatever is not held back.
            Want(id, addAs switch
            {
                AddAs.Queued => Wanted.Queued,
                AddAs.Paused => Wanted.Paused,
                _ => Wanted.Running,
            });
            try
            {
                manager = await add();
            }
            catch
            {
                Want(id, Wanted.Running);
                throw;
            }

            HybridTorrents.DoWithoutV2Hashes(manager);
        }
        finally
        {
            _addLock.Release();
        }

        foreach ((int index, FilePriority priority) in priorities ?? new Dictionary<int, FilePriority>())
        {
            await manager.SetFilePriorityAsync(manager.Files[index], ToEngine(priority));
        }

        await SaveIdsAsync();
        SemaphoreSlim gate = GateOf(id);
        await gate.WaitAsync();
        try
        {
            await StartIfWantedAsync(id, manager);
        }
        finally
        {
            gate.Release();
        }

        await SaveStateAsync();
        return id;
    }

    public async Task SetFilePriorityAsync(string id, IReadOnlyCollection<int> fileIndexes, FilePriority priority)
    {
        TorrentManager manager = Get(id);
        if (fileIndexes.Any(i => i < 0 || i >= manager.Files.Count))
        {
            throw new ArgumentOutOfRangeException(nameof(fileIndexes));
        }

        foreach (int index in fileIndexes)
        {
            await manager.SetFilePriorityAsync(manager.Files[index], ToEngine(priority));
        }

        await SaveStateAsync();
    }

    private static Priority ToEngine(FilePriority priority) => priority switch
    {
        FilePriority.Skip => Priority.DoNotDownload,
        FilePriority.Low => Priority.Low,
        FilePriority.High => Priority.High,
        _ => Priority.Normal,
    };

    public async Task SetSpeedLimitsAsync(string id, int maxDownloadRate, int maxUploadRate)
    {
        TorrentManager manager = Get(id);
        var settings = new TorrentSettingsBuilder(manager.Settings)
        {
            MaximumDownloadRate = Math.Max(maxDownloadRate, 0),
            MaximumUploadRate = Math.Max(maxUploadRate, 0),
        };
        await manager.UpdateSettingsAsync(settings.ToSettings());
        // Torrent settings are part of the engine state, so the limits come back after a restart.
        await SaveStateAsync();
    }

    public async Task SetDownloadOrderAsync(string id, DownloadOrder order)
    {
        TorrentManager manager = Get(id);
        if (order.IsDefault)
        {
            _orders.Remove(id);
        }
        else
        {
            _orders[id] = order;
        }

        await SaveOrdersAsync();

        // While a player streams from it, the torrent keeps the streaming requester; the order applies when it ends.
        if (!_streams.IsServing(id))
        {
            await ChangeRequesterAsync(manager, CreateRequester(order));
        }
    }

    public async Task<Uri> StreamFileAsync(string id, int fileIndex)
    {
        TorrentManager manager = Get(id);
        if (!manager.HasMetadata)
        {
            throw new InvalidOperationException("The torrent's files are not known yet.");
        }

        if (fileIndex < 0 || fileIndex >= manager.Files.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(fileIndex));
        }

        if (IsHeld)
        {
            // It could not start, and a player would wait for a link that gives nothing.
            throw new InvalidOperationException("Torrents are waiting for the network.");
        }

        if (IsToBeMoved(id))
        {
            throw new InvalidOperationException("The torrent's files are being moved.");
        }

        // Playing does not wait for a check.
        lock (_idsLock)
        {
            EndCheck(id);
        }

        // MonoTorrent streams one file per torrent; the previous link ends.
        _streams.Remove(id);
        ITorrentManagerFile file = manager.Files[fileIndex];
        if (file.Priority == Priority.DoNotDownload)
        {
            await manager.SetFilePriorityAsync(file, Priority.Normal);
        }

        if (manager.StreamProvider is null)
        {
            await ChangeRequesterAsync(manager, new StreamingPieceRequester());
        }

        // Playing means downloading: a paused torrent resumes.
        await this.StartAsync(id);

        // No prebuffering: the link is ready at once, and the player waits for the pieces it reads.
        Stream stream = await manager.StreamProvider!.CreateStreamAsync(file, prebuffer: false);
        await SaveStateAsync();
        return _streams.Add(id, stream, file.Path);
    }

    public async Task<TorrentDetails?> GetDetailsAsync(string id)
    {
        TorrentManager? manager = _engine is null ? null : Managers().FirstOrDefault(t => IdOf(t) == id);
        if (manager is null)
        {
            return null;
        }

        List<PeerId> peers = manager.State is TorrentState.Downloading or TorrentState.Seeding or TorrentState.Metadata
            ? await manager.GetPeersAsync()
            : [];
        List<PeerId> connected = peers.Where(p => p.IsConnected).ToList();

        // Piece maps only exist once the metadata is known.
        int pieceCount = manager.HasMetadata ? manager.Bitfield.Length : 0;
        ReadOnlyBitField own = manager.Bitfield;
        var copies = new int[pieceCount];
        foreach (PeerId peer in connected)
        {
            if (peer.BitField.Length != pieceCount)
            {
                continue;
            }

            for (int i = 0; i < pieceCount; i++)
            {
                if (peer.BitField[i])
                {
                    copies[i]++;
                }
            }
        }

        TorrentSnapshot summary = ToSnapshot(manager);
        bool running = manager.State is TorrentState.Downloading or TorrentState.Seeding or TorrentState.Metadata or TorrentState.Hashing;
        long pieceLength = manager.Torrent?.PieceLength ?? 0;

        return new TorrentDetails(
            Summary: summary,
            InfoHash: id,
            MagnetLink: manager.MagnetLink?.ToV1String(),
            Comment: string.IsNullOrWhiteSpace(manager.Torrent?.Comment) ? null : manager.Torrent.Comment,
            CreatedOn: manager.Torrent is { CreationDate: var created } && created > DateTime.UnixEpoch ? created : null,
            IsPrivate: manager.Torrent?.IsPrivate ?? false,
            Files: manager.Files.Select((f, i) => new TorrentFileEntry(
                i,
                f.Path,
                f.Length,
                f.BitField.Length == 0 ? 0 : f.BitField.PercentComplete / 100.0,
                f.Priority switch
                {
                    Priority.DoNotDownload => FilePriority.Skip,
                    Priority.Lowest or Priority.Low => FilePriority.Low,
                    Priority.High or Priority.Highest or Priority.Immediate => FilePriority.High,
                    _ => FilePriority.Normal,
                })
                {
                    FullPath = f.FullPath,
                }).ToList(),
            Peers: connected.Select(p => new PeerEntry(
                p.Uri.Host + ":" + p.Uri.Port,
                p.ClientApp.ToString(),
                p.BitField.Length == 0 ? 0 : p.BitField.PercentComplete / 100.0,
                p.Monitor.DownloadRate,
                p.Monitor.UploadRate,
                p.IsSeeder,
                p.ConnectionDirection == Direction.Incoming,
                p.EncryptionType is not EncryptionType.PlainText)).ToList(),
            Trackers: manager.TrackerManager.Tiers
                .SelectMany(tier => tier.Trackers)
                .Select(t => new TrackerEntry(
                    t.Uri.OriginalString,
                    t.Status switch
                    {
                        TrackerState.Connecting => TrackerStatus.Connecting,
                        TrackerState.Ok => TrackerStatus.Working,
                        TrackerState.Offline => TrackerStatus.Offline,
                        TrackerState.InvalidResponse => TrackerStatus.Error,
                        _ => TrackerStatus.Unknown,
                    },
                    string.IsNullOrEmpty(t.FailureMessage) ? (string.IsNullOrEmpty(t.WarningMessage) ? null : t.WarningMessage) : t.FailureMessage))
                .ToList())
        {
            Transfer = new TransferInfo(
                TimeActive: running && manager.StartTime > DateTime.MinValue ? DateTime.Now - manager.StartTime : TimeSpan.Zero,
                Downloaded: manager.Monitor.DataBytesReceived,
                Uploaded: summary.Seeding.Uploaded,
                Remaining: Math.Max(summary.TotalSize - summary.DownloadedBytes, 0),
                Wasted: manager.HashFails * pieceLength,
                PieceCount: pieceCount,
                PieceLength: pieceLength,
                ConnectedSeeds: connected.Count(p => p.IsSeeder),
                ConnectedLeechers: connected.Count(p => !p.IsSeeder)),
            Downloaded = PieceMap.Fold(pieceCount, i => own[i]),
            Available = PieceMap.Fold(pieceCount, i => own[i] || copies[i] > 0),
            Availability = PieceMap.DistributedCopies(copies),
        };
    }

    private enum Wanted
    {
        Running,
        Paused,
        Queued,
    }

    public Task StartAsync(IReadOnlyCollection<string> ids) => SwitchAsync(ids, Wanted.Running);

    public Task PauseAsync(IReadOnlyCollection<string> ids) => SwitchAsync(ids, Wanted.Paused);

    public Task QueueAsync(IReadOnlyCollection<string> ids) => SwitchAsync(ids, Wanted.Queued);

    public async Task RemoveAsync(IReadOnlyCollection<string> ids, bool deleteFiles)
    {
        await ForEachAsync(
            ids,
            id =>
            {
                _removingIds.Add(id);
                EndCheck(id);
                EndMove(id);
                // The player holds the files open; deleting them must not fail because of it.
                _streams.Remove(id);
            },
            async (id, manager) =>
            {
                try
                {
                    await SettleAsync(id, manager);
                    await Engine.RemoveAsync(manager, deleteFiles ? RemoveMode.CacheDataAndDownloadedData : RemoveMode.CacheDataOnly);
                    lock (_idsLock)
                    {
                        _missingIds.Remove(id);
                        _downloadAgainIds.Remove(id);
                        _pausedIds.Remove(id);
                        _queuedIds.Remove(id);
                        _startedIds.Remove(id);
                    }
                }
                finally
                {
                    // Failed: it shows up again.
                    lock (_idsLock)
                    {
                        _removingIds.Remove(id);
                    }
                }
            },
            async () =>
            {
                HashSet<string> left = Managers().Select(IdOf).ToHashSet();
                if (ids.Count(id => !left.Contains(id) && _orders.Remove(id)) > 0)
                {
                    await SaveOrdersAsync();
                }

                await ForgetTrackersAsync(id => ids.Contains(id) && !left.Contains(id));
                await ForgetSeedingAsync(id => ids.Contains(id) && !left.Contains(id));
                await SaveIdsAsync();
                await SaveStateAsync();
            });
    }

    /// <summary>
    /// Notes what the torrents should be, which is what they show from now on, and then brings them there side by side.
    /// </summary>
    private Task SwitchAsync(IReadOnlyCollection<string> ids, Wanted wanted)
    {
        var wasPaused = new HashSet<string>();
        return ForEachAsync(
            ids,
            id =>
            {
                if (_pausedIds.Contains(id))
                {
                    wasPaused.Add(id);
                }

                Want(id, wanted);
                if (wanted == Wanted.Paused)
                {
                    EndCheck(id);
                }

                if (_held && wanted == Wanted.Running)
                {
                    // Asked for by hand, so it starts with the others although its files are gone.
                    if (_missingIds.Remove(id))
                    {
                        _downloadAgainIds.Add(id);
                    }
                }
            },
            async (id, manager) =>
            {
                try
                {
                    await SettleAsync(id, manager);
                }
                catch (Exception) when (wanted == Wanted.Running && wasPaused.Contains(id))
                {
                    // Could not start (its drive is gone, say): it is still paused, not mysteriously stopped.
                    lock (_idsLock)
                    {
                        if (WantedOf(id) == Wanted.Running)
                        {
                            Want(id, Wanted.Paused);
                        }
                    }

                    throw;
                }
            },
            SaveIdsAsync,
            SaveIdsAsync);
    }

    /// <summary>
    /// Runs an action on many torrents: <paramref name="note"/> for all of them before this returns (holding the lock),
    /// then <paramref name="action"/> side by side, each with its torrent to itself (unless it sees to that), and <paramref name="save"/> once at
    /// the end. Failures are collected; they do not stop the others.
    /// </summary>
    private async Task ForEachAsync(
        IReadOnlyCollection<string> ids,
        Action<string> note,
        Func<string, TorrentManager, Task> action,
        Func<Task> save,
        Func<Task>? saveFirst = null,
        bool takesGate = true)
    {
        var failures = new ConcurrentQueue<TorrentFailure>();
        var torrents = new List<(string Id, TorrentManager Manager)>();
        Dictionary<string, TorrentManager> managers = Managers().ToDictionary(IdOf);
        lock (_idsLock)
        {
            foreach (string id in ids.Distinct())
            {
                if (!managers.TryGetValue(id, out TorrentManager? manager) || _removingIds.Contains(id))
                {
                    failures.Enqueue(new(id, new KeyNotFoundException($"Torrent {id} is not in the engine.")));
                    continue;
                }

                note(id);
                _switching[id] = _switching.GetValueOrDefault(id) + 1;
                torrents.Add((id, manager));
            }
        }

        // Not on the caller's thread: checking folders on a sleeping disk would freeze the window.
        Task all = Task.WhenAll(torrents.Select(t => Task.Run(async () =>
        {
            try
            {
                await (takesGate ? WithGateAsync(t.Id, () => action(t.Id, t.Manager)) : action(t.Id, t.Manager));
            }
            catch (Exception e)
            {
                failures.Enqueue(new(t.Id, e));
            }
            finally
            {
                lock (_idsLock)
                {
                    if (--_switching[t.Id] == 0)
                    {
                        _switching.Remove(t.Id);
                    }
                }
            }
        })));

        try
        {
            // Wintor may be closed before the last torrent got there.
            await (saveFirst?.Invoke() ?? Task.CompletedTask);
        }
        finally
        {
            await all;
        }

        await save();
        if (!failures.IsEmpty)
        {
            throw new TorrentActionException([.. failures]);
        }
    }

    /// <summary>
    /// Brings a torrent to what is wanted of it. That can change on the way (pause, start, pause again), so it is looked
    /// up before every step. Only for the holder of the torrent's gate.
    /// </summary>
    private async Task SettleAsync(string id, TorrentManager manager)
    {
        if (!Managers().Contains(manager))
        {
            // Removed while this action waited for its turn: nothing left to start or stop.
            return;
        }

        // A torrent that is starting or checking its files can switch itself back on right after it was stopped: then
        // look again a moment later.
        bool lookAgain = false;
        for (int waits = 0; ;)
        {
            TorrentState state = manager.State;
            bool removing;
            bool standsStill;
            lock (_idsLock)
            {
                removing = _removingIds.Contains(id);
                standsStill = _held || StandsStill(id);
            }

            if (_closing && !removing)
            {
                return;
            }

            // Without a network or before work on its files, as when removing: stopped for real, whatever it was doing.
            bool mustStop = removing || standsStill;
            Wanted wanted = mustStop ? Wanted.Queued : WantedOf(id);
            bool running = state is not (TorrentState.Stopped or TorrentState.Error or TorrentState.Paused or TorrentState.HashingPaused);
            if (state == TorrentState.Stopping)
            {
                await Task.Delay(20);
            }
            else if (wanted == Wanted.Running)
            {
                if (state is TorrentState.Error or TorrentState.Paused)
                {
                    // Error: clears the error so the manager can start again (e.g. after the user freed disk space).
                    // Paused: MonoTorrent resumes a pause in a fresh mode that counts the written blocks of each piece
                    // from zero but keeps the piece picker, which already counts the blocks received before. A piece the
                    // pause caught half-written is then never hash checked and never asked for again, and the torrent
                    // sits at 99 % with seeds connected. That is why pausing stops a torrent (below): a real start sets
                    // the picker up again from what is on disk.
                    await StopNowAsync(manager);
                }
                else if (running)
                {
                    return;
                }
                else
                {
                    await StartNowAsync(manager, id);
                }
            }
            else if (state == TorrentState.Starting && waits < 250)
            {
                // Over in moments, and stopping in the middle does not hold.
                waits++;
                lookAgain = true;
                await Task.Delay(20);
            }
            else if (state == TorrentState.Hashing && wanted == Wanted.Paused)
            {
                // The one real pause: stopping would throw the check away.
                await manager.PauseAsync();
                lookAgain = true;
                await Task.Delay(20);
            }
            else if (running || state == TorrentState.Paused
                || (wanted == Wanted.Queued && state == TorrentState.HashingPaused) || (mustStop && state == TorrentState.Error))
            {
                lookAgain |= state is TorrentState.Hashing or TorrentState.Starting;
                await StopNowAsync(manager);
            }
            else if (lookAgain)
            {
                lookAgain = false;
                await Task.Delay(200);
            }
            else
            {
                return;
            }
        }
    }

    /// <summary>
    /// Stops a torrent without waiting for its trackers. They are still told, in the background, but one that is slow or
    /// down takes from seconds up to a minute to answer.
    /// </summary>
    private async Task StopNowAsync(TorrentManager manager)
    {
        try
        {
            await _rooms.RunStopAsync(() => manager.StopAsync(TimeSpan.Zero));
        }
        catch (IOException) when (manager.State == TorrentState.Stopped)
        {
            // It stopped but could not write what it has (it was just deleting the older file): the next start checks
            // the files instead.
        }
    }

    private async Task StartNowAsync(TorrentManager manager, string id)
    {
        // The folder may have been deleted while the torrent was stopped.
        Directory.CreateDirectory(manager.SavePath);
        bool missing;
        lock (_idsLock)
        {
            missing = _missingIds.Contains(id);
        }

        if (manager.State == TorrentState.Stopped && (missing || FilesMissing(manager)))
        {
            // Starting then checks what is really there and downloads the rest.
            await manager.SetNeedsHashCheckAsync();
        }

        await _rooms.RunStartAsync(manager.StartAsync);
        lock (_idsLock)
        {
            _missingIds.Remove(id);
            _downloadAgainIds.Remove(id);
            _startedIds.Add(id);
        }
    }

    private SemaphoreSlim GateOf(string id) => _gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));

    private void Want(string id, Wanted wanted)
    {
        lock (_idsLock)
        {
            _pausedIds.Remove(id);
            _queuedIds.Remove(id);
            if (wanted != Wanted.Running)
            {
                (wanted == Wanted.Paused ? _pausedIds : _queuedIds).Add(id);
            }
            else
            {
                SeedAnew(id);
            }
        }
    }

    private Wanted WantedOf(string id) => LookUp(id).Wanted;

    private (Wanted Wanted, bool Switching, bool Missing, bool Held) LookUp(string id)
    {
        lock (_idsLock)
        {
            Wanted wanted = _queuedIds.Contains(id) ? Wanted.Queued : _pausedIds.Contains(id) ? Wanted.Paused : Wanted.Running;
            return (wanted, _switching.ContainsKey(id), _missingIds.Contains(id), _held);
        }
    }

    private bool IsSwitching()
    {
        lock (_idsLock)
        {
            return _switching.Count > 0;
        }
    }

    public IReadOnlyList<TorrentSnapshot> GetSnapshots()
    {
        if (_engine is null)
        {
            return [];
        }

        HashSet<string> removing;
        lock (_idsLock)
        {
            removing = [.. _removingIds];
        }

        List<TorrentManager> managers = Managers().Where(m => !removing.Contains(IdOf(m))).ToList();
        var snapshots = managers.Select(ToSnapshot).ToList();
        foreach (string id in _rates.Keys.Except(snapshots.Select(s => s.Id)).ToList())
        {
            _rates.Remove(id);
            _mediaFiles.Remove(id);
            _stuckSince.Remove(id);
        }

        foreach (TorrentManager manager in managers.Where(m => !MustStandStill(IdOf(m)) && IsStuck(m)))
        {
            _stuckSince.Remove(IdOf(manager));
            _ = StartAgainAsync(IdOf(manager));
        }

        // Asked for once a second anyway, so this is where closed players are noticed.
        if (!_endingIdleStreams && _streams.IdleTorrents(StreamIdleTime) is { Count: > 0 } idle)
        {
            _ = EndStreamsAsync(idle);
        }

        return snapshots;
    }

    /// <summary>
    /// MonoTorrent writes what a torrent has when it starts, nobody hears if that fails, and the torrent then stays at
    /// "checking, 100 %" for good. It fails when <see cref="SaveStateAsync"/> writes the same file at that moment (or a
    /// virus scanner reads it). The files are checked by then, so what is left takes moments.
    /// </summary>
    private bool IsStuck(TorrentManager manager)
    {
        string id = IdOf(manager);
        if (manager is not { HashChecked: true, State: TorrentState.Hashing or TorrentState.Starting })
        {
            _stuckSince.Remove(id);
            return false;
        }

        // Starting looks for the files first, and their disk may have to wake up.
        TimeSpan patience = TimeSpan.FromSeconds(manager.State == TorrentState.Hashing ? 1 : 15);
        long now = Environment.TickCount64;
        return !_stuckSince.TryAdd(id, now) && now - _stuckSince[id] >= patience.TotalMilliseconds;
    }

    private async Task StartAgainAsync(string id)
    {
        try
        {
            await ForEachAsync(
                [id],
                _ => { },
                async (_, manager) =>
                {
                    if (manager is { HashChecked: true, State: TorrentState.Hashing or TorrentState.Starting })
                    {
                        await StopNowAsync(manager);
                    }

                    // Its files are checked, so it does not start over.
                    await SettleAsync(id, manager);
                },
                () => Task.CompletedTask);
        }
        catch (Exception e)
        {
            Log?.Invoke("A torrent whose start broke off could not start again.", e);
        }
    }

    public async Task SaveStateAsync()
    {
        if (_engine is null)
        {
            return;
        }

        await _filesLock.WaitAsync();
        try
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await _engine.SaveStateAsync(StatePath);
                    break;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 10)
                {
                    // It also writes what every torrent has, and trips over one that is writing the same file as it starts,
                    // or deleting it: Windows then says "access denied".
                    await Task.Delay(50);
                }
            }

            // Torrents not started this session keep what we knew about them.
            HashSet<string> hadData;
            lock (_idsLock)
            {
                hadData = Managers()
                    .Where(t => t.Bitfield.TrueCount > 0 || (!_startedIds.Contains(IdOf(t)) && _hadDataIds.Contains(IdOf(t))))
                    .Select(IdOf)
                    .ToHashSet();
                if (hadData.SetEquals(_hadDataIds))
                {
                    return;
                }

                _hadDataIds = hadData;
            }

            await File.WriteAllLinesAsync(HadDataPath, hadData);
        }
        finally
        {
            _filesLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_engine is null)
        {
            return;
        }

        _streams.Dispose();

        // Torrents still on their way to started or stopped stay as they are: what was wanted is saved, and the next
        // launch goes by that. Removing is finished, or they would come back.
        _closing = true;
        InterruptCheck();
        InterruptMoves();
        await StopWatchingSeedingAsync();
        for (int i = 0; i < 250 && IsSwitching(); i++)
        {
            await Task.Delay(20);
        }

        try
        {
            // Save before stopping so torrents that were running restart automatically next launch.
            await SaveIdsAsync();
            await SaveStateAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // It is saved after every change too, so there is an earlier one; the torrents must still stop.
        }

        try
        {
            // A moment for the trackers to hear about it; one that is down must not keep Wintor from quitting.
            await _engine.StopAllAsync(TimeSpan.FromSeconds(2));
        }
        catch (Exception e) when (e is TorrentException or IOException)
        {
            // One was already stopping, or could not write what it has. The others have stopped.
        }
        finally
        {
            _engine.Dispose();
            _engine = null;
            await _limitedTraffic!.DisposeAsync();

            // Last: until here it carried the goodbyes to the trackers. Those still waiting for an answer end now.
            await _network!.DisposeAsync();
        }
    }

    private EngineSettings CreateSettings() =>
        new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(_options.DataDirectory, "cache"),
            AutoSaveLoadFastResume = true,
            AutoSaveLoadMagnetLinkMetadata = true,
            AutoSaveLoadDhtCache = true,
            AllowPortForwarding = true,
            MaximumDownloadRate = _options.MaxDownloadRate,
            MaximumUploadRate = _options.MaxUploadRate,
            ListenEndPoints = new Dictionary<string, IPEndPoint>
            {
                ["ipv4"] = new(IPAddress.Any, _options.ListenPort),
                ["ipv6"] = new(IPAddress.IPv6Any, _options.ListenPort),
            },
            DhtEndPoint = new IPEndPoint(IPAddress.Any, _options.ListenPort),
        }.ToSettings();

    /// <summary>
    /// The torrent if it was already added. One that is just being removed is waited for, until nothing of it is left:
    /// it is added anew.
    /// </summary>
    private async Task<TorrentManager?> FindAsync(InfoHashes infoHashes)
    {
        while (IsRemoving(infoHashes.V1OrV2.ToHex()))
        {
            await Task.Delay(20);
        }

        return Managers().FirstOrDefault(t => t.InfoHashes.V1OrV2.Equals(infoHashes.V1OrV2));
    }

    private bool IsRemoving(string id)
    {
        lock (_idsLock)
        {
            return _removingIds.Contains(id);
        }
    }

    /// <summary>A copy: torrents come and go on MonoTorrent's own thread while others look through the list.</summary>
    private TorrentManager[] Managers()
    {
        while (true)
        {
            try
            {
                return [.. Engine.Torrents.ToList()];
            }
            catch (Exception e) when (e is InvalidOperationException or ArgumentException && _engine is not null)
            {
                // Changed while it was copied.
            }
        }
    }

    private static async Task<HashSet<string>> LoadIdsAsync(string path)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        try
        {
            return (await File.ReadAllLinesAsync(path)).Where(l => l.Length > 0).ToHashSet();
        }
        catch (IOException)
        {
            return [];
        }
    }

    /// <summary>Writes which torrents are paused, queued and to be checked, if that changed.</summary>
    private async Task SaveIdsAsync()
    {
        await _filesLock.WaitAsync();
        try
        {
            HashSet<string> paused, queued, checks;
            lock (_idsLock)
            {
                paused = [.. _pausedIds];
                queued = [.. _queuedIds];
                checks = [.. _checkIds];
            }

            if (!paused.SetEquals(_savedPausedIds))
            {
                await File.WriteAllLinesAsync(PausedPath, paused);
                _savedPausedIds = paused;
            }

            if (!queued.SetEquals(_savedQueuedIds))
            {
                await File.WriteAllLinesAsync(QueuedPath, queued);
                _savedQueuedIds = queued;
            }

            if (!checks.SetEquals(_savedCheckIds))
            {
                await File.WriteAllLinesAsync(ChecksPath, checks);
                _savedCheckIds = checks;
            }
        }
        finally
        {
            _filesLock.Release();
        }
    }

    private static IPieceRequester CreateRequester(DownloadOrder order) =>
        order.IsDefault ? new StandardPieceRequester(PieceRequesterSettings.Default) : new OrderedPieceRequester(order);

    /// <summary>
    /// MonoTorrent swaps a torrent's requester only while it is stopped: a running torrent stops (dropping its peers
    /// for a moment) and starts again. A paused one stays stopped, which looks the same.
    /// </summary>
    private async Task ChangeRequesterAsync(TorrentManager manager, IPieceRequester requester)
    {
        SemaphoreSlim gate = GateOf(IdOf(manager));
        await gate.WaitAsync();
        try
        {
            await ChangeRequesterCoreAsync(manager, requester);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ChangeRequesterCoreAsync(TorrentManager manager, IPieceRequester requester)
    {
        bool resume = manager.State is TorrentState.Downloading or TorrentState.Seeding or TorrentState.Metadata
            or TorrentState.Starting or TorrentState.Hashing or TorrentState.FetchingHashes;
        // A torrent that is still starting (checking its files) can switch itself back on right after it stopped, so
        // stopping and swapping are retried until the swap lands.
        for (int attempt = 1; ; attempt++)
        {
            if (manager.State is TorrentState.Stopping)
            {
                await Task.Delay(100);
                continue;
            }

            if (manager.State != TorrentState.Stopped)
            {
                await StopNowAsync(manager);
            }

            try
            {
                await manager.ChangePickerAsync(requester);
                break;
            }
            catch (InvalidOperationException) when (attempt < 20)
            {
                await Task.Delay(100);
            }
        }

        // Paused, queued or without a network meanwhile: that action waits at the gate and has nothing left to stop.
        if (resume && WantedOf(IdOf(manager)) == Wanted.Running && !IsHeld)
        {
            await StartNowAsync(manager, IdOf(manager));
        }
    }

    /// <summary>The players of these torrents were closed: end their links and go back to the chosen order.</summary>
    private async Task EndStreamsAsync(IReadOnlyList<string> ids)
    {
        _endingIdleStreams = true;
        try
        {
            foreach (string id in ids)
            {
                _streams.Remove(id);
                if (_engine is not null && Managers().FirstOrDefault(t => IdOf(t) == id) is { } manager)
                {
                    await ChangeRequesterAsync(manager, CreateRequester(_orders.GetValueOrDefault(id, DownloadOrder.Default)));
                }
            }
        }
        catch (Exception)
        {
            // The torrent was removed meanwhile; the next restart applies the order anyway.
        }
        finally
        {
            _endingIdleStreams = false;
        }
    }

    // One line per torrent with a non-default order: "<id> sequential first-last" (either word may be missing).
    private static async Task<Dictionary<string, DownloadOrder>> LoadOrdersAsync(string path)
    {
        var orders = new Dictionary<string, DownloadOrder>();
        foreach (string line in await LoadIdsAsync(path))
        {
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var order = new DownloadOrder(parts.Contains("sequential"), parts.Contains("first-last"));
            if (parts.Length > 0 && !order.IsDefault)
            {
                orders[parts[0]] = order;
            }
        }

        return orders;
    }

    private Task SaveOrdersAsync() =>
        File.WriteAllLinesAsync(OrderPath, _orders.Select(p => string.Join(' ', new[]
        {
            p.Key,
            p.Value.Sequential ? "sequential" : null,
            p.Value.FirstAndLastPiecesFirst ? "first-last" : null,
        }.Where(w => w is not null))));

    private int? MediaFileOf(TorrentManager manager, string id)
    {
        if (!manager.HasMetadata)
        {
            return null;
        }

        if (!_mediaFiles.TryGetValue(id, out int? index))
        {
            index = MediaFiles.MainFile(manager.Files.Select((f, i) => (i, f.Path, f.Length)));
            _mediaFiles[id] = index;
        }

        return index;
    }

    /// <summary>True when the torrent had downloaded data but none of its files are on disk any more.</summary>
    private bool FilesMissing(TorrentManager manager) =>
        manager.HasMetadata
        && (manager.Bitfield.TrueCount > 0 || HadData(IdOf(manager)))
        && !manager.Files.Any(f => File.Exists(f.DownloadCompleteFullPath) || File.Exists(f.DownloadIncompleteFullPath));

    private bool HadData(string id)
    {
        lock (_idsLock)
        {
            return _hadDataIds.Contains(id);
        }
    }

    private TorrentManager Get(string id) =>
        Managers().FirstOrDefault(t => IdOf(t) == id)
        ?? throw new KeyNotFoundException($"Torrent {id} is not in the engine.");

    private static string IdOf(TorrentManager manager) => manager.InfoHashes.V1OrV2.ToHex();

    // Torrent.Size includes the padding hybrid v1/v2 torrents insert between files; users care about real files.
    private static long ContentSize(Torrent torrent) => torrent.Files.Sum(f => f.Length);

    // Progress and size count only the files the user wants, as MonoTorrent does when it switches to seeding: with
    // skipped files, the rest being in is "done", not "100%" with megabytes still left to download.
    private static double SelectedProgress(TorrentManager manager) =>
        HasSelectedFiles(manager) ? manager.PartialProgress : manager.Progress;

    private static long SelectedSize(TorrentManager manager, Torrent torrent) =>
        HasSelectedFiles(manager)
            ? manager.Files.Where(f => f.Priority != Priority.DoNotDownload).Sum(f => f.Length)
            : ContentSize(torrent);

    // Every file skipped is not a real selection (the torrent then wants nothing): show the whole torrent instead.
    private static bool HasSelectedFiles(TorrentManager manager) =>
        manager.Files.Any(f => f.Priority != Priority.DoNotDownload);

    private TorrentSnapshot ToSnapshot(TorrentManager manager)
    {
        string id = IdOf(manager);
        if (!_rates.TryGetValue(id, out (RateMeter Down, RateMeter Up) rate))
        {
            rate = (new RateMeter(RateWindow), new RateMeter(RateWindow));
            _rates[id] = rate;
        }

        var now = TimeSpan.FromMilliseconds(Environment.TickCount64);
        (Wanted wanted, bool switching, bool missing, bool held) = LookUp(id);
        FileWork? work;
        double progress;
        lock (_idsLock)
        {
            work = WorkOn(id, wanted == Wanted.Running);

            // While its files are checked, MonoTorrent counts from zero.
            progress = _check is { } check && check.Id == id ? check.KnownProgress : SelectedProgress(manager) / 100.0;
        }

        TorrentStatus status = work is not null ? (work.Kind == FileWorkKind.Move ? TorrentStatus.Moving : TorrentStatus.Checking) : StatusOf(manager.State, wanted, switching, missing, held);
        return new(
            Id: id,
            Name: manager.Name,
            Status: status,
            Progress: progress,
            TotalSize: manager.Torrent is { } torrent ? SelectedSize(manager, torrent) : manager.MagnetLink?.Size ?? 0,
            DownloadRate: rate.Down.Sample(manager.Monitor.DataBytesReceived, now),
            UploadRate: rate.Up.Sample(manager.Monitor.DataBytesSent, now),
            Seeds: manager.Peers.Seeds,
            Leechers: manager.Peers.Leechs,
            SavePath: manager.SavePath,
            ErrorMessage: manager.Error?.Exception?.Message)
        {
            ContentPath = manager.ContainingDirectory,
            HasMetadata = manager.HasMetadata,
            FileWork = work,
            DownloadLimit = manager.Settings.MaximumDownloadRate,
            UploadLimit = manager.Settings.MaximumUploadRate,
            Seeding = SeedingOf(id, standsStill: wanted == Wanted.Paused),
            Order = _orders.GetValueOrDefault(id, DownloadOrder.Default),
            MediaFileIndex = MediaFileOf(manager, id),
            Problem = status != TorrentStatus.Error ? TorrentProblem.None
                : missing ? TorrentProblem.FilesMissing
                : manager.State == TorrentState.Error ? TorrentProblems.Classify(manager.Error?.Exception)
                : TorrentProblem.None,
        };
    }

    /// <summary>
    /// MonoTorrent has no queue and restores every torrent as stopped, so a stopped torrent reads as what the user or
    /// the queue made it. While it is on its way there, it already shows as what was asked for.
    /// Without a network the ones that should run wait for it.
    /// </summary>
    private static TorrentStatus StatusOf(TorrentState state, Wanted wanted, bool switching, bool missing, bool held)
    {
        if (held && wanted == Wanted.Running && !missing)
        {
            return TorrentStatus.WaitingForNetwork;
        }

        if (switching && wanted == Wanted.Running)
        {
            return state is TorrentState.Stopped or TorrentState.Stopping or TorrentState.Paused or TorrentState.HashingPaused or TorrentState.Error
                ? TorrentStatus.Starting
                : ToStatus(state);
        }

        return missing ? TorrentStatus.Error
            : state != TorrentState.Stopped && (!switching || state == TorrentState.Error) ? ToStatus(state)
            : wanted switch
            {
                Wanted.Queued => TorrentStatus.Queued,
                Wanted.Paused => TorrentStatus.Paused,
                _ => TorrentStatus.Stopped,
            };
    }

    private static TorrentStatus ToStatus(TorrentState state) => state switch
    {
        TorrentState.Stopped => TorrentStatus.Stopped,
        TorrentState.Paused => TorrentStatus.Paused,
        TorrentState.Starting => TorrentStatus.Starting,
        TorrentState.Metadata => TorrentStatus.FetchingMetadata,
        TorrentState.FetchingHashes => TorrentStatus.FetchingMetadata,
        TorrentState.Hashing => TorrentStatus.Checking,
        TorrentState.HashingPaused => TorrentStatus.Paused,
        TorrentState.Downloading => TorrentStatus.Downloading,
        TorrentState.Seeding => TorrentStatus.Seeding,
        TorrentState.Stopping => TorrentStatus.Stopping,
        TorrentState.Error => TorrentStatus.Error,
        _ => TorrentStatus.Stopped,
    };
}
