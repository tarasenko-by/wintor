namespace Wintor.Core;

/// <summary>
/// The only way the app talks to a BitTorrent implementation.
/// Keeps the UI independent of the concrete engine (MonoTorrent today, maybe libtorrent later).
/// </summary>
public interface ITorrentEngine : IAsyncDisposable
{
    /// <summary>Loads saved torrents and starts listening for peers.</summary>
    Task InitializeAsync(CancellationToken cancellationToken = default);

    /// <summary>Applies changed limits and port while running.</summary>
    Task ApplyOptionsAsync(EngineOptions options);

    /// <summary>
    /// Adds a magnet link and starts it, or with <paramref name="queued"/> holds it back as <see cref="QueueAsync"/> does.
    /// Returns the torrent id; an already added torrent returns its existing id.
    /// </summary>
    Task<string> AddMagnetAsync(string magnetLink, string saveDirectory, bool queued = false);

    /// <summary>Reads a .torrent file without adding it, so the user can pick files.</summary>
    Task<TorrentMetadata> ReadTorrentFileAsync(string torrentFilePath);

    /// <summary>
    /// Adds a .torrent file and starts it (or with <paramref name="queued"/> holds it back as <see cref="QueueAsync"/>
    /// does). <paramref name="priorities"/> has the files that are not <see cref="FilePriority.Normal"/>, by index.
    /// Returns the torrent id; an already added torrent returns its existing id.
    /// </summary>
    Task<string> AddTorrentFileAsync(string torrentFilePath, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, bool queued = false);

    /// <summary>Starts a paused, stopped, queued or failed torrent.</summary>
    Task StartAsync(string id);

    Task PauseAsync(string id);

    /// <summary>
    /// Holds a torrent back in the download queue: it stops, shows as <see cref="TorrentStatus.Queued"/> and stays
    /// stopped across restarts until <see cref="StartAsync"/> starts it. The app decides when (<see cref="DownloadQueue"/>).
    /// </summary>
    Task QueueAsync(string id);

    /// <summary>Stops and removes a torrent, optionally deleting the downloaded files.</summary>
    Task RemoveAsync(string id, bool deleteFiles);

    /// <summary>Gives one or several files of a torrent the same priority.</summary>
    Task SetFilePriorityAsync(string id, IReadOnlyCollection<int> fileIndexes, FilePriority priority);

    /// <summary>Speed limits for one torrent, in bytes per second; 0 means no limit of its own (the global one still applies).</summary>
    Task SetSpeedLimitsAsync(string id, int maxDownloadRate, int maxUploadRate);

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
