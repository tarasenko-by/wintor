namespace Wintor.Core.Tests;

public class TorrentActionExceptionTests
{
    [Fact]
    public async Task WhenAll_ReportsTheFailuresOfEveryAction()
    {
        var error = await Assert.ThrowsAsync<TorrentActionException>(() => TorrentActionException.WhenAllAsync(
            Task.FromException(new TorrentActionException([new("A", new IOException("a"))])),
            Task.CompletedTask,
            Task.FromException(new TorrentActionException([new("B", new IOException("b"))]))));

        Assert.Equal(["A", "B"], error.Failures.Select(f => f.Id));
    }

    [Fact]
    public async Task WhenAll_AnotherErrorIsNotHidden() =>
        await Assert.ThrowsAsync<InvalidOperationException>(() => TorrentActionException.WhenAllAsync(
            Task.FromException(new TorrentActionException([new("A", new IOException("a"))])),
            Task.FromException(new InvalidOperationException())));
}
