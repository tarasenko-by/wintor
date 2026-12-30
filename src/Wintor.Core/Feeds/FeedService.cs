namespace Wintor.Core.Feeds;

/// <summary>How a feed is doing.</summary>
public sealed record FeedStatus(
    bool IsChecking,
    DateTimeOffset? LastSuccess,
    DateTimeOffset NextCheck,
    FeedFailure Failure);

public enum FeedItemState
{
    None,

    /// <summary>About to be added, or waiting for another try.</summary>
    Waiting,
    Added,

    /// <summary>Given up after several tries.</summary>
    Failed,
}

/// <summary>An item of a feed with what became of it.</summary>
public sealed record FeedEntry(FeedItem Item, FeedItemState State, FeedFailure Failure);

/// <summary>What a rule would do with an item.</summary>
public sealed record FeedPreviewEntry(string FeedId, FeedItem Item, FeedMatch Match);

/// <summary>
/// The feeds: checks them on time, runs the rules over what is new and hands the torrents to the app. Can be called
/// from any thread. Nothing is requested except the addresses the user entered and the links in those feeds.
/// </summary>
public sealed class FeedService
{
    private const int ParallelSites = 4;
    private const int MaxAttempts = 6;

    // A missing file or a page in its place may be a site publishing the item a little too early, but not for long.
    private const int MaxHopelessAttempts = 3;

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MinWait = TimeSpan.FromSeconds(1);

    private readonly FeedStore _store;
    private readonly FeedDownloader _downloader;
    private readonly IFeedTarget _target;
    private readonly TimeProvider _time;
    private readonly Random _random;
    private readonly Action<string>? _log;

    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _adding = new(1, 1);
    private readonly Dictionary<string, Task> _checks = [];
    private readonly Dictionary<string, List<FeedItem>?> _items = [];
    private FeedConfig _config = new();
    private FeedHistory _history = new();
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <param name="log">Gets texts without addresses, keys or titles.</param>
    public FeedService(FeedStore store, FeedDownloader downloader, IFeedTarget target, TimeProvider? time = null, Random? random = null, Action<string>? log = null)
    {
        _store = store;
        _downloader = downloader;
        _target = target;
        _time = time ?? TimeProvider.System;
        _random = random ?? Random.Shared;
        _log = log;
    }

    /// <summary>Feeds, rules, states or items changed. Comes on any thread.</summary>
    public event Action? Changed;

    /// <summary>
    /// Everything that was due has been handed to the app or put off: the moment to tell the user about all of it at
    /// once. Comes on any thread, also when there was nothing.
    /// </summary>
    public event Action? AddingFinished;

    public IReadOnlyList<FeedSubscription> Feeds
    {
        get
        {
            lock (_lock)
            {
                return [.. _config.Feeds];
            }
        }
    }

    /// <summary>In order: the first rule that matches an item decides about it.</summary>
    public IReadOnlyList<FeedRule> Rules
    {
        get
        {
            lock (_lock)
            {
                return [.. _config.Rules];
            }
        }
    }

    /// <summary>
    /// Reads the saved feeds and history; never throws because of what is in the files. Returns the worse of the two
    /// results, so the app can tell the user.
    /// </summary>
    public FeedLoadResult Load()
    {
        lock (_lock)
        {
            (_config, FeedLoadResult config) = _store.LoadConfig();
            (_history, FeedLoadResult history) = _store.LoadHistory();
            _items.Clear();
            var ids = _config.Feeds.Select(f => f.Id).ToHashSet();
            if (config == FeedLoadResult.Ok)
            {
                foreach (string id in _history.Feeds.Keys.Where(id => !ids.Contains(id)).ToList())
                {
                    _history.Feeds.Remove(id);
                }
            }

            FeedLoadResult result = config > history ? config : history;
            if (result != FeedLoadResult.Ok)
            {
                _log?.Invoke($"Feeds loaded with problems: list {config}, history {history}");
            }

            return result;
        }
    }

    // ---- Feeds and rules ----

    /// <summary>Downloads a feed without subscribing, to check the address and show what is in it.</summary>
    /// <exception cref="FeedException">The address does not work.</exception>
    public Task<FeedContent> FetchAsync(Uri address, CancellationToken cancellationToken = default) =>
        _downloader.GetFeedAsync(address, cancellationToken: cancellationToken);

