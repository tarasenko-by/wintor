namespace Wintor.Core;

/// <summary>What a torrent is doing, as the Status column's icon shows it: several engine states can look the same.</summary>
public enum StatusGroup
{
    Downloading,
    Seeding,

    /// <summary>Waits in the download queue.</summary>
    Queued,
    WaitingForNetwork,

    /// <summary>Starting, getting the file list, checking or moving files: busy, but not downloading yet.</summary>
    Preparing,
    Paused,
    Stopped,

    /// <summary>Everything is downloaded and it is not seeding.</summary>
    Done,
    Error,
}

public static class StatusGroups
{
    public static StatusGroup Of(TorrentSnapshot torrent) => torrent.Status switch
    {
        TorrentStatus.Downloading => StatusGroup.Downloading,
        TorrentStatus.Seeding => StatusGroup.Seeding,
        TorrentStatus.Queued => StatusGroup.Queued,
        TorrentStatus.WaitingForNetwork => StatusGroup.WaitingForNetwork,
        TorrentStatus.Starting or TorrentStatus.FetchingMetadata or TorrentStatus.Checking or TorrentStatus.Moving => StatusGroup.Preparing,
        TorrentStatus.Paused or TorrentStatus.Stopped when torrent.IsComplete => StatusGroup.Done,
        TorrentStatus.Paused => StatusGroup.Paused,
        TorrentStatus.Stopped or TorrentStatus.Stopping => StatusGroup.Stopped,
        _ => StatusGroup.Error,
    };
}
