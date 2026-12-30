namespace Wintor.Core.Feeds;

/// <summary>A feed the user subscribed to.</summary>
public sealed record FeedSubscription
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>May hold the user's personal key: show it only in the field where the user edits it.</summary>
    public required Uri Address { get; init; }

    public string Name { get; init; } = "";

    public bool IsEnabled { get; init; } = true;

    /// <summary>Null: as often as the feed itself suggests, half an hour at least.</summary>
    public TimeSpan? Interval { get; init; }

    // The generated one would print the address.
    public override string ToString() => $"FeedSubscription {FeedAddress.Describe(Address)}";
}

/// <summary>What the user set up.</summary>
internal sealed class FeedConfig
{
    public int Version { get; set; } = 1;

    public List<FeedSubscription> Feeds { get; set; } = [];

    /// <summary>In order: the first rule that matches an item decides about it.</summary>
    public List<FeedRule> Rules { get; set; } = [];
}

/// <summary>Where one feed stands.</summary>
internal sealed class FeedState
{
    /// <summary>
    /// The items the feed had when it was added are marked as seen. Until then nothing is downloaded by rules, so a
    /// new subscription, or a lost history, does not bring a hundred old torrents.
    /// </summary>
    public bool IsPrimed { get; set; }

    public string? ETag { get; set; }

    public string? LastModified { get; set; }

    public TimeSpan? TimeToLive { get; set; }

    public DateTimeOffset? LastSuccess { get; set; }

    public DateTimeOffset NextCheck { get; set; }

    /// <summary>The server asked not to come before this; holds for a check by hand too.</summary>
    public DateTimeOffset? NotBefore { get; set; }

    public int Failures { get; set; }

    public FeedFailure Failure { get; set; }

    /// <summary>Item keys and the last day they were in the feed.</summary>
    public Dictionary<string, DateOnly> Seen { get; set; } = [];
}

/// <summary>A torrent added from a feed. Stays when the torrent is removed: that is the point.</summary>
internal sealed record AddedTorrent
{
    public required string FeedId { get; init; }

    public string? RuleId { get; init; }

    public IReadOnlyList<string> Keys { get; init; } = [];

    public string? InfoHash { get; init; }

    public string? TorrentId { get; init; }

    public IReadOnlyList<string> Episodes { get; init; } = [];

    public int Revision { get; init; }

    public DateTimeOffset Added { get; init; }
}

/// <summary>An item that is to be added. Kept on disk, as the feed may drop the item before that works out.</summary>
internal sealed record PendingTorrent
{
    public required string FeedId { get; init; }

    public string? RuleId { get; init; }

    public required FeedItem Item { get; init; }

    public IReadOnlyList<string> Episodes { get; init; } = [];

    public int Revision { get; init; }

    /// <summary>The user asked for this very item, so what was added before does not matter.</summary>
    public bool IsByHand { get; init; }

    public int Attempts { get; init; }

    public DateTimeOffset NextAttempt { get; init; }

    public FeedFailure Failure { get; init; }

    /// <summary>Given up; only the user can start it again.</summary>
    public bool HasFailed { get; init; }
}

/// <summary>
/// What feeds have shown and what was added from them. Pure bookkeeping, without locks, files or time of its own.
/// </summary>
internal sealed class FeedHistory
{
    public const int MaxAdded = 5000;
    public const int MaxFailed = 200;
    public const int MaxSeenPerFeed = 5000;

    // Feeds reorder and bring items back; after half a year out of the feed that no longer happens.
    private const int SeenDays = 180;

    public int Version { get; set; } = 1;

    public Dictionary<string, FeedState> Feeds { get; set; } = [];

    /// <summary>Oldest first.</summary>
    public List<AddedTorrent> Added { get; set; } = [];

    public List<PendingTorrent> Pending { get; set; } = [];

    public FeedState GetState(string feedId)
    {
        if (!Feeds.TryGetValue(feedId, out FeedState? state))
        {
            Feeds[feedId] = state = new FeedState();
        }

        return state;
    }

