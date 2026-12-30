using Wintor.Core;

namespace Wintor.Core.Tests;

public class KeepAwakeWatchTests
{
    private static readonly WhenDoneRule SleepAfterAll = new(WhenDoneAction.Sleep, WhenDoneCondition.AllFinished);
    private static readonly WhenDoneRule SleepAfterDownloads = new(WhenDoneAction.Sleep, WhenDoneCondition.DownloadsFinished);

    private readonly KeepAwakeWatch _watch = new();
    private TimeSpan _now = TimeSpan.FromHours(5);

    private static TorrentSnapshot Torrent(string id, TorrentStatus status, long down = 0, long up = 0, double progress = 0.5) =>
        new(id, "Torrent " + id, status, progress, 1000, down, up, 0, 0, @"C:\Downloads", null);

    private bool Check(params TorrentSnapshot[] torrents) => _watch.Check(torrents, WhenDoneRule.Off, _now);

    /// <summary>The app's checks over <paramref name="time"/>; the last answer.</summary>
    private bool Run(TimeSpan time, WhenDoneRule rule, params TorrentSnapshot[] torrents)
    {
        bool awake = false;
        for (TimeSpan end = _now + time; _now < end;)
        {
            _now += TimeSpan.FromSeconds(5);
            awake = _watch.Check(torrents, rule, _now);
        }

        return awake;
    }

    [Theory]
    [InlineData(TorrentStatus.Downloading, true)]
    [InlineData(TorrentStatus.FetchingMetadata, true)]
    [InlineData(TorrentStatus.Checking, true)]
    [InlineData(TorrentStatus.Queued, true)]
    [InlineData(TorrentStatus.Paused, false)]
    [InlineData(TorrentStatus.Stopped, false)]
    [InlineData(TorrentStatus.Error, false)]
    [InlineData(TorrentStatus.Seeding, false)]
    public void OnlyDownloadsKeepThePcAwake(TorrentStatus status, bool expected) => Assert.Equal(expected, Check(Torrent("a", status)));

    [Fact]
    public void NoTorrents_LetsThePcSleep() => Assert.False(Check());

    [Fact]
    public void PausingTheLastDownload_LetsGoAtOnce()
    {
        Assert.True(Check(Torrent("a", TorrentStatus.Downloading, down: 100), Torrent("b", TorrentStatus.Seeding, up: 100, progress: 1)));
        Assert.False(Check(Torrent("a", TorrentStatus.Paused), Torrent("b", TorrentStatus.Seeding, up: 100, progress: 1)));
    }

    [Fact]
    public void LongDownload_StaysAwake() =>
        Assert.True(Run(TimeSpan.FromHours(10), WhenDoneRule.Off, Torrent("a", TorrentStatus.Downloading, down: 1)));

    [Fact]
    public void DeadTorrent_IsGivenUpAfterAWhile()
    {
        TorrentSnapshot dead = Torrent("a", TorrentStatus.Downloading);
        Assert.True(Run(KeepAwakeWatch.Patience - TimeSpan.FromMinutes(1), WhenDoneRule.Off, dead));
        Assert.False(Run(TimeSpan.FromMinutes(2), WhenDoneRule.Off, dead));

        // Its seed came back.
        Assert.True(Check(Torrent("a", TorrentStatus.Downloading, down: 500)));
    }

    [Fact]
    public void DeadTorrent_DoesNotHoldBackANewOne()
    {
        TorrentSnapshot dead = Torrent("a", TorrentStatus.Downloading);
        Assert.False(Run(TimeSpan.FromHours(1), WhenDoneRule.Off, dead));
        Assert.True(Check(dead, Torrent("b", TorrentStatus.FetchingMetadata)));
    }

    [Fact]
    public void WakingUp_GivesPeersTimeToComeBack()
    {
        TorrentSnapshot torrent = Torrent("a", TorrentStatus.Downloading, down: 100);
        Assert.True(Check(torrent));
        _now += TimeSpan.FromHours(8);
        Assert.True(Check(torrent with { DownloadRate = 0 }));
        Assert.True(Run(TimeSpan.FromMinutes(5), WhenDoneRule.Off, torrent with { DownloadRate = 0 }));
    }

    [Fact]
    public void WhenEverythingFinishes_WaitsForSeedingWithTraffic()
    {
        TorrentSnapshot seeding = Torrent("a", TorrentStatus.Seeding, up: 100, progress: 1);
        Assert.False(Run(TimeSpan.FromMinutes(1), WhenDoneRule.Off, seeding));
        Assert.False(Run(TimeSpan.FromMinutes(1), SleepAfterDownloads, seeding));
        Assert.True(Run(TimeSpan.FromHours(3), SleepAfterAll, seeding));
        Assert.False(Run(TimeSpan.FromHours(1), SleepAfterAll, seeding with { UploadRate = 0 }));
    }

    [Fact]
    public void Countdown_KeepsThePcAwakeWithNothingLeftToDownload()
    {
        _watch.IsCountingDown = true;
        Assert.True(Check(Torrent("a", TorrentStatus.Seeding, progress: 1)));
        _watch.IsCountingDown = false;
        Assert.False(Check(Torrent("a", TorrentStatus.Seeding, progress: 1)));
    }

    [Fact]
    public void PuttingThePcToSleep_IsNotHeldBack_AndHoldsAgainAfterwards()
    {
        TorrentSnapshot torrent = Torrent("a", TorrentStatus.Downloading, down: 100);
        Assert.True(Check(torrent));
        _watch.LetSleep(_now);
        Assert.False(Check(torrent));
        Assert.False(Run(KeepAwakeWatch.Quiet - TimeSpan.FromSeconds(10), WhenDoneRule.Off, torrent));
        Assert.True(Run(TimeSpan.FromSeconds(20), WhenDoneRule.Off, torrent));
    }
}
