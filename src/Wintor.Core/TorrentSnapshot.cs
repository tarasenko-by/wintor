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
    Downloading,
    Seeding,
    Stopping,
    Error,
}

/// <summary>A check of the files the user asked for (<see cref="ITorrentEngine.RecheckAsync"/>).</summary>
/// <param name="Progress">0.0 to 1.0; null while other torrents are checked first.</param>
/// <param name="ThenRuns">Whether the torrent runs afterwards; otherwise it goes back to paused or queued.</param>
public sealed record Recheck(double? Progress, bool ThenRuns);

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

    public DownloadOrder Order { get; init; } = DownloadOrder.Default;

    /// <summary>The file "Play" opens (<see cref="MediaFiles.MainFile"/>), or null when nothing in it plays.</summary>
    public int? MediaFileIndex { get; init; }

    /// <summary>Why the torrent cannot run, in terms the UI can explain; <see cref="TorrentProblem.None"/> otherwise.</summary>
    public TorrentProblem Problem { get; init; }

    /// <summary>False for a magnet link whose files are not known yet.</summary>
    public bool HasMetadata { get; init; } = true;

    /// <summary>
    /// Set while the files are checked because the user asked. <see cref="Progress"/> is then still what the torrent had
    /// before.
    /// </summary>
    public Recheck? Recheck { get; init; }

    /// <summary>What a progress bar shows: how far the check is while there is one.</summary>
    public double ShownProgress => Recheck is { } check ? check.Progress ?? 0 : Progress;

    public bool IsComplete => Progress >= 1 && TotalSize > 0;

    public long DownloadedBytes => (long)(TotalSize * Progress);

    /// <summary>Estimated time left, or null when it cannot be estimated.</summary>
    public TimeSpan? EstimatedTimeLeft =>
        Status == TorrentStatus.Downloading && DownloadRate > 0 && TotalSize > 0
            ? TimeSpan.FromSeconds((TotalSize - DownloadedBytes) / (double)DownloadRate)
            : null;
}
