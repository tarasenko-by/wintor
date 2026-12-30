namespace Wintor.Core.Feeds;

/// <summary>A torrent from a feed, ready to be added.</summary>
public sealed record FeedTorrent
{
    public required string Title { get; init; }

    /// <summary>The content of a .torrent file; null when there is only a magnet link.</summary>
    public byte[]? File { get; init; }

    public string? MagnetLink { get; init; }

    /// <summary>Null: the default folder.</summary>
    public string? SaveDirectory { get; init; }

    public string? Label { get; init; }

    public bool AddPaused { get; init; }

    /// <summary>The user has just asked for this one, so there is no need to tell them about it.</summary>
    public bool IsByHand { get; init; }

    /// <summary>
    /// Torrents in the app with an earlier release of the same episode, which this PROPER or REPACK is meant to
    /// replace. What to do with them is the app's decision; nothing here removes a torrent or a file.
    /// </summary>
    public IReadOnlyList<string> Replaces { get; init; } = [];

    // The generated one would print the magnet link, whose trackers may hold the user's key.
    public override string ToString() => $"FeedTorrent \"{Title}\"";
}

/// <summary>Where feeds put what they found: the app, over the engine. Called from any thread, one torrent at a time.</summary>
public interface IFeedTarget
{
    /// <summary>
    /// Adds a torrent without asking anything and returns its id; one that is there already just returns its id. An
    /// exception means "not added": it is tried again later.
    /// </summary>
    Task<string> AddAsync(FeedTorrent torrent, CancellationToken cancellationToken);

    /// <summary>The user still has the torrent.</summary>
    bool HasTorrent(string torrentId);
}
