namespace Wintor.Core;

/// <summary>What a torrent does once it is added.</summary>
public enum AddAs
{
    Started,

    /// <summary>Waits in the download queue, as after <see cref="ITorrentEngine.QueueAsync"/>. Never connects before.</summary>
    Queued,

    /// <summary>Waits for the user, as after <see cref="ITorrentEngine.PauseAsync"/>. Never connects before.</summary>
    Paused,
}

/// <summary>
/// The only way the app talks to a BitTorrent implementation.
/// Keeps the UI independent of the concrete engine (MonoTorrent today, maybe libtorrent later).
/// </summary>
public interface ITorrentEngine : IAsyncDisposable
{
    /// <summary>Loads saved torrents and starts listening for peers.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Applies changed limits, port, network adapter and IP filter while running.</summary>
    Task ApplyOptionsAsync(EngineOptions options);

    /// <summary>
    /// The network torrents use, or why they wait for it (<see cref="TorrentStatus.WaitingForNetwork"/>). Starting,
    /// pausing and queueing work meanwhile and take effect when it is there.
    /// </summary>
    NetworkStatus NetworkStatus { get; }

    /// <summary>Raised on any thread.</summary>
    event Action<NetworkStatus>? NetworkStatusChanged;

    /// <summary>
    /// Adds a magnet link. Returns the torrent id. A torrent that is there already returns its existing id and stays
    /// exactly as it is: its folder, its files and whether it runs.
    /// </summary>
    Task<string> AddMagnetAsync(string magnetLink, string saveDirectory, AddAs addAs = AddAs.Started);

    /// <summary>Reads a .torrent file without adding it, so the user can pick files.</summary>
    Task<TorrentMetadata> ReadTorrentFileAsync(string torrentFilePath);

    /// <summary>
    /// Adds a .torrent file. <paramref name="priorities"/> has the files that are not <see cref="FilePriority.Normal"/>,
    /// by index. Returns the torrent id; for one that is there already see <see cref="AddMagnetAsync"/>.
    /// </summary>
    Task<string> AddTorrentFileAsync(string torrentFilePath, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, AddAs addAs = AddAs.Started);

    /// <summary>The same for the content of a .torrent file that is not on disk (it came from a feed, say).</summary>
    Task<string> AddTorrentFileAsync(ReadOnlyMemory<byte> torrentFile, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, AddAs addAs = AddAs.Started);

    /// <summary>Whether a torrent with this id is there (and not just being removed).</summary>
    bool HasTorrent(string id);

    // Start, pause, queue and remove take any number of torrents and handle them side by side. By the time the call
    // returns its task, GetSnapshots already shows what was asked for; the task ends when the torrents got there. Of
    // several calls for one torrent the last wins. One that fails does not hold up or undo the others: a
    // TorrentActionException names the failed ones at the end. For a single torrent see TorrentEngineExtensions.

    /// <summary>Starts paused, stopped, queued or failed torrents.</summary>
    Task StartAsync(IReadOnlyCollection<string> ids);

    Task PauseAsync(IReadOnlyCollection<string> ids);

    /// <summary>
    /// Holds torrents back in the download queue: they stop, show as <see cref="TorrentStatus.Queued"/> and stay
    /// stopped across restarts until started. The app decides when (<see cref="DownloadQueue"/>).
    /// </summary>
    Task QueueAsync(IReadOnlyCollection<string> ids);

    /// <summary>Stops and removes torrents, optionally deleting the downloaded files.</summary>
    Task RemoveAsync(IReadOnlyCollection<string> ids, bool deleteFiles);

    /// <summary>
    /// Reads all files of torrents again and compares them with what the torrent says, one torrent after the other. They
    /// stand still meanwhile and then go on as they were: running, queued or paused. What is damaged or gone is downloaded
    /// again, by running torrents at once. The task ends when all are checked; a check that Wintor's end broke off goes on
    /// at the next launch. Pausing, removing and playing a torrent end its check.
    /// </summary>
    Task RecheckAsync(IReadOnlyCollection<string> ids);