    /// <summary>
    /// Adds a feed. What is in it now is not downloaded by itself. An address that is there already returns that feed.
    /// </summary>
    /// <param name="content">What <see cref="FetchAsync"/> returned, if it was called: saves downloading it again.</param>
    public FeedSubscription Subscribe(Uri address, string? name = null, FeedContent? content = null)
    {
        if (!FeedAddress.IsWeb(address))
        {
            throw new ArgumentException("Not a web address.", nameof(address));
        }

        FeedSubscription feed;
        lock (_lock)
        {
            if (_config.Feeds.Find(f => f.Address == address) is { } existing)
            {
                return existing;
            }

            string title = string.IsNullOrWhiteSpace(name) ? content?.Title ?? "" : name.Trim();
            feed = new FeedSubscription { Address = address, Name = title.Length > 0 ? title : FeedAddress.Describe(address) };
            _config.Feeds.Add(feed);
            _store.SaveConfig(_config);

            FeedState state = _history.GetState(feed.Id);
            state.NextCheck = _time.GetUtcNow();
            if (content is { IsNotModified: false })
            {
                Accept(feed, state, content);
                Succeed(feed, state);
                _store.SaveHistory(_history);
            }
        }

        Notify();
        return feed;
    }

    /// <summary>Saves a changed feed. Another address counts as another feed: its items are not downloaded by themselves.</summary>
    public void Update(FeedSubscription feed)
    {
        if (!FeedAddress.IsWeb(feed.Address))
        {
            throw new ArgumentException("Not a web address.", nameof(feed));
        }

        lock (_lock)
        {
            int index = _config.Feeds.FindIndex(f => f.Id == feed.Id);
            if (index < 0)
            {
                return;
            }

            FeedSubscription old = _config.Feeds[index];
            _config.Feeds[index] = feed;
            _store.SaveConfig(_config);
            FeedState state = _history.GetState(feed.Id);
            if (old.Address != feed.Address)
            {
                _history.Feeds[feed.Id] = new FeedState { Seen = state.Seen, NextCheck = _time.GetUtcNow() };
                _items[feed.Id] = null;
                _store.DeleteItems(feed.Id);
                _store.SaveHistory(_history);
            }
            else if (old.Interval != feed.Interval && state.Failures == 0)
            {
                Schedule(feed, state, null, state.LastSuccess);
                _store.SaveHistory(_history);
            }
        }

        Notify();
    }

    /// <summary>Removes a feed. Its torrents stay, and so does the memory of them.</summary>
    public void Unsubscribe(string feedId)
    {
        lock (_lock)
        {
            if (_config.Feeds.RemoveAll(f => f.Id == feedId) == 0)
            {
                return;
            }

            _config.Rules = _config.Rules.ConvertAll(r => r.FeedIds.Contains(feedId) ? r with { FeedIds = r.FeedIds.Where(id => id != feedId).ToList() } : r);
            _history.Feeds.Remove(feedId);
            _history.Pending.RemoveAll(p => p.FeedId == feedId);
            _items.Remove(feedId);
            _store.SaveConfig(_config);
            _store.SaveHistory(_history);
            _store.DeleteItems(feedId);
        }

        Notify();
    }

    /// <summary>
    /// Adds a rule at the end, or changes the one with the same id. It works on items that come from now on; for the
    /// ones already there, show <see cref="Preview"/> and let the user <see cref="DownloadAsync"/> them.
    /// </summary>
    public void SaveRule(FeedRule rule)
    {
        lock (_lock)
        {
            int index = _config.Rules.FindIndex(r => r.Id == rule.Id);
            if (index < 0)
            {
                _config.Rules.Add(rule);
            }
            else
            {
                _config.Rules[index] = rule;
            }

            _store.SaveConfig(_config);
        }

        Notify();
    }

    public void RemoveRule(string ruleId)
    {
        lock (_lock)
        {
            _config.Rules.RemoveAll(r => r.Id == ruleId);
            _history.Pending.RemoveAll(p => p.RuleId == ruleId && !p.IsByHand);
            _store.SaveConfig(_config);
            _store.SaveHistory(_history);
        }

        Notify();
    }

