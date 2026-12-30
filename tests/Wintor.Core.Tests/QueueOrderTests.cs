using Wintor.Core;

namespace Wintor.Core.Tests;

public class QueueOrderTests
{
    private static List<string> Ids(string ids) => ids.Select(c => c.ToString()).ToList();

    private static TorrentSnapshot Torrent(string id, TorrentStatus status, double progress = 0) =>
        new(id, "Torrent " + id, status, progress, 1000, 0, 0, 0, 0, @"C:\Downloads", null);

    [Theory]
    [InlineData("abcd", "bcad", "a", "bcad")] // down
    [InlineData("abcd", "dabc", "d", "dabc")] // to the top
    [InlineData("abcd", "bcda", "a", "bcda")] // to the bottom
    [InlineData("abcd", "bdac", "ac", "bdac")] // several, dropped as a block at the bottom
    [InlineData("abcd", "bdac", "bd", "bdac")] // several, at the top
    [InlineData("axbyc", "acb", "c", "acxby")] // x and y hidden: right after the one above
    [InlineData("xaybc", "bac", "b", "xbayc")] // hidden, to the top: right before the one below
    [InlineData("abc", "bzac", "a", "bac")] // z was removed during the drag
    public void ApplyDrag_PutsRowsWhereTheyWereDropped(string order, string shown, string dragged, string expected)
    {
        List<string> ids = Ids(order);

        Assert.True(QueueOrder.ApplyDrag(ids, Ids(shown), Ids(dragged).ToHashSet()));

        Assert.Equal(Ids(expected), ids);
    }

    [Theory]
    [InlineData("abcd", "abcd", "b")]
    [InlineData("axbyc", "abc", "b")] // a filtered table: hidden torrents between the rows must not make b jump
    [InlineData("abc", "a", "a")]
    [InlineData("abc", "", "")]
    public void ApplyDrag_DroppedInPlace_ChangesNothing(string order, string shown, string dragged)
    {
        List<string> ids = Ids(order);

        Assert.False(QueueOrder.ApplyDrag(ids, Ids(shown), Ids(dragged).ToHashSet()));

        Assert.Equal(Ids(order), ids);
    }

    [Theory]
    [InlineData("b", true)] // a is finished, so b is the first download
    [InlineData("bc", true)]
    [InlineData("c", false)]
    [InlineData("bd", false)]
    public void AreFirst_LooksOnlyAtUnfinishedTorrents(string chosen, bool expected)
    {
        TorrentSnapshot[] torrents =
        [
            Torrent("a", TorrentStatus.Seeding, 1),
            Torrent("b", TorrentStatus.Downloading),
            Torrent("c", TorrentStatus.Paused),
            Torrent("d", TorrentStatus.Downloading),
        ];

        Assert.Equal(expected, QueueOrder.AreFirst(torrents, ["a", "b", "c", "d"], Ids(chosen).ToHashSet()));
    }

    [Theory]
    [InlineData(5, 0, 3)]
    [InlineData(4, 0, 3)]
    [InlineData(3, 0, 2)] // the usual 3 would let all of them run: the order would still do nothing
    [InlineData(2, 0, 1)]
    [InlineData(1, 0, null)]
    [InlineData(0, 0, null)]
    [InlineData(5, 3, null)] // there is a limit already
    public void LimitToOffer_MakesTheOrderMatter(int downloading, int limit, int? expected)
    {
        var torrents = Enumerable.Range(0, downloading).Select(i => Torrent("d" + i, TorrentStatus.Downloading))
            .Append(Torrent("paused", TorrentStatus.Paused))
            .Append(Torrent("seeding", TorrentStatus.Seeding, 1))
            .ToList();

        Assert.Equal(expected, QueueOrder.LimitToOffer(torrents, limit, usualLimit: 3));
    }
}
