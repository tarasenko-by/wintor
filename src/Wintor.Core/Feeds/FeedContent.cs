namespace Wintor.Core.Feeds;

/// <summary>One entry of a feed.</summary>
public sealed record FeedItem
{
    /// <summary>Plain text; empty when the feed gives nothing to call the item by.</summary>
    public required string Title { get; init; }

    /// <summary>
    /// Hashes that identify the item (by its id, info hash and link); two items sharing one are the same item. Hashes,
    /// because ids and links may hold a personal key, and the history outlives the subscription.
    /// </summary>
    public required IReadOnlyList<string> Keys { get; init; }

    /// <summary>Plain text, shortened.</summary>
    public string? Description { get; init; }

    /// <summary>The page about the item, for "Open in browser".</summary>
    public Uri? Page { get; init; }

    /// <summary>Where the .torrent file is.</summary>
    public Uri? TorrentLink { get; init; }

    /// <summary>Nothing says that <see cref="TorrentLink"/> is a torrent: it is just the item's only link.</summary>
    public bool IsLinkGuessed { get; init; }

    public string? MagnetLink { get; init; }

    /// <summary>Upper-case hex.</summary>
    public string? InfoHash { get; init; }

    /// <summary>Size of the content in bytes, when the feed tells it.</summary>
    public long? Size { get; init; }

    /// <summary>For display only: dates in feeds are too often wrong to decide anything by them.</summary>
    public DateTimeOffset? Published { get; init; }

    public bool CanDownload => TorrentLink is not null || MagnetLink is not null;

    // The generated one would print the links.
    public override string ToString() => $"FeedItem \"{Title}\"";
}

/// <summary>A downloaded feed.</summary>
public sealed record FeedContent
{
    public string? Title { get; init; }

    /// <summary>In the order of the feed, usually the newest first.</summary>
    public IReadOnlyList<FeedItem> Items { get; init; } = [];

    /// <summary>How rarely the feed asks to be checked.</summary>
    public TimeSpan? TimeToLive { get; init; }

    /// <summary>The server says that nothing changed since the last download; there are no items here.</summary>
    public bool IsNotModified { get; init; }

    public string? ETag { get; init; }

    public string? LastModified { get; init; }

    public override string ToString() => $"FeedContent \"{Title}\", {Items.Count} items";
}