    /// <summary>Moves a rule to a place in the list.</summary>
    public void MoveRule(string ruleId, int index)
    {
        lock (_lock)
        {
            if (_config.Rules.Find(r => r.Id == ruleId) is not { } rule)
            {
                return;
            }

            _config.Rules.Remove(rule);
            _config.Rules.Insert(Math.Clamp(index, 0, _config.Rules.Count), rule);
            _store.SaveConfig(_config);
        }

        Notify();
    }

    // ---- What the UI shows ----

    public FeedStatus? GetStatus(string feedId)
    {
        lock (_lock)
        {
            return _config.Feeds.Exists(f => f.Id == feedId) && _history.GetState(feedId) is var state
                ? new FeedStatus(_checks.ContainsKey(feedId), state.LastSuccess, state.NextCheck, state.Failure)
                : null;
        }
    }

    /// <summary>The feed's items as of the last check, also after a restart.</summary>
    public IReadOnlyList<FeedEntry> GetItems(string feedId)
    {
        lock (_lock)
        {
            return (GetKnownItems(feedId) ?? []).ConvertAll(item =>
            {
                PendingTorrent? pending = _history.FindPending(feedId, item);
                FeedItemState state = pending is { HasFailed: false } ? FeedItemState.Waiting
                    : _history.FindAdded(feedId, item) is not null ? FeedItemState.Added
                    : pending is not null ? FeedItemState.Failed
                    : FeedItemState.None;
                return new FeedEntry(item, state, pending?.Failure ?? FeedFailure.None);
            });
        }
    }

    /// <summary>
    /// What a rule, saved or still being edited, makes of the items its feeds have now. Of several releases of one
    /// episode, or one torrent in several feeds, only the one that would be downloaded matches. A regular expression
    /// may take up to <see cref="FeedRuleMatcher.PatternTimeout"/>: call it off the UI thread.
    /// </summary>
    public IReadOnlyList<FeedPreviewEntry> Preview(FeedRule rule)
    {
        List<(string FeedId, List<FeedItem> Items)> feeds;
        List<FeedRule> earlier;
        lock (_lock)
        {
            feeds = _config.Feeds.Where(f => rule.AppliesTo(f.Id)).Select(f => (f.Id, GetKnownItems(f.Id) ?? [])).ToList();
            earlier = _config.Rules.TakeWhile(r => r.Id != rule.Id).Where(r => r.IsEnabled).ToList();
        }

        // The patterns run outside the lock, so a slow one does not hold up anything else.
        var matcher = new FeedRuleMatcher(rule);
        List<(FeedRule Rule, FeedRuleMatcher Matcher)> others = earlier.ConvertAll(r => (r, new FeedRuleMatcher(r)));
        var result = new List<FeedPreviewEntry>();
        foreach ((string feedId, List<FeedItem> items) in feeds)
        {
            foreach (FeedItem item in items)
            {
                FeedMatch match = matcher.Match(item);
                if (match == FeedMatch.Matches && others.Exists(o => o.Rule.AppliesTo(feedId) && o.Matcher.Match(item) == FeedMatch.Matches))
                {
                    match = FeedMatch.TakenByAnotherRule;
                }

                result.Add(new FeedPreviewEntry(feedId, item, match));
            }
        }

        FeedHistory history;
        lock (_lock)
        {
            history = new FeedHistory { Added = [.. _history.Added], Pending = [.. _history.Pending] };
        }

        var before = new FeedHistory { Added = history.Added, Pending = [.. history.Pending] };
        foreach (int i in InOrderOfAdding(result))
        {
            FeedPreviewEntry entry = result[i];
            FeedMatch match = history.Decide(entry.FeedId, rule, entry.Item);
            if (match == FeedMatch.Matches)
            {
                history.AddPending(CreatePending(entry.FeedId, entry.Item, rule));
            }
            else if (match == FeedMatch.AlreadyAdded && before.Decide(entry.FeedId, rule, entry.Item) == FeedMatch.Matches)
            {
                match = FeedMatch.SameTorrent;
            }

            result[i] = entry with { Match = match };
        }

        return result;
    }

    // As ApplyRules does it: a PROPER first, then the oldest first (feeds start with the newest).
    private static List<int> InOrderOfAdding(List<FeedPreviewEntry> entries) => Enumerable.Range(0, entries.Count)
        .Where(i => entries[i].Match == FeedMatch.Matches)
        .Reverse()
        .OrderByDescending(i => EpisodeInfo.Parse(entries[i].Item.Title)?.Revision ?? 0)
        .ToList();