    /// <summary>Ends checks: the torrents go on as before them, with what they had.</summary>
    Task CancelRecheckAsync(IReadOnlyCollection<string> ids);

    /// <summary>
    /// Moves what torrents have on disk to another folder, one torrent after the other, and lets them go on from there as
    /// they were: running, queued or paused. Nothing in the new folder is replaced, and a torrent whose files cannot be
    /// moved keeps them all in the old place (<see cref="FilesMoveException"/> says why). A move that Wintor's end broke
    /// off goes on at the next launch.
    /// </summary>
    Task MoveAsync(IReadOnlyCollection<string> ids, string saveDirectory);

    /// <summary>Ends moves that are not done yet: the files stay where they were.</summary>
    Task CancelMoveAsync(IReadOnlyCollection<string> ids);

    /// <summary>
    /// The user moved the files of torrents: uses them from <paramref name="directory"/>, which holds them or the
    /// torrent's folder, and checks them. Refused with a <see cref="FilesMoveException"/> when none is there or one is
    /// clearly another file, so that nothing gets overwritten.
    /// </summary>
    Task LocateFilesAsync(IReadOnlyCollection<string> ids, string directory);

    /// <summary>
    /// Adds trackers and asks them for peers; those the torrent has already are passed over. Refused for a private torrent
    /// (<see cref="TorrentDetails.IsPrivate"/>), as peers may only come from its own tracker.
    /// </summary>
    Task AddTrackersAsync(string id, IReadOnlyCollection<string> urls);

    /// <summary>Removes a tracker, for good. Refused for a private torrent too.</summary>
    Task RemoveTrackerAsync(string id, string url);

    /// <summary>
    /// Asks the trackers for peers now instead of when they are due, and waits for the answers. Does nothing while the
    /// torrent does not run.
    /// </summary>
    Task ReannounceAsync(string id);

    /// <summary>Gives one or several files of a torrent the same priority.</summary>
    Task SetFilePriorityAsync(string id, IReadOnlyCollection<int> fileIndexes, FilePriority priority);

    /// <summary>Speed limits for one torrent, in bytes per second; 0 means no limit of its own (the global one still applies).</summary>
    Task SetSpeedLimitsAsync(string id, int maxDownloadRate, int maxUploadRate);

    /// <summary>
    /// When these torrents have seeded enough: each is then paused, with <see cref="SeedingInfo.Stop"/> saying why. Null
    /// goes by the general limit, <see cref="SeedingLimit.None"/> seeds without end. One past the limit stops right away;
    /// one that stands still because of an earlier limit goes on when the new one allows it. A torrent started again after
    /// its limit seeds up to the limit once more.
    /// </summary>
    Task SetSeedingLimitAsync(IReadOnlyCollection<string> ids, SeedingLimit? limit);

    /// <summary>The limit of every torrent without its own; none until this is called. Not remembered across restarts:
    /// call it before <see cref="InitializeAsync"/>, and after that has finished, but not in between.</summary>
    Task SetGeneralSeedingLimitAsync(SeedingLimit limit);

    /// <summary>Which pieces this torrent asks for first. Remembered across restarts; reconnects to its peers when it runs.</summary>
    Task SetDownloadOrderAsync(string id, DownloadOrder order);

    /// <summary>
    /// Serves one file of a torrent at a local link a media player can open while it downloads: the pieces the player
    /// reads (seeking included) come first. Starts the torrent if needed. A torrent serves one file at a time; playing
    /// another file of it ends the previous link.
    /// </summary>
    Task<Uri> StreamFileAsync(string id, int fileIndex);

    /// <summary>Current state of every torrent. Cheap enough to call once per second.</summary>
    IReadOnlyList<TorrentSnapshot> GetSnapshots();

    /// <summary>Files, peers and trackers of one torrent, or null if it is gone.</summary>
    Task<TorrentDetails?> GetDetailsAsync(string id);

    /// <summary>Persists the torrent list so it survives a restart.</summary>
    Task SaveStateAsync();
}
