namespace Wintor.Core;

/// <summary>Changes to the user's order of torrents (the № column), which the download queue follows.</summary>
public static class QueueOrder
{
    /// <summary>
    /// Applies a drag in the table to the whole order. <paramref name="shown"/> is the table after the drop, first in
    /// the order at the top. The table may show only some torrents (a view or a search), so each dragged one goes right
    /// after the torrent now above it, or right before the one below when it is at the top; the hidden ones keep their
    /// places. Returns false when nothing moved.
    /// </summary>
    public static bool ApplyDrag(List<string> order, IReadOnlyList<string> shown, IReadOnlySet<string> dragged)
    {
        // A torrent removed during the drag is still in the table, but no longer in the order.
        List<string> rows = shown.Where(order.Contains).ToList();
        if (rows.SequenceEqual(order.Where(rows.Contains)))
        {
            return false; // dropped where it was: hidden torrents in between must not make it jump
        }

        for (int i = 0; i < rows.Count; i++)
        {
            if (!dragged.Contains(rows[i]))
            {
                continue;
            }

            string? below = i == 0 ? rows.Skip(1).FirstOrDefault(id => !dragged.Contains(id)) : null;
            if (i == 0 && below is null)
            {
                continue; // everything shown was dragged: the first stays, the others follow it
            }

            order.Remove(rows[i]);
            order.Insert(below is null ? order.IndexOf(rows[i - 1]) + 1 : order.IndexOf(below), rows[i]);
        }

        return true;
    }

    /// <summary>
    /// Are these downloads already ahead of every other unfinished one? Then "Download first" has nothing to do.
    /// </summary>
    public static bool AreFirst(IReadOnlyList<TorrentSnapshot> torrents, IReadOnlyList<string> order, IReadOnlySet<string> chosen) =>
        TorrentQuery.Sort(torrents.Where(t => !t.IsComplete).ToList(), TorrentSort.Queue, descending: false, order)
            .Take(chosen.Count)
            .All(t => chosen.Contains(t.Id));

    /// <summary>
    /// The download limit to offer to someone who has just changed the order, or null when there is nothing to say.
    /// Without a limit everything downloads at once and the order does nothing. The offer is the usual limit, or less
    /// with few downloads, so that at least one of them waits and the order shows.
    /// </summary>
    public static int? LimitToOffer(IReadOnlyList<TorrentSnapshot> torrents, int limit, int usualLimit)
    {
        int downloading = torrents.Count(DownloadQueue.IsActive);
        return limit > 0 || downloading < 2 ? null : Math.Min(usualLimit, downloading - 1);
    }
}