    // ---- Work ----

    /// <summary>
    /// Checks the feeds on time until cancelled. After a start, feeds that are overdue are checked over the first
    /// minute and not all at once.
    /// </summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        DateTimeOffset now = _time.GetUtcNow();
        lock (_lock)
        {
            foreach (FeedSubscription feed in _config.Feeds)
            {
                FeedState state = _history.GetState(feed.Id);
                if (state.NextCheck <= now)
                {
                    state.NextCheck = now + TimeSpan.FromSeconds(5 + (_random.NextDouble() * 55));
                }
            }
        }

        try
        {
            while (true)
            {
                Task wake;
                lock (_lock)
                {
                    wake = _wake.Task;
                }

                await CheckDueAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    // Never for long: after sleep or a changed clock the wait would not match the schedule any more.
                    await wake.WaitAsync(GetWait(), _time, cancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
        }
        finally
        {
            // A check that has its answer may be saving it: stopped means that nothing is written any more.
            Task[] checks;
            lock (_lock)
            {
                checks = [.. _checks.Values];
            }

            await Task.WhenAll(checks).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Checks every feed whose time has come, and tries again to add what did not work before.</summary>
    public async Task CheckDueAsync(CancellationToken cancellationToken = default)
    {
        List<IGrouping<string, FeedSubscription>> sites;
        lock (_lock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            sites = _config.Feeds.Where(f => f.IsEnabled && IsDue(_history.GetState(f.Id).NextCheck, now))
                .GroupBy(f => FeedAddress.Describe(f.Address), StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        // Several sites at once, so a silent one does not hold up the rest; one request at a time for each site.
        await Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = ParallelSites, CancellationToken = cancellationToken },
            async (site, token) =>
            {
                foreach (FeedSubscription feed in site)
                {
                    try
                    {
                        await StartCheck(feed.Id, token).WaitAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        // A check started by hand that its caller gave up on. The feed is still due.
                    }
                }
            }).ConfigureAwait(false);
        await AddPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks one feed now. Does nothing if its server asked to wait longer; see <see cref="GetStatus"/> for the result.
    /// </summary>
    public async Task CheckNowAsync(string feedId, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            // A wait longer than the longest one we grant is left over from a changed clock.
            if (_history.GetState(feedId).NotBefore is { } notBefore && !IsDue(notBefore, _time.GetUtcNow()))
            {
                return;
            }
        }

        await StartCheck(feedId, cancellationToken).WaitAsync(cancellationToken).ConfigureAwait(false);
        await AddPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Downloads an item because the user asked for it, whatever the history says.</summary>
    /// <param name="ruleId">The rule whose preview it was chosen from: gives the folder and label, and counts the episode.</param>
    public async Task DownloadAsync(string feedId, FeedItem item, string? ruleId = null, CancellationToken cancellationToken = default)
    {
        if (!item.CanDownload)
        {
            return;
        }

        lock (_lock)
        {
            _history.AddPending(CreatePending(feedId, item, _config.Rules.Find(r => r.Id == ruleId)) with { IsByHand = true });
            _store.SaveHistory(_history);
        }

        Changed?.Invoke();
        await AddPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Downloads what a saved rule matches in its feeds right now, because the user said yes to it. By the rule's own
    /// terms: each episode once, nothing that was added before. Call it off the UI thread, like <see cref="Preview"/>.
    /// </summary>
    public async Task DownloadMatchesAsync(string ruleId, CancellationToken cancellationToken = default)
    {
        if (Rules.FirstOrDefault(r => r.Id == ruleId) is not { } rule)
        {
            return;
        }

        List<FeedPreviewEntry> matches = Preview(rule).Where(e => e.Match == FeedMatch.Matches).Reverse().ToList();
        lock (_lock)
        {
            // The rule or a feed may be gone by now, or a check may have been quicker.
            if (!_config.Rules.Exists(r => r.Id == ruleId))
            {
                return;
            }

            foreach (FeedPreviewEntry entry in matches.Where(e => _config.Feeds.Exists(f => f.Id == e.FeedId)))
            {
                if (_history.Decide(entry.FeedId, rule, entry.Item) == FeedMatch.Matches)
                {
                    _history.AddPending(CreatePending(entry.FeedId, entry.Item, rule));
                }
            }

            _store.SaveHistory(_history);
        }

        Changed?.Invoke();
        await AddPendingAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The network opened or came back: feeds and torrents that failed for the lack of it are tried again at once.
    /// </summary>
    public void OnNetworkRestored()
    {
        lock (_lock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            foreach (FeedState state in _history.Feeds.Values.Where(s => IsNetwork(s.Failure)))
            {
                state.NextCheck = now;
                state.Failures = 0;
            }

            _history.Pending = _history.Pending.ConvertAll(p => IsNetwork(p.Failure) && !p.HasFailed ? p with { NextAttempt = now } : p);
        }

        Notify();
    }

    private static bool IsNetwork(FeedFailure failure) => failure is FeedFailure.NetworkClosed or FeedFailure.Unreachable or FeedFailure.Timeout;

    // Further away than any delay we set: the clock was set back since.
    private static bool IsDue(DateTimeOffset time, DateTimeOffset now) => time <= now || time > now + (FeedSchedule.MaxInterval * 1.2);

    private TimeSpan GetWait()
    {
        lock (_lock)
        {
            DateTimeOffset now = _time.GetUtcNow();
            DateTimeOffset next = _config.Feeds.Where(f => f.IsEnabled).Select(f => _history.GetState(f.Id).NextCheck)
                .Concat(_history.Pending.Where(p => !p.HasFailed).Select(p => p.NextAttempt))
                .Append(now + MaxWait)
                .Min();
            return next - now > MinWait ? next - now : MinWait;
        }
    }

    // The first caller's token ends the check; the others stop waiting for it with their own.
    private Task StartCheck(string feedId, CancellationToken cancellationToken)
    {
        Task check;
        lock (_lock)
        {
            if (_checks.TryGetValue(feedId, out Task? running))
            {
                return running;
            }

            if (_config.Feeds.Find(f => f.Id == feedId) is not { } feed)
            {
                return Task.CompletedTask;
            }

            check = Task.Run(() => CheckAsync(feed, cancellationToken), CancellationToken.None);
            _checks[feedId] = check;
        }

        Changed?.Invoke();
        return check;
    }

    private async Task CheckAsync(FeedSubscription feed, CancellationToken cancellationToken)
    {
        try
        {
            string? etag = null, lastModified = null;
            lock (_lock)
            {
                // Without the items at hand "nothing changed" would leave the feed empty.
                if (GetKnownItems(feed.Id) is not null)
                {
                    FeedState state = _history.GetState(feed.Id);
                    (etag, lastModified) = (state.ETag, state.LastModified);
                }
            }

            FeedContent? content = null;
            FeedException? error = null;
            try
            {
                content = await _downloader.GetFeedAsync(feed.Address, etag, lastModified, cancellationToken).ConfigureAwait(false);
            }
            catch (FeedException e)
            {
                error = e;
                if (e.Failure != FeedFailure.NetworkClosed)
                {
                    _log?.Invoke($"Feed not checked: {e.Message}");
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // A feed we fail to read in some new way must not end the loop, or be asked for again every second.
                error = new FeedException(FeedFailure.NotAFeed, feed.Address);
                _log?.Invoke($"Feed not checked: {error.Message}, {e.GetType().Name} {RemoteFailure.Describe(e.HResult)}");
            }

            lock (_lock)
            {
                // Removed or given another address in the meantime: the answer is about something else.
                if (_config.Feeds.Find(f => f.Id == feed.Id) is not { } current || current.Address != feed.Address)
                {
                    return;
                }

                FeedState state = _history.GetState(feed.Id);
                if (content is null)
                {
                    Fail(current, state, error!);
                }
                else
                {
                    Accept(current, state, content);
                    Succeed(current, state);
                }

                _store.SaveHistory(_history);
            }
        }
        finally
        {
            lock (_lock)
            {
                _checks.Remove(feed.Id);
            }

            Changed?.Invoke();
        }
    }

    private void Accept(FeedSubscription feed, FeedState state, FeedContent content)
    {
        DateOnly today = DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);
        if (content.IsNotModified)
        {
            FeedHistory.Touch(state, GetKnownItems(feed.Id) ?? [], today);
        }
        else
        {
            List<FeedItem> items = [.. content.Items];
            _items[feed.Id] = items;
            _store.SaveItems(feed.Id, items);
            state.TimeToLive = content.TimeToLive;
            ApplyRules(feed, FeedHistory.Observe(state, items, today));
        }

        state.ETag = content.ETag;
        state.LastModified = content.LastModified;
    }

    private void ApplyRules(FeedSubscription feed, List<FeedItem> fresh)
    {
        if (fresh.Count == 0)
        {
            return;
        }

        List<(FeedRule Rule, FeedRuleMatcher Matcher)> rules = _config.Rules
            .Where(r => r.IsEnabled && r.AppliesTo(feed.Id)).Select(r => (r, new FeedRuleMatcher(r))).ToList();

        // A PROPER that came together with the first release goes first, and then only it is downloaded.
        foreach (FeedItem item in fresh.OrderByDescending(i => EpisodeInfo.Parse(i.Title)?.Revision ?? 0))
        {
            // The first rule decides alone, or a rule for everything would add what a rule for a show has turned down.
            FeedRule? rule = rules.Find(r => r.Matcher.Match(item) == FeedMatch.Matches).Rule;
            if (rule is not null && _history.Decide(feed.Id, rule, item) == FeedMatch.Matches)
            {
                _history.AddPending(CreatePending(feed.Id, item, rule));
            }
        }
    }

    private PendingTorrent CreatePending(string feedId, FeedItem item, FeedRule? rule)
    {
        EpisodeInfo? episode = rule is { OncePerEpisode: true } ? EpisodeInfo.Parse(item.Title) : null;
        return new PendingTorrent
        {
            FeedId = feedId,
            RuleId = rule?.Id,
            Item = item,
            Episodes = episode?.Keys ?? [],
            Revision = episode?.Revision ?? 0,
            NextAttempt = _time.GetUtcNow(),
        };
    }

    private void Succeed(FeedSubscription feed, FeedState state)
    {
        state.LastSuccess = _time.GetUtcNow();
        state.Failures = 0;
        state.Failure = FeedFailure.None;
        state.NotBefore = null;
        Schedule(feed, state, null, state.LastSuccess);
    }

    private void Fail(FeedSubscription feed, FeedState state, FeedException error)
    {
        DateTimeOffset now = _time.GetUtcNow();
        state.Failure = error.Failure;
        state.Failures += error.Failure == FeedFailure.NetworkClosed ? 0 : 1;
        Schedule(feed, state, error.RetryAfter, now);
        state.NotBefore = error.RetryAfter is { } wait ? now + (wait < FeedSchedule.MaxInterval ? wait : FeedSchedule.MaxInterval) : null;
    }

    private void Schedule(FeedSubscription feed, FeedState state, TimeSpan? retryAfter, DateTimeOffset? from) =>
        state.NextCheck = (from ?? _time.GetUtcNow()) + FeedSchedule.GetDelay(
            FeedSchedule.GetInterval(feed.Interval, state.TimeToLive), state.Failures, state.Failure, retryAfter, _random.NextDouble());

    private List<FeedItem>? GetKnownItems(string feedId)
    {
        if (!_items.TryGetValue(feedId, out List<FeedItem>? items))
        {
            _items[feedId] = items = _store.LoadItems(feedId);
        }

        return items;
    }

    // ---- Adding ----

    private async Task AddPendingAsync(CancellationToken cancellationToken)
    {
        // One at a time, or the same torrent from two feeds could be added by both.
        await _adding.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var tried = new HashSet<string>();
            while (true)
            {
                PendingTorrent? pending;
                FeedSubscription? feed;
                FeedRule? rule;
                List<AddedTorrent> replaced;
                lock (_lock)
                {
                    DateTimeOffset now = _time.GetUtcNow();
                    pending = _history.Pending.Find(p => !p.HasFailed && IsDue(p.NextAttempt, now) && tried.Add(p.FeedId + p.Item.Keys[0]));
                    if (pending is null)
                    {
                        return;
                    }

                    feed = _config.Feeds.Find(f => f.Id == pending.FeedId);
                    rule = _config.Rules.Find(r => r.Id == pending.RuleId);
                    replaced = pending.IsByHand ? [] : _history.FindReplaced(pending);
                }

                if (feed is null)
                {
                    Finish(pending, () => _history.Remove(pending));
                    continue;
                }

                await AddAsync(pending, feed, rule, replaced, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _adding.Release();
            AddingFinished?.Invoke();
        }
    }

    private async Task AddAsync(PendingTorrent pending, FeedSubscription feed, FeedRule? rule, List<AddedTorrent> replaced, CancellationToken cancellationToken)
    {
        FeedFailure failure;
        TimeSpan? retryAfter = null;
        try
        {
            List<string> present = replaced.Select(a => a.TorrentId).OfType<string>().Where(_target.HasTorrent).Distinct().ToList();
            if (replaced.Count > 0 && present.Count == 0)
            {
                // Watched and removed: a better release of it is of no use.
                Finish(pending, () => _history.Remove(pending));
                return;
            }

            FeedTorrentFile torrent = await GetTorrentAsync(pending.Item, feed, cancellationToken).ConfigureAwait(false);
            string? infoHash = torrent.InfoHash ?? pending.Item.InfoHash;
            string? knownId = null;
            bool isKnown = false;
            if (!pending.IsByHand && infoHash is not null)
            {
                lock (_lock)
                {
                    // Only now is it clear that another feed had the same torrent.
                    AddedTorrent? known = _history.Added.Find(a => a.InfoHash == infoHash);
                    (isKnown, knownId) = (known is not null, known?.TorrentId);
                }
            }

            string? id = isKnown ? knownId : await _target.AddAsync(new FeedTorrent
            {
                Title = pending.Item.Title,
                File = torrent.File,
                MagnetLink = torrent.MagnetLink,
                SaveDirectory = rule?.SaveDirectory,
                Label = rule?.Label,
                AddPaused = rule?.AddPaused ?? false,
                IsByHand = pending.IsByHand,
                Replaces = present,
            }, cancellationToken).ConfigureAwait(false);
            Finish(pending, () => _history.AddDone(pending, infoHash, id, _time.GetUtcNow()), isAdded: true);
            return;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (FeedException e)
        {
            (failure, retryAfter) = (e.Failure, e.RetryAfter);
            _log?.Invoke($"Torrent from a feed not downloaded: {e.Message}");
        }
        catch (Exception e)
        {
            // Whatever the engine throws must not stop the other feeds. The type only: the text may quote the link.
            failure = FeedFailure.AddFailed;
            _log?.Invoke($"Torrent from a feed not added: {e.GetType().Name} {RemoteFailure.Describe(e.HResult)}");
        }

        int attempts = pending.Attempts + (failure == FeedFailure.NetworkClosed ? 0 : 1);
        bool isHopeless = failure is FeedFailure.NotFound or FeedFailure.NotATorrent or FeedFailure.TooLarge or FeedFailure.BadRedirect;
        TimeSpan delay = FeedSchedule.GetDelay(RetryDelay, attempts, failure, retryAfter, _random.NextDouble());
        PendingTorrent next = pending with
        {
            Attempts = attempts,
            Failure = failure,
            NextAttempt = _time.GetUtcNow() + delay,
            HasFailed = attempts >= (isHopeless ? MaxHopelessAttempts : MaxAttempts),
        };
        Finish(pending, () => _history.AddPending(next));
    }

    /// <summary>The .torrent file if there is one, as it starts without looking for metadata, else the magnet link.</summary>
    private async Task<FeedTorrentFile> GetTorrentAsync(FeedItem item, FeedSubscription feed, CancellationToken cancellationToken)
    {
        var magnet = item.MagnetLink is null ? null : new FeedTorrentFile(null, item.MagnetLink, InfoHash.FromMagnet(item.MagnetLink));
        if (item.TorrentLink is null)
        {
            return magnet!;
        }

        try
        {
            return await _downloader.GetTorrentAsync(item.TorrentLink, feed.Address, cancellationToken).ConfigureAwait(false);
        }
        catch (FeedException e) when (magnet is not null && e.Failure != FeedFailure.NetworkClosed)
        {
            return magnet;
        }
    }

    // The feed or the rule may have been removed, and the item with it, while the torrent was on its way. One that did
    // get into the app is remembered all the same.
    private void Finish(PendingTorrent pending, Action change, bool isAdded = false)
    {
        lock (_lock)
        {
            if (isAdded || _history.Pending.Exists(p => ReferenceEquals(p.Item, pending.Item)))
            {
                change();
                _store.SaveHistory(_history);
            }
        }

        Changed?.Invoke();
    }

    private void Notify()
    {
        lock (_lock)
        {
            _wake.TrySetResult();
            _wake = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        Changed?.Invoke();
    }
}
