using System.Net;
using System.Text;
using Wintor.Core.Feeds;

namespace Wintor.Core.Tests.Feeds;

public sealed class FeedServiceTests : IDisposable
{
    private const string Url = "https://feeds.example.org/rss?passkey=SECRET";
    private static readonly Uri Address = new(Url);

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "WintorFeedTests", Guid.NewGuid().ToString("N"));
    private readonly FakeWeb _web = new();
    private readonly ManualTime _time = new();
    private readonly FakeApp _app = new();
    private readonly List<string> _log = [];
    private FeedService _service;

    public FeedServiceTests() => _service = Start(out _);

    public void Dispose()
    {
        // Whatever a test did, the key is in no log line.
        Assert.DoesNotContain(_log, line => line.Contains("SECRET", StringComparison.Ordinal));
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private FeedService Start(out FeedLoadResult result)
    {
        var service = new FeedService(new FeedStore(_directory), new FeedDownloader(_web.GetClient, _time), _app, _time, new Random(1),
            line =>
            {
                lock (_log)
                {
                    _log.Add(line);
                }
            });
        result = service.Load();
        return service;
    }

    private void Publish(params string[] items) => _web.Set(Url, Sample.Rss(items));

    private async Task<FeedSubscription> SubscribeAsync(params string[] items)
    {
        Publish(items);
        FeedSubscription feed = _service.Subscribe(Address);
        await _service.CheckDueAsync();
        return feed;
    }

    private Task NextCheckAsync()
    {
        _time.Advance(TimeSpan.FromHours(1));
        return _service.CheckDueAsync();
    }

    private static FeedRule Everything => new() { AllFeeds = true };

    [Fact]
    public async Task FirstCheck_DownloadsNothing_ThenOnlyNewItems()
    {
        _service.SaveRule(Everything with { SaveDirectory = @"D:\Movies", Label = "Open", AddPaused = true });
        FeedSubscription feed = await SubscribeAsync(Sample.Item("Old"));
        Assert.Empty(_app.Added);
        Assert.Equal("Old", Assert.Single(_service.GetItems(feed.Id)).Item.Title);

        Publish(Sample.Item("New 2"), Sample.Item("New 1"), Sample.Item("Old"));
        await NextCheckAsync();
        await NextCheckAsync();
        Assert.Equal(["New 1", "New 2"], _app.Titles);
        FeedTorrent torrent = _app.Added[0];
        Assert.Equal((@"D:\Movies", "Open", true), (torrent.SaveDirectory, torrent.Label, torrent.AddPaused));
        Assert.Equal([FeedItemState.Added, FeedItemState.Added, FeedItemState.None], _service.GetItems(feed.Id).Select(e => e.State));
    }

    [Fact]
    public async Task Restart_KeepsFeedsRulesItemsAndHistory_AndDoesNotDownloadAgain()
    {
        _service.SaveRule(Everything);
        FeedSubscription feed = await SubscribeAsync(Sample.Item("Old"));
        Publish(Sample.Item("New"), Sample.Item("Old"));
        await NextCheckAsync();
        _app.Present.Clear(); // the user removed it
        int requests = _web.Requests.Count;

        _service = Start(out FeedLoadResult result);
        Assert.Equal(FeedLoadResult.Ok, result);
        Assert.Equal(feed, Assert.Single(_service.Feeds));
        Assert.Single(_service.Rules);
        Assert.Equal(["New", "Old"], _service.GetItems(feed.Id).Select(e => e.Item.Title));

        await _service.CheckDueAsync(); // not due yet
        Assert.Equal(requests, _web.Requests.Count);
        await NextCheckAsync();
        Assert.Equal(["New"], _app.Titles);
    }

    [Fact]
    public async Task NotModified_IsAskedForAfterARestart_AndKeepsTheItems()
    {
        _web.Set(Url, request =>
        {
            HttpResponseMessage response = request.Headers.NonValidated.Contains("If-None-Match")
                ? FakeWeb.Status(HttpStatusCode.NotModified)
                : FakeWeb.Ok(Encoding.UTF8.GetBytes(Sample.Rss(Sample.Item("Sintel"))));
            response.Headers.TryAddWithoutValidation("ETag", "\"1\"");
            return response;
        });
        FeedSubscription feed = _service.Subscribe(Address);
        await _service.CheckDueAsync();

        _service = Start(out _);
        await NextCheckAsync();
        Assert.Equal("\"1\"", _web.Requests[^1].Headers["If-None-Match"]);
        Assert.Single(_service.GetItems(feed.Id));

        // Without the saved items the whole feed is needed.
        File.Delete(Path.Combine(_directory, $"items-{feed.Id}.json"));
        _service = Start(out _);
        await NextCheckAsync();
        Assert.False(_web.Requests[^1].Headers.ContainsKey("If-None-Match"));
        Assert.Single(_service.GetItems(feed.Id));
    }

    [Fact]
    public async Task SameTorrent_FromTwoFeeds_IsAddedOnce()
    {
        const string Other = "https://other.example.org/rss";
        _service.SaveRule(Everything);
        _web.Set(Other, Sample.Rss());
        _service.Subscribe(new Uri(Other));
        await SubscribeAsync();

        // The second one says nothing about the hash until the file is there.
        Publish(Sample.Item("Sintel"));
        await NextCheckAsync();
        _web.Set(Other, Sample.Rss(Sample.FileItem("Sintel", "https://other.example.org/1.torrent")));
        _web.Set("https://other.example.org/1.torrent", Sample.Torrent("Sintel"));
        await NextCheckAsync();
        Assert.Single(_app.Added);
        Assert.Equal(1, _web.Count("https://other.example.org/1.torrent"));
    }

    [Fact]
    public async Task Rules_OnlyForTheirFeeds_AndNotForOthersOnceTheFeedIsGone()
    {
        const string Other = "https://other.example.org/rss";
        _web.Set(Other, Sample.Rss());
        FeedSubscription other = _service.Subscribe(new Uri(Other));
        await SubscribeAsync();
        _service.SaveRule(new FeedRule { FeedIds = [other.Id] });
        _service.Unsubscribe(other.Id);
        Assert.Empty(_service.Rules[0].FeedIds);

        Publish(Sample.Item("Sintel"));
        await NextCheckAsync();
        Assert.Empty(_app.Added);
    }

    [Fact]
    public async Task FirstMatchingRule_Decides()
    {
        _service.SaveRule(new FeedRule { AllFeeds = true, Contains = "pioneer", Label = "Shows" });
        _service.SaveRule(Everything with { Label = "Rest" });
        await SubscribeAsync();
        Publish(Sample.Item("Pioneer One S01E01 720p"));
        await NextCheckAsync();

        // The show rule has this episode; the rule for everything does not get to add it again.
        Publish(Sample.Item("Sintel"), Sample.Item("Pioneer One S01E01 1080p"), Sample.Item("Pioneer One S01E01 720p"));
        await NextCheckAsync();
        Assert.Equal([("Pioneer One S01E01 720p", "Shows"), ("Sintel", "Rest")], _app.Added.Select(t => (t.Title, t.Label ?? "")));
    }

    [Fact]
    public async Task Episode_IsDownloadedOnce_UnlessTheRuleSaysOtherwise()
    {
        _service.SaveRule(new FeedRule { AllFeeds = true });
        await SubscribeAsync();
        Publish(Sample.Item("Pioneer One 1x01 GroupB"), Sample.Item("Pioneer.One.S01E01.GroupA"), Sample.Item("Pioneer One S01E02"));
        await NextCheckAsync();
        Assert.Equal(["Pioneer One S01E02", "Pioneer.One.S01E01.GroupA"], _app.Titles);

        _service.SaveRule(_service.Rules[0] with { OncePerEpisode = false });
        Publish(Sample.Item("Pioneer One S01E01 GroupC"));
        await NextCheckAsync();
        Assert.Equal(3, _app.Added.Count);
    }

    [Fact]
    public async Task Proper_ReplacesOnlyWhenAsked_AndOnlyWhatIsStillThere()
    {
        _service.SaveRule(Everything);
        await SubscribeAsync();
        Publish(Sample.Item("Pioneer One S01E01"), Sample.Item("Pioneer One S01E02"));
        await NextCheckAsync();
        Publish(Sample.Item("Pioneer One S01E01 PROPER"));
        await NextCheckAsync();
        Assert.Equal(2, _app.Added.Count);

        _service.SaveRule(_service.Rules[0] with { ReplaceWithProper = true });
        _app.Present.Remove("torrent-1"); // S01E02, watched and removed
        Publish(Sample.Item("Pioneer One S01E01 REPACK"), Sample.Item("Pioneer One S01E02 REPACK"));
        await NextCheckAsync();
        await NextCheckAsync();
        Assert.Equal("Pioneer One S01E01 REPACK", Assert.Single(_app.Added.Skip(2)).Title);
        Assert.Equal(["torrent-2"], _app.Added[2].Replaces);
    }

    [Fact]
    public async Task Proper_ThatCameTogetherWithTheFirstRelease_IsTheOnlyOne()
    {
        _service.SaveRule(Everything);
        await SubscribeAsync();
        Publish(Sample.Item("Pioneer One S01E01 PROPER"), Sample.Item("Pioneer One S01E01"));
        await NextCheckAsync();
        Assert.Equal(["Pioneer One S01E01 PROPER"], _app.Titles);
    }

    [Fact]
    public async Task FailedTorrent_IsTriedAgain_AlsoAfterItLeftTheFeedAndARestart()
    {
        const string File = "https://feeds.example.org/1.torrent?passkey=SECRET";
        _service.SaveRule(Everything);
        FeedSubscription feed = await SubscribeAsync();
        _web.Set(File, _ => FakeWeb.Status(HttpStatusCode.BadGateway));
        Publish(Sample.FileItem("Sintel", File));
        await NextCheckAsync();
        FeedEntry entry = Assert.Single(_service.GetItems(feed.Id));
        Assert.Equal((FeedItemState.Waiting, FeedFailure.ServerError), (entry.State, entry.Failure));

        Publish();
        _service = Start(out _);
        _web.Set(File, Sample.Torrent("Sintel"));
        await NextCheckAsync();
        Assert.Equal(["Sintel"], _app.Titles);
        Assert.Equal(Sample.Torrent("Sintel"), _app.Added[0].File);
    }

    [Fact]
    public async Task HopelessTorrent_IsGivenUp_AndCanBeStartedByHand()
    {
        const string File = "https://feeds.example.org/1.torrent";
        _service.SaveRule(Everything);
        FeedSubscription feed = await SubscribeAsync();
        _web.Set(File, "<html>Log in</html>");
        Publish(Sample.FileItem("Sintel", File));
        for (int i = 0; i < 6; i++)
        {
            await NextCheckAsync();
        }

        FeedEntry entry = Assert.Single(_service.GetItems(feed.Id));
        Assert.Equal((FeedItemState.Failed, FeedFailure.NotATorrent), (entry.State, entry.Failure));
        Assert.Equal(3, _web.Count(File));

        _web.Set(File, Sample.Torrent("Sintel"));
        await _service.DownloadAsync(feed.Id, entry.Item);
        Assert.Single(_app.Added);
        Assert.Equal(FeedItemState.Added, _service.GetItems(feed.Id)[0].State);
    }

    [Fact]
    public async Task AppError_IsNotTheEnd_AndItsTextIsNotLogged()
    {
        _service.SaveRule(Everything);
        await SubscribeAsync();
        _app.Error = new InvalidOperationException("magnet with SECRET");
        Publish(Sample.Item("Sintel"));
        await NextCheckAsync();
        Assert.Contains(_log, l => l.Contains(nameof(InvalidOperationException), StringComparison.Ordinal));

        _app.Error = null;
        await NextCheckAsync();
        Assert.Single(_app.Added);
    }

    [Fact]
    public async Task Matches_AreDownloadedOnlyWhenAsked_EachEpisodeAndTorrentOnce_AndNotAgain()
    {
        const string otherUrl = "https://other.example.org/rss";
        FeedSubscription feed = await SubscribeAsync(
            Sample.Item("Pioneer.One.S01E02.720p"), Sample.Item("Pioneer.One.S01E01.PROPER.720p"),
            Sample.Item("Pioneer.One.S01E01.720p"), Sample.Item("Ubuntu"));
        _web.Set(otherUrl, Sample.Rss(Sample.Item("Pioneer.One.S01E02.720p"), Sample.Item("Sintel")));
        _service.Subscribe(new Uri(otherUrl));
        await _service.CheckDueAsync();

        var shows = new FeedRule { AllFeeds = true, Contains = "pioneer one", Label = "Shows" };
        _service.SaveRule(shows);
        Assert.Equal(
            [
                FeedMatch.SameTorrent, FeedMatch.Matches, FeedMatch.EpisodeAlreadyAdded, FeedMatch.MissingWord,
                FeedMatch.Matches, FeedMatch.MissingWord,
            ], _service.Preview(shows).Select(e => e.Match));
        await NextCheckAsync();
        Assert.Empty(_app.Added);

        int finished = 0;
        _service.AddingFinished += () => finished++;
        await _service.DownloadMatchesAsync(shows.Id);
        Assert.Equal(1, finished);
        Assert.Equal(["Pioneer.One.S01E01.PROPER.720p", "Pioneer.One.S01E02.720p"], _app.Titles.Order());
        Assert.All(_app.Added, t => Assert.Equal(("Shows", false), (t.Label, t.IsByHand)));

        _app.Present.Clear(); // removed by the user
        await _service.DownloadMatchesAsync(shows.Id);
        await _service.DownloadMatchesAsync("no such rule");
        Assert.Equal(2, _app.Added.Count);
        Assert.DoesNotContain(_service.Preview(shows), e => e.Match == FeedMatch.Matches);
        Assert.Equal(FeedItemState.Added, _service.GetItems(feed.Id)[0].State);
    }

    [Fact]
    public async Task SilentFeed_DoesNotHoldUpTheOthers()
    {
        const string silentUrl = "https://silent.example.org/rss";
        FeedSubscription good = await SubscribeAsync(Sample.Item("Old"));
        _web.SetAsync(silentUrl, async (_, token) =>
        {
            await Task.Delay(Timeout.Infinite, token);
            return FakeWeb.Ok([]);
        });
        FeedSubscription silent = _service.Subscribe(new Uri(silentUrl));
        Publish(Sample.Item("New"), Sample.Item("Old"));
        _time.Advance(TimeSpan.FromHours(1));
        Task all = _service.CheckDueAsync();
        while (_service.GetItems(good.Id).Count < 2 || _service.GetStatus(silent.Id) is not { IsChecking: true } || _web.Count(silentUrl) == 0)
        {
            await Task.Delay(5);
        }

        await _service.CheckNowAsync(good.Id);
        await _service.DownloadAsync(good.Id, _service.GetItems(good.Id)[0].Item);
        Assert.Equal(["New"], _app.Titles);
        Assert.True(_app.Added[0].IsByHand);

        _time.Advance(FeedDownloader.Timeout);
        await all;
        Assert.Equal(FeedFailure.Timeout, _service.GetStatus(silent.Id)!.Failure);
        Assert.Equal(FeedFailure.None, _service.GetStatus(good.Id)!.Failure);
    }

    [Fact]
    public async Task Preview_ShowsWhatARuleTakes_AndWhyNot()
    {
        FeedSubscription feed = await SubscribeAsync(Sample.Item("Sintel 1080p"), Sample.Item("Sintel 720p"), Sample.Item("Ubuntu"));
        var rule = new FeedRule { FeedIds = [feed.Id], Contains = "sintel", Excludes = "720p" };
        IReadOnlyList<FeedPreviewEntry> preview = _service.Preview(rule);
        Assert.Equal([FeedMatch.Matches, FeedMatch.HasExcludedWord, FeedMatch.MissingWord], preview.Select(p => p.Match));

        // Saving the rule downloads nothing old by itself; the user picks from the preview.
        _service.SaveRule(rule);
        await NextCheckAsync();
        Assert.Empty(_app.Added);
        await _service.DownloadAsync(feed.Id, preview[0].Item, rule.Id);
        Assert.Single(_app.Added);
        Assert.Equal(FeedMatch.AlreadyAdded, _service.Preview(rule)[0].Match);

        Assert.Empty(_service.Preview(new FeedRule()));
        _service.SaveRule(Everything);
        Assert.Equal(FeedMatch.TakenByAnotherRule, _service.Preview(_service.Rules[1])[0].Match);
    }

    [Fact]
    public async Task Failures_WaitLongerAndLonger_AndRetryAfterHoldsForAManualCheckToo()
    {
        FeedSubscription feed = await SubscribeAsync();
        _web.Set(Url, _ => FakeWeb.Status(HttpStatusCode.InternalServerError));
        TimeSpan Wait() => _service.GetStatus(feed.Id)!.NextCheck - _time.GetUtcNow();
        await NextCheckAsync();
        Assert.InRange(Wait().TotalMinutes, 30, 33);
        await _service.CheckNowAsync(feed.Id);
        Assert.InRange(Wait().TotalMinutes, 60, 66);
        Assert.Equal(FeedFailure.ServerError, _service.GetStatus(feed.Id)!.Failure);

        _web.Set(Url, _ => FakeWeb.Status(HttpStatusCode.TooManyRequests, ("Retry-After", "7200")));
        await _service.CheckNowAsync(feed.Id);
        int requests = _web.Requests.Count;
        await _service.CheckNowAsync(feed.Id);
        Assert.Equal(requests, _web.Requests.Count);

        Publish();
        _time.Advance(TimeSpan.FromHours(3));
        await _service.CheckNowAsync(feed.Id);
        Assert.Equal(FeedFailure.None, _service.GetStatus(feed.Id)!.Failure);
        Assert.InRange(Wait().TotalMinutes, 30, 33);
    }

    [Fact]
    public async Task ClosedNetwork_SendsNothing_AndGoesOnWhenItOpens()
    {
        _service.SaveRule(Everything);
        FeedSubscription feed = await SubscribeAsync();
        Publish(Sample.Item("Sintel"));
        _web.IsClosed = true;
        int requests = _web.Requests.Count;
        for (int i = 0; i < 10; i++)
        {
            await NextCheckAsync();
        }

        Assert.Equal(requests, _web.Requests.Count);
        Assert.Equal(FeedFailure.NetworkClosed, _service.GetStatus(feed.Id)!.Failure);

        _web.IsClosed = false;
        _service.OnNetworkRestored();
        await _service.CheckDueAsync();
        Assert.Single(_app.Added);
    }

    [Fact]
    public async Task ClockSetBack_DoesNotStopTheFeed()
    {
        _time.Advance(TimeSpan.FromDays(3000));
        await SubscribeAsync();
        _time.Advance(TimeSpan.FromDays(-3000));
        int requests = _web.Requests.Count;
        await _service.CheckDueAsync();
        Assert.Equal(requests + 1, _web.Requests.Count);
    }

    [Fact]
    public async Task NewAddress_CountsAsANewFeed()
    {
        const string Other = "https://other.example.org/rss";
        _service.SaveRule(Everything);
        FeedSubscription feed = await SubscribeAsync(Sample.Item("a"));
        _web.Set(Other, Sample.Rss(Sample.Item("b"), Sample.Item("c")));
        _service.Update(feed with { Address = new Uri(Other) });
        await _service.CheckDueAsync();
        Assert.Equal(["b", "c"], _service.GetItems(feed.Id).Select(e => e.Item.Title));
        Assert.Empty(_app.Added);
    }

    [Fact]
    public async Task Subscribe_WithTheFetchedContent_DoesNotDownloadItTwice()
    {
        Publish(Sample.Item("Old"));
        _service.SaveRule(Everything);
        FeedContent content = await _service.FetchAsync(Address);
        FeedSubscription feed = _service.Subscribe(Address, content: content);
        await _service.CheckDueAsync();
        Assert.Single(_web.Requests);
        Assert.Equal("Open movies", feed.Name);
        Assert.Same(feed, _service.Subscribe(Address));

        Publish(Sample.Item("New"), Sample.Item("Old"));
        await NextCheckAsync();
        Assert.Equal(["New"], _app.Titles);
    }

    [Fact]
    public async Task DamagedFiles_FallBackToTheCopy_AndBringNothingOldBack()
    {
        _service.SaveRule(Everything);
        await SubscribeAsync(Sample.Item("Old"));
        Publish(Sample.Item("New"), Sample.Item("Old"));
        await NextCheckAsync();
        await NextCheckAsync();
        Assert.Single(_app.Added);

        foreach (string name in new[] { FeedStore.ConfigName, FeedStore.HistoryName })
        {
            File.WriteAllText(Path.Combine(_directory, name), "{ \"Feeds\": [ nonsense");
        }

        _service = Start(out FeedLoadResult result);
        Assert.Equal(FeedLoadResult.Restored, result);
        Assert.Single(_service.Feeds);
        await NextCheckAsync();
        Assert.Single(_app.Added);

        // Rules work again after that check.
        Publish(Sample.Item("Newer"), Sample.Item("New"), Sample.Item("Old"));
        await NextCheckAsync();
        Assert.Equal(["New", "Newer"], _app.Titles);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{ \"Feeds\": null }")]
    [InlineData("\0\0\0\0")]
    public void DamagedWithoutACopy_StartsEmpty(string content)
    {
        Directory.CreateDirectory(_directory);
        File.WriteAllText(Path.Combine(_directory, FeedStore.ConfigName), content);
        File.WriteAllText(Path.Combine(_directory, FeedStore.HistoryName), content);
        _service = Start(out FeedLoadResult result);
        Assert.Equal(FeedLoadResult.Lost, result);
        Assert.Empty(_service.Feeds);
        Assert.True(File.Exists(Path.Combine(_directory, FeedStore.ConfigName + ".corrupt")));
        _service.Subscribe(Address);
        Assert.Single(Start(out _).Feeds);
    }

    [Fact]
    public void LockedFile_OrOneFromANewerWintor_IsNotOverwritten()
    {
        _service.Subscribe(Address);
        string path = Path.Combine(_directory, FeedStore.ConfigName);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            _service = Start(out FeedLoadResult result);
            Assert.Equal(FeedLoadResult.Unavailable, result);
        }

        _service.Subscribe(new Uri("https://other.example.org/rss"));
        Assert.Equal(Address, Assert.Single(Start(out _).Feeds).Address);

        File.WriteAllText(path, "{ \"Version\": 99 }");
        Assert.Equal(FeedLoadResult.Unavailable, Load(out _service));
        _service.Subscribe(Address);
        Assert.Contains("99", File.ReadAllText(path));

        FeedLoadResult Load(out FeedService service)
        {
            service = Start(out FeedLoadResult result);
            return result;
        }
    }

    [Fact]
    public async Task History_HasNoLinks()
    {
        const string File = "https://feeds.example.org/1.torrent?passkey=SECRET";
        _service.SaveRule(Everything);
        await SubscribeAsync();
        _web.Set(File, Sample.Torrent("Sintel"));
        Publish(Sample.FileItem("Sintel", File));
        await NextCheckAsync();
        Assert.Single(_app.Added);
        Assert.DoesNotContain("SECRET", System.IO.File.ReadAllText(Path.Combine(_directory, FeedStore.HistoryName)));
    }

    [Fact]
    public async Task UnsubscribingDuringACheck_IsFine()
    {
        FeedSubscription feed = await SubscribeAsync();
        var asked = new SemaphoreSlim(0);
        var answer = new TaskCompletionSource<HttpResponseMessage>();
        _web.SetAsync(Url, (_, _) =>
        {
            asked.Release();
            return answer.Task;
        });
        Task check = _service.CheckNowAsync(feed.Id);
        await asked.WaitAsync();
        Assert.True(_service.GetStatus(feed.Id)!.IsChecking);
        _service.Unsubscribe(feed.Id);
        answer.SetResult(FakeWeb.Ok(Encoding.UTF8.GetBytes(Sample.Rss(Sample.Item("a")))));
        await check;
        Assert.Null(_service.GetStatus(feed.Id));
        Assert.Empty(Directory.GetFiles(_directory, "items-*"));
    }

    [Fact]
    public async Task Run_SpreadsTheStart_ChecksOnTime_AndStops()
    {
        _service.SaveRule(Everything);
        await SubscribeAsync();
        Publish(Sample.Item("Sintel"));
        _time.Advance(TimeSpan.FromDays(1));
        int requests = _web.Requests.Count;

        using var stop = new CancellationTokenSource();
        Task run = _service.RunAsync(stop.Token);
        await UntilAsync(() => _time.TimerCount > 0); // it waits
        Assert.Equal(requests, _web.Requests.Count);
        _time.Advance(TimeSpan.FromMinutes(1));
        await UntilAsync(() => _app.Added.Count == 1);

        // A new subscription wakes it up without waiting for the clock.
        const string Other = "https://other.example.org/rss";
        _web.Set(Other, Sample.Rss());
        await UntilAsync(() => _time.TimerCount > 0);
        _service.Subscribe(new Uri(Other));
        await UntilAsync(() => _web.Count(Other) == 1);

        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Run_StopsOnlyWhenItsChecksAreOver()
    {
        await SubscribeAsync();
        var asked = new SemaphoreSlim(0);
        var answer = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        _web.SetAsync(Url, (_, _) =>
        {
            asked.Release();
            return answer.Task;
        });
        using var stop = new CancellationTokenSource();
        Task run = _service.RunAsync(stop.Token);
        await UntilAsync(() => _time.TimerCount > 0);
        _time.Advance(TimeSpan.FromDays(1));
        await asked.WaitAsync();

        await stop.CancelAsync();
        await Task.Delay(100);
        Assert.False(run.IsCompleted);

        answer.SetResult(new HttpResponseMessage());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public async Task Run_SurvivesACheckSomeoneElseCancelled()
    {
        FeedSubscription feed = await SubscribeAsync();
        var asked = new SemaphoreSlim(0);
        _web.SetAsync(Url, async (_, token) =>
        {
            asked.Release();
            await Task.Delay(Timeout.Infinite, token);
            return new HttpResponseMessage();
        });
        _time.Advance(TimeSpan.FromHours(1));
        using var cancel = new CancellationTokenSource();
        Task byHand = _service.CheckNowAsync(feed.Id, cancel.Token);
        await asked.WaitAsync();
        Task due = _service.CheckDueAsync();
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => byHand);
        await due;
    }

    // Other threads need a moment; the limit is only there for a test that is broken.
    private static async Task UntilAsync(Func<bool> condition)
    {
        for (int i = 0; !condition(); i++)
        {
            Assert.True(i < 2000, "It never happened.");
            await Task.Delay(5);
        }
    }
}

