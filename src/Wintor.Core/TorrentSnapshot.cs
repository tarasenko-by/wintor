namespace Wintor.Core;

public enum TorrentStatus
{
    Stopped,
    Paused,

    /// <summary>Waits in the download queue (Core/DownloadQueue) for a free slot; stopped until then.</summary>
    Queued,

    /// <summary>
    /// Should run, but the network the user chose for torrents is not there (<see cref="NetworkStatus"/> says why);
    /// goes on by itself when it is back.
    /// </summary>
    WaitingForNetwork,
    Starting,
    FetchingMetadata,
    Checking,

    /// <summary>The files are on their way to another folder.</summary>
    Moving,
    Downloading,
    Seeding,
    Stopping,
    Error,
}

public enum FileWorkKind
{
    /// <summary><see cref="ITorrentEngine.RecheckAsync"/></summary>
    Check,

    /// <summary><see cref="ITorrentEngine.MoveAsync"/></summary>
    Move,
}

/// <summary>Something the user asked to be done with a torrent's files. The torrent stands still meanwhile.</summary>
/// <param name="Progress">0.0 to 1.0; null while it is the turn of other torrents.</param>
/// <param name="ThenRuns">Whether the torrent runs afterwards; otherwise it goes back to paused or queued.</param>
public sealed record FileWork(FileWorkKind Kind, double? Progress, bool ThenRuns);

/// <summary>
/// Immutable point-in-time view of a torrent.
/// </summary>
/// <param name="Id">Info hash in hex; stable across restarts.</param>
/// <param name="Progress">0.0 to 1.0.</param>
/// <param name="TotalSize">In bytes; 0 until the metadata of a magnet link is known.</param>
/// <param name="DownloadRate">Bytes per second.</param>
/// <param name="UploadRate">Bytes per second.</param>
public sealed record TorrentSnapshot(
    string Id,
    string Name,
    TorrentStatus Status,
    double Progress,
    long TotalSize,
    long DownloadRate,
    long UploadRate,
    int Seeds,
    int Leechers,
    string SavePath,
    string? ErrorMessage)
{
    /// <summary>Folder that holds the torrent's files (its own folder for multi-file torrents).</summary>
    public string ContentPath { get; init; } = SavePath;

    /// <summary>This torrent's own download limit in bytes per second; 0 = none.</summary>
    public int DownloadLimit { get; init; }

    /// <summary>This torrent's own upload limit in bytes per second; 0 = none.</summary>
    public int UploadLimit { get; init; }

    public bool HasSpeedLimit => DownloadLimit > 0 || UploadLimit > 0;

    /// <summary>What it has seeded over all sessions, and the limit of that.</summary>
    public SeedingInfo Seeding { get; init; } = SeedingInfo.Empty;

    /// <summary>Uploaded divided by the size of what is downloaded, over all sessions; 0 before anything is.</summary>
    public double ShareRatio => DownloadedBytes > 0 ? (double)Seeding.Uploaded / DownloadedBytes : 0;

    /// <summary>It is done and stands still because it has seeded enough.</summary>
    public bool IsSeedingLimitReached => IsComplete && Status == TorrentStatus.Paused && Seeding.Stop != SeedingStop.None;

    public DownloadOrder Order { get; init; } = DownloadOrder.Default;

    /// <summary>The file "Play" opens (<see cref="MediaFiles.MainFile"/>), or null when nothing in it plays.</summary>
    public int? MediaFileIndex { get; init; }

    /// <summary>Why the torrent cannot run, in terms the UI can explain; <see cref="TorrentProblem.None"/> otherwise.</summary>
    public TorrentProblem Problem { get; init; }

    /// <summary>False for a magnet link whose files are not known yet.</summary>
    public bool HasMetadata { get; init; } = true;

    /// <summary>
    /// Set while the files are checked or moved because the user asked. <see cref="Progress"/> is then still what the
    /// torrent had before.
    /// </summary>
    public FileWork? FileWork { get; init; }

    /// <summary>What a progress bar shows: how far the work on the files is while there is some.</summary>
    public double ShownProgress => FileWork is { } work ? work.Progress ?? 0 : Progress;

    public bool IsComplete => Progress >= 1 && TotalSize > 0;

    public long DownloadedBytes => (long)(TotalSize * Progress);

    /// <summary>Estimated time left, or null when it cannot be estimated.</summary>
    public TimeSpan? EstimatedTimeLeft =>
        Status == TorrentStatus.Downloading && DownloadRate > 0 && TotalSize > 0
            ? TimeSpan.FromSeconds((TotalSize - DownloadedBytes) / (double)DownloadRate)
            : null;
}