    /// <summary>Marks the feed's items as seen and forgets the ones long gone. Returns the new ones, oldest first.</summary>
    public static List<FeedItem> Observe(FeedState state, IReadOnlyList<FeedItem> items, DateOnly today)
    {
        List<FeedItem> fresh = state.IsPrimed
            ? items.Where(item => !item.Keys.Any(state.Seen.ContainsKey)).Reverse().ToList()
            : [];
        state.IsPrimed = true;
        Touch(state, items, today);

        var current = items.SelectMany(item => item.Keys).ToHashSet();
        List<string> gone = state.Seen.Where(s => !current.Contains(s.Key)).OrderByDescending(s => s.Value).Select(s => s.Key).ToList();
        int room = Math.Max(MaxSeenPerFeed - current.Count, 0);
        DateOnly oldest = today.AddDays(-SeenDays);
        for (int i = 0; i < gone.Count; i++)
        {
            if (i >= room || state.Seen[gone[i]] < oldest)
            {
                state.Seen.Remove(gone[i]);
            }
        }

        return fresh;
    }

    /// <summary>The items are still in the feed.</summary>
    public static void Touch(FeedState state, IReadOnlyList<FeedItem> items, DateOnly today)
    {
        foreach (string key in items.SelectMany(item => item.Keys))
        {
            state.Seen[key] = today;
        }
    }

    /// <summary>Whether an item a rule matches is still wanted, given what was added and what is on its way.</summary>
    public FeedMatch Decide(string feedId, FeedRule rule, FeedItem item)
    {
        if (FindAdded(feedId, item) is not null || Pending.Exists(p => !p.HasFailed && IsSame(p.FeedId, p.Item.Keys, p.Item.InfoHash, feedId, item)))
        {
            return FeedMatch.AlreadyAdded;
        }

        if (!rule.OncePerEpisode || EpisodeInfo.Parse(item.Title) is not { } episode)
        {
            return FeedMatch.Matches;
        }

        foreach (string key in episode.Keys)
        {
            int best = Added.Where(a => a.RuleId == rule.Id && a.Episodes.Contains(key)).Select(a => a.Revision)
                .Concat(Pending.Where(p => !p.HasFailed && p.RuleId == rule.Id && p.Episodes.Contains(key)).Select(p => p.Revision))
                .DefaultIfEmpty(-1)
                .Max();
            if (best < 0 || (rule.ReplaceWithProper && episode.Revision > best))
            {
                return FeedMatch.Matches;
            }
        }

        return FeedMatch.EpisodeAlreadyAdded;
    }

    public AddedTorrent? FindAdded(string feedId, FeedItem item) =>
        Added.FindLast(a => IsSame(a.FeedId, a.Keys, a.InfoHash, feedId, item));

    public PendingTorrent? FindPending(string feedId, FeedItem item) =>
        Pending.Find(p => p.FeedId == feedId && p.Item.Keys.Any(item.Keys.Contains));

    /// <summary>Earlier releases of the same episodes, which this one is better than.</summary>
    public List<AddedTorrent> FindReplaced(PendingTorrent pending) => pending.RuleId is null || pending.Episodes.Count == 0
        ? []
        : Added.FindAll(a => a.RuleId == pending.RuleId && a.Revision < pending.Revision
            && a.Episodes.Count > 0 && a.Episodes.All(pending.Episodes.Contains));

    public void AddPending(PendingTorrent pending)
    {
        Pending.RemoveAll(p => p.FeedId == pending.FeedId && p.Item.Keys.Any(pending.Item.Keys.Contains));
        Pending.Add(pending);
        int extra = Pending.Count(p => p.HasFailed) - MaxFailed;
        Pending.RemoveAll(p => p.HasFailed && extra-- > 0);
    }

    public void AddDone(PendingTorrent pending, string? infoHash, string? torrentId, DateTimeOffset now)
    {
        Remove(pending);
        Added.Add(new AddedTorrent
        {
            FeedId = pending.FeedId,
            RuleId = pending.RuleId,
            Keys = pending.Item.Keys,
            InfoHash = infoHash,
            TorrentId = torrentId,
            Episodes = pending.Episodes,
            Revision = pending.Revision,
            Added = now,
        });
        Added.RemoveRange(0, Math.Max(Added.Count - MaxAdded, 0));
    }

    public void Remove(PendingTorrent pending) =>
        Pending.RemoveAll(p => p.FeedId == pending.FeedId && p.Item.Keys.SequenceEqual(pending.Item.Keys));

    // Ids are only unique within a feed, info hashes everywhere.
    private static bool IsSame(string feedA, IReadOnlyList<string> keysA, string? hashA, string feedB, FeedItem b) =>
        (hashA is not null && hashA == b.InfoHash) || (feedA == feedB && keysA.Any(b.Keys.Contains));
}
