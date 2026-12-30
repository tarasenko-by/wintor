using System.IO.Compression;
using System.Net;
using System.Text;
using Wintor.Core.Feeds;

namespace Wintor.Core.Tests.Feeds;

public class FeedDownloaderTests
{
    private const string Url = "https://feeds.example.org/rss?passkey=SECRET";
    private static readonly Uri Address = new(Url);

    private readonly FakeWeb _web = new();
    private readonly ManualTime _time = new();
    private readonly FeedDownloader _downloader;

    public FeedDownloaderTests() => _downloader = new FeedDownloader(_web.GetClient, _time);

    private async Task<FeedException> FailAsync(FeedFailure expected)
    {
        var error = await Assert.ThrowsAsync<FeedException>(() => _downloader.GetFeedAsync(Address));
        Assert.Equal(expected, error.Failure);
        Assert.DoesNotContain("SECRET", error.ToString());
        Assert.Null(error.InnerException);
        return error;
    }

    [Fact]
    public async Task Feed_ReturnsValidators_AndSendsThemBackAsTheyWere()
    {
        _web.Set(Url, request =>
        {
            if (request.Headers.NonValidated.Contains("If-None-Match"))
            {
                return FakeWeb.Status(HttpStatusCode.NotModified);
            }

            HttpResponseMessage response = FakeWeb.Ok(Encoding.UTF8.GetBytes(Sample.Rss(Sample.Item("Sintel"))));
            response.Headers.TryAddWithoutValidation("ETag", "unquoted-tag");
            response.Content.Headers.TryAddWithoutValidation("Last-Modified", "Tue, 29 Dec 2026 10:00:00 GMT");
            return response;
        });

        FeedContent first = await _downloader.GetFeedAsync(Address);
        Assert.Equal("Sintel", Assert.Single(first.Items).Title);

        FeedContent second = await _downloader.GetFeedAsync(Address, first.ETag, first.LastModified);
        Assert.True(second.IsNotModified);
        Assert.Equal("unquoted-tag", second.ETag);
        Assert.Equal("unquoted-tag", _web.Requests[1].Headers["If-None-Match"]);
        Assert.Equal("Tue, 29 Dec 2026 10:00:00 GMT", _web.Requests[1].Headers["If-Modified-Since"]);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, FeedFailure.AccessDenied)]
    [InlineData(HttpStatusCode.Forbidden, FeedFailure.AccessDenied)]
    [InlineData(HttpStatusCode.NotFound, FeedFailure.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, FeedFailure.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError, FeedFailure.ServerError)]
    public async Task ErrorStatuses(HttpStatusCode status, FeedFailure expected)
    {
        _web.Set(Url, _ => FakeWeb.Status(status));
        Assert.Equal(status, (await FailAsync(expected)).Status);
    }

    [Theory]
    [InlineData("120", 120)]
    [InlineData("Wed, 30 Dec 2026 12:10:00 GMT", 600)]
    [InlineData("Wed, 30 Dec 2026 11:00:00 GMT", null)]
    [InlineData("soon", null)]
    public async Task RetryAfter(string value, int? seconds)
    {
        _web.Set(Url, _ => FakeWeb.Status(HttpStatusCode.TooManyRequests, ("Retry-After", value)));
        FeedException error = await FailAsync(FeedFailure.TooManyRequests);
        Assert.Equal(seconds, (int?)error.RetryAfter?.TotalSeconds);
    }

    [Fact]
    public async Task Redirects_AreFollowed_AndLinksResolvedAgainstTheLastAddress()
    {
        _web.Set(Url, _ => FakeWeb.Status(HttpStatusCode.Found, ("Location", "/moved/rss")));
        _web.Set("https://feeds.example.org/moved/rss", Sample.Rss("<item><title>a</title><link>a.torrent</link></item>"));
        FeedContent feed = await _downloader.GetFeedAsync(Address);
        Assert.Equal("https://feeds.example.org/moved/a.torrent", feed.Items[0].TorrentLink?.AbsoluteUri);
    }

    [Theory]
    [InlineData(Url)] // a loop
    [InlineData("http://feeds.example.org/rss")] // the key in clear text
    [InlineData("https://192.168.1.1/reboot")]
    [InlineData("file:///C:/Windows/win.ini")]
    public async Task BadRedirects_AreRefused(string location)
    {
        _web.Set(Url, _ => FakeWeb.Status(HttpStatusCode.Found, ("Location", location)));
        await FailAsync(FeedFailure.BadRedirect);
        Assert.All(_web.Requests, r => Assert.Equal(Url, r.Url));
        Assert.True(_web.Requests.Count <= FeedDownloader.MaxRedirects + 1);
    }

    [Fact]
    public async Task Password_GoesToItsOwnSiteOnly()
    {
        _web.Set("https://feeds.example.org/rss", _ => FakeWeb.Status(HttpStatusCode.Found, ("Location", "/two")));
        _web.Set("https://feeds.example.org/two", _ => FakeWeb.Status(HttpStatusCode.Found, ("Location", "https://other.example.org/rss")));
        _web.Set("https://other.example.org/rss", Sample.Rss());
        await _downloader.GetFeedAsync(new Uri("https://user:p%40ss@feeds.example.org/rss"));

        string expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:p@ss"));
        Assert.Equal(expected, _web.Requests[0].Headers["Authorization"]);
        Assert.Equal(expected, _web.Requests[1].Headers["Authorization"]);
        Assert.False(_web.Requests[2].Headers.ContainsKey("Authorization"));
    }

    [Fact]
    public async Task Compressed_IsUnpacked_ButNotPastTheLimit()
    {
        byte[] Pack(byte[] data)
        {
            var packed = new MemoryStream();
            using (var gzip = new GZipStream(packed, CompressionLevel.Fastest))
            {
                gzip.Write(data);
            }

            return packed.ToArray();
        }

        byte[] content = Pack(Encoding.UTF8.GetBytes(Sample.Rss(Sample.Item("Sintel"))));
        _web.Set(Url, _ =>
        {
            HttpResponseMessage response = FakeWeb.Ok(content);
            response.Content.Headers.ContentEncoding.Add("gzip");
            return response;
        });
        Assert.Single((await _downloader.GetFeedAsync(Address)).Items);

        content = Pack(new byte[FeedDownloader.MaxFeedBytes + 1]);
        Assert.True(content.Length < 200_000);
        await FailAsync(FeedFailure.TooLarge);

        content = [1, 2, 3];
        await FailAsync(FeedFailure.Unreachable);
    }

    [Fact]
    public async Task TooLarge_IsNotReadToTheEnd()
    {
        _web.Set(Url, _ => FakeWeb.Ok(new byte[FeedDownloader.MaxFeedBytes + 1]));
        await FailAsync(FeedFailure.TooLarge);

        // Without a Content-Length the body itself is counted.
        var endless = new EndlessStream();
        _web.Set(Url, _ => new HttpResponseMessage { Content = new StreamContent(endless) });
        await FailAsync(FeedFailure.TooLarge);
        Assert.True(endless.BytesRead < FeedDownloader.MaxFeedBytes + 1_000_000);
    }

    [Fact]
    public async Task Timeout_IsAFailure_AndCancellationIsNot()
    {
        var started = new SemaphoreSlim(0);
        _web.SetAsync(Url, async (_, token) =>
        {
            started.Release();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        });

        Task<FeedContent> request = _downloader.GetFeedAsync(Address);
        await started.WaitAsync();
        _time.Advance(FeedDownloader.Timeout);
        Assert.Equal(FeedFailure.Timeout, (await Assert.ThrowsAsync<FeedException>(() => request)).Failure);

        using var cancel = new CancellationTokenSource();
        request = _downloader.GetFeedAsync(Address, cancellationToken: cancel.Token);
        await started.WaitAsync();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
    }

    [Fact]
    public async Task NetworkErrors_LoseTheirText()
    {
        _web.Set(Url, _ => throw new HttpRequestException($"cannot reach {Url}"));
        await FailAsync(FeedFailure.Unreachable);
        _web.Set(Url, _ => throw new HttpRequestException(HttpRequestError.SecureConnectionError, Url));
        await FailAsync(FeedFailure.InsecureConnection);
    }

    [Fact]
    public async Task ClosedNetwork_SendsNothing()
    {
        _web.IsClosed = true;
        await FailAsync(FeedFailure.NetworkClosed);
        Assert.Empty(_web.Requests);
    }

    [Fact]
    public async Task Torrent_IsAFileOrAMagnetRedirect()
    {
        var link = new Uri("https://example.org/1.torrent");
        _web.Set(link.AbsoluteUri, Sample.Torrent("Sintel"));
        FeedTorrentFile file = await _downloader.GetTorrentAsync(link, Address);
        Assert.Equal(Sample.Torrent("Sintel"), file.File);
        Assert.Equal(Sample.Hash("Sintel"), file.InfoHash);

        _web.Set(link.AbsoluteUri, _ => FakeWeb.Status(HttpStatusCode.Found, ("Location", Sample.Magnet("Sintel"))));
        FeedTorrentFile magnet = await _downloader.GetTorrentAsync(link, Address);
        Assert.Null(magnet.File);
        Assert.Equal(Sample.Magnet("Sintel"), magnet.MagnetLink);
        Assert.Equal(Sample.Hash("Sintel"), magnet.InfoHash);
    }

    [Fact]
    public async Task Torrent_ThatIsAPage_IsRefused()
    {
        var link = new Uri("https://example.org/1.torrent?passkey=SECRET");
        _web.Set(link.AbsoluteUri, "<html>Log in</html>");
        var error = await Assert.ThrowsAsync<FeedException>(() => _downloader.GetTorrentAsync(link, Address));
        Assert.Equal(FeedFailure.NotATorrent, error.Failure);
        Assert.DoesNotContain("SECRET", error.ToString());
    }

    [Fact]
    public async Task Torrent_InTheLocalNetwork_OnlyForALocalFeed()
    {
        var link = new Uri("http://localhost:9117/dl/1.torrent");
        _web.Set(link.AbsoluteUri, Sample.Torrent("Sintel"));
        await Assert.ThrowsAsync<FeedException>(() => _downloader.GetTorrentAsync(link, Address));
        Assert.Empty(_web.Requests);
        Assert.NotNull((await _downloader.GetTorrentAsync(link, new Uri("http://localhost:9117/rss"))).File);
    }

    private sealed class EndlessStream : Stream
    {
        public long BytesRead { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => BytesRead; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            BytesRead += count;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

public class FeedScheduleTests
{
    private static TimeSpan M(double minutes) => TimeSpan.FromMinutes(minutes);

    [Fact]
    public void Interval_FollowsTheUserThenTheFeed()
    {
        Assert.Equal(M(30), FeedSchedule.GetInterval(null, null));
        Assert.Equal(M(30), FeedSchedule.GetInterval(null, M(5)));
        Assert.Equal(M(120), FeedSchedule.GetInterval(null, M(120)));
        Assert.Equal(M(360), FeedSchedule.GetInterval(null, M(60 * 24 * 30)));
        Assert.Equal(M(15), FeedSchedule.GetInterval(M(15), M(120)));
        Assert.Equal(M(10), FeedSchedule.GetInterval(M(1), null));
    }

    [Fact]
    public void Delay_GrowsWithFailures_UpToALimit()
    {
        TimeSpan Delay(int failures) => FeedSchedule.GetDelay(M(30), failures, FeedFailure.ServerError, null, 0);
        Assert.Equal([M(30), M(30), M(60), M(120)], new[] { 0, 1, 2, 3 }.Select(Delay));
        Assert.Equal(M(720), Delay(50));
    }

    [Fact]
    public void Delay_RespectsTheServer_AndIsSpreadOnlyLater()
    {
        Assert.Equal(M(90), FeedSchedule.GetDelay(M(30), 1, FeedFailure.TooManyRequests, M(90), 0));
        Assert.Equal(M(30), FeedSchedule.GetDelay(M(30), 1, FeedFailure.TooManyRequests, M(1), 0));
        Assert.Equal(TimeSpan.FromDays(1), FeedSchedule.GetDelay(M(30), 1, FeedFailure.TooManyRequests, TimeSpan.FromDays(300), 0));
        Assert.Equal(M(33), FeedSchedule.GetDelay(M(30), 0, FeedFailure.None, null, 1));
    }
}
