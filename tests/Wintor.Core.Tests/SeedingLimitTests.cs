namespace Wintor.Core.Tests;

public class SeedingLimitTests
{
    [Theory]
    [InlineData(null, null, 100, 100, SeedingStop.None)]
    [InlineData(2.0, null, 1.99, 100, SeedingStop.None)]
    [InlineData(2.0, null, 2.0, 0, SeedingStop.Ratio)]
    [InlineData(null, 5.0, 100, 4.9, SeedingStop.None)]
    [InlineData(null, 5.0, 0, 5.0, SeedingStop.Time)]
    [InlineData(2.0, 5.0, 1.0, 6.0, SeedingStop.Time)]
    [InlineData(2.0, 5.0, 3.0, 1.0, SeedingStop.Ratio)]
    public void Check_StopsAtWhicheverComesFirst(double? ratioLimit, double? hoursLimit, double ratio, double hours, SeedingStop expected) =>
        Assert.Equal(expected, new SeedingLimit(ratioLimit, hoursLimit is { } h ? TimeSpan.FromHours(h) : null).Check(ratio, TimeSpan.FromHours(hours)));

    [Theory]
    [InlineData(0.0)]
    [InlineData(-1.0)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void NothingSensible_IsNoLimit(double ratio) =>
        Assert.True(new SeedingLimit(ratio, TimeSpan.Zero).IsNone);

    [Theory]
    [InlineData(TorrentStatus.Paused, 1.0, SeedingStop.Ratio, true)]
    [InlineData(TorrentStatus.Paused, 1.0, SeedingStop.None, false)]
    [InlineData(TorrentStatus.Paused, 0.5, SeedingStop.Ratio, false)]
    [InlineData(TorrentStatus.Seeding, 1.0, SeedingStop.Ratio, false)]
    public void Reached_OnlyWhileItStandsStillAndIsComplete(TorrentStatus status, double progress, SeedingStop stop, bool reached)
    {
        TorrentSnapshot t = new("id", "name", status, progress, 1000, 0, 0, 0, 0, "", null)
        {
            Seeding = SeedingInfo.Empty with { Uploaded = 1500, Stop = stop },
        };
        Assert.Equal(reached, t.IsSeedingLimitReached);
        Assert.Equal(1.5 / progress, t.ShareRatio, 3);
    }
}
