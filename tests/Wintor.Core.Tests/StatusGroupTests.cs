namespace Wintor.Core.Tests;

public class StatusGroupTests
{
    [Theory]
    [InlineData(TorrentStatus.Downloading, 0.5, StatusGroup.Downloading)]
    [InlineData(TorrentStatus.Seeding, 1, StatusGroup.Seeding)]
    [InlineData(TorrentStatus.Queued, 0, StatusGroup.Queued)]
    [InlineData(TorrentStatus.WaitingForNetwork, 1, StatusGroup.WaitingForNetwork)]
    [InlineData(TorrentStatus.Starting, 0.5, StatusGroup.Preparing)]
    [InlineData(TorrentStatus.FetchingMetadata, 0, StatusGroup.Preparing)]
    [InlineData(TorrentStatus.Checking, 1, StatusGroup.Preparing)]
    [InlineData(TorrentStatus.Paused, 0.5, StatusGroup.Paused)]
    [InlineData(TorrentStatus.Stopped, 0.5, StatusGroup.Stopped)]
    [InlineData(TorrentStatus.Stopping, 1, StatusGroup.Stopped)]
    [InlineData(TorrentStatus.Paused, 1, StatusGroup.Done)]
    [InlineData(TorrentStatus.Stopped, 1, StatusGroup.Done)]
    [InlineData(TorrentStatus.Error, 1, StatusGroup.Error)]
    public void Every_state_has_its_group(TorrentStatus status, double progress, StatusGroup expected) =>
        Assert.Equal(expected, StatusGroups.Of(new TorrentSnapshot("id", "name", status, progress, 100, 0, 0, 0, 0, "", null)));
}
