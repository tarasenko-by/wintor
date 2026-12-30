using Wintor.Core;

namespace Wintor.Core.Tests;

public class TorrentCreateTests
{
    [Fact]
    public void Trackers_OnePerLine_BlankLineStartsATier()
    {
        var tiers = TrackerList.Parse(" udp://a.example:1337/announce \r\nhttps://b.example/announce\r\n\r\n\r\nhttp://c.example/x\r\n", out string? bad);
        Assert.Null(bad);
        Assert.Equal(2, tiers.Count);
        Assert.Equal(["udp://a.example:1337/announce", "https://b.example/announce"], tiers[0]);
        Assert.Equal(["http://c.example/x"], tiers[1]);
    }

    [Fact]
    public void Trackers_FromATextBox_HaveCarriageReturnsOnly() =>
        Assert.Equal(2, TrackerList.Parse("udp://a.example:1\r\rudp://b.example:1", out _).Count);

    [Fact]
    public void Trackers_SameAddressTwice_CountsOnce() =>
        Assert.Single(Assert.Single(TrackerList.Parse("udp://a.example:1\nUDP://a.example:1", out _)));

    [Theory]
    [InlineData("")]
    [InlineData("  \r\n\r\n ")]
    public void Trackers_None(string text)
    {
        Assert.Empty(TrackerList.Parse(text, out string? bad));
        Assert.Null(bad);
    }

    [Theory]
    [InlineData("tracker.example/announce")]
    [InlineData("ftp://a.example/announce")]
    [InlineData("magnet:?xt=urn:btih:abc")]
    [InlineData("http://")]
    [InlineData("udp://a.example:1 udp://b.example:1")]
    [InlineData(@"C:\trackers.txt")]
    public void Trackers_AnythingElse_IsNamed(string line)
    {
        TrackerList.Parse("udp://good.example:1\n" + line, out string? bad);
        Assert.Equal(line, bad);
    }

    [Theory]
    [InlineData(@"C:\Films\film.mkv", @"C:\Films\film.mkv.torrent")]
    [InlineData(@"C:\Films\Season 1\", @"C:\Films\Season 1.torrent")]
    [InlineData(@"C:\Season 1", @"C:\Season 1.torrent")]
    [InlineData(@"C:\", null)]
    [InlineData("", null)]
    public void DefaultPath_IsNextToTheSource(string source, string? expected) =>
        Assert.Equal(expected, TorrentCreateRequest.DefaultTorrentPath(source));

    [Fact]
    public void FreePath_CountsUp()
    {
        string[] taken = [@"C:\a.torrent", @"C:\a (2).torrent"];
        Assert.Equal(@"C:\a (3).torrent", TorrentCreateRequest.FreePath(@"C:\a.torrent", taken.Contains));
        Assert.Equal(@"C:\b.torrent", TorrentCreateRequest.FreePath(@"C:\b.torrent", taken.Contains));
    }
}