public class FeedHistoryTests
{
    private static readonly DateOnly Today = new(2026, 12, 30);

    private static FeedItem Item(string key) => new() { Title = key, Keys = [key], MagnetLink = "magnet:" };

    [Fact]
    public void Seen_IsForgottenOnlyLongAfterTheItemLeft()
    {
        var state = new FeedState();
        FeedHistory.Observe(state, [Item("a"), Item("b")], Today);
        Assert.Empty(FeedHistory.Observe(state, [Item("b")], Today.AddDays(100)));
        Assert.Contains("a", state.Seen.Keys);
        Assert.Empty(FeedHistory.Observe(state, [Item("b")], Today.AddDays(200)));
        Assert.Equal(["b"], state.Seen.Keys);
        Assert.Single(FeedHistory.Observe(state, [Item("a"), Item("b")], Today.AddDays(200)));
    }

    [Fact]
    public void Nothing_GrowsForever()
    {
        var history = new FeedHistory();
        FeedState state = history.GetState("f");
        for (int day = 0; day < 20; day++)
        {
            FeedHistory.Observe(state, Enumerable.Range(0, 500).Select(i => Item($"{day}-{i}")).ToList(), Today.AddDays(day));
        }

        Assert.Equal(FeedHistory.MaxSeenPerFeed, state.Seen.Count);
        Assert.Contains("19-0", state.Seen.Keys);
        Assert.DoesNotContain("0-0", state.Seen.Keys);

        for (int i = 0; i < FeedHistory.MaxAdded + 10; i++)
        {
            history.AddDone(new PendingTorrent { FeedId = "f", Item = Item($"{i}") }, null, null, default);
        }

        Assert.Equal(FeedHistory.MaxAdded, history.Added.Count);
        Assert.Equal(["10"], history.Added[0].Keys);

        for (int i = 0; i < FeedHistory.MaxFailed + 10; i++)
        {
            history.AddPending(new PendingTorrent { FeedId = "f", Item = Item($"{i}"), HasFailed = true });
        }

        Assert.Equal(FeedHistory.MaxFailed, history.Pending.Count);
        Assert.Equal(["10"], history.Pending[0].Item.Keys);
    }
}
