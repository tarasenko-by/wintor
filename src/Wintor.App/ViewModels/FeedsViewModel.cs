using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Wintor.App.Services;
using Wintor.Core;
using Wintor.Core.Feeds;

namespace Wintor.App.ViewModels;

/// <summary>
/// The feeds page: the feeds, the items of the chosen one and the rules. A picture of <see cref="FeedService"/>, taken
/// off the UI thread whenever something changes while the page is open.
/// </summary>
public sealed partial class FeedsViewModel : ObservableObject
{
    private readonly FeedHost _host;
    private readonly FeedService _feeds;
    private bool _isOpen;
    private bool _isRefreshing;
    private int _changes; // since the last picture; from any thread
    private int _allItems;
    private string? _wantedFeed;
    private bool _syncing;

    public FeedsViewModel(FeedHost host)
    {
        _host = host;
        _feeds = host.Feeds;
        _feeds.Changed += OnFeedsChanged;
    }

    public ObservableCollection<FeedRow> Feeds { get; } = [];

    public ObservableCollection<FeedItemRow> Items { get; } = [];

    public ObservableCollection<FeedRuleRow> Rules { get; } = [];

    /// <summary>The user moved a rule's switch: (rule, on). The page asks what has to be asked.</summary>
    public event Action<FeedRuleRow, bool>? RuleToggled;

    [ObservableProperty]
    public partial FeedRow? SelectedFeed { get; set; }

    [ObservableProperty]
    public partial bool IsLoaded { get; set; }

    [ObservableProperty]
    public partial bool HasFeeds { get; set; }

    [ObservableProperty]
    public partial bool HasRules { get; set; }

    [ObservableProperty]
    public partial bool HasSeveralRules { get; set; }

    [ObservableProperty]
    public partial bool IsNothingFound { get; set; }

    /// <summary>In place of the items: being checked, or there are none.</summary>
    [ObservableProperty]
    public partial string NoItemsText { get; set; } = "";

    /// <summary>The saved feeds could not be read, or a change could not be saved.</summary>
    [ObservableProperty]
    public partial string Problem { get; set; } = "";

    public string Search
    {
        get;
        set
        {
            if (field != value)
            {
                field = value;
                Refresh();
            }
        }
    } = "";

    /// <summary>The page is on screen.</summary>
    public async Task OpenAsync()
    {
        _isOpen = true;
        FeedLoadResult loaded = await _host.Loading;
        if (loaded != FeedLoadResult.Ok && !IsLoaded)
        {
            Problem = Strings.Get("Feeds_Load" + loaded);
        }

        IsLoaded = true;
        Refresh();
    }

    public void Close() => _isOpen = false;

    // ---- What the user does ----

    /// <exception cref="FeedException">The address does not work.</exception>
    public Task<FeedContent> FetchAsync(Uri address, CancellationToken cancellationToken) =>
        Task.Run(() => _feeds.FetchAsync(address, cancellationToken), cancellationToken);

    /// <summary>Adds a feed and shows it.</summary>
    public Task SubscribeAsync(Uri address, FeedContent content) => ChangeAsync(() =>
    {
        string id = _feeds.Subscribe(address, content: content).Id;
        _wantedFeed = id;
    });

    public Task UpdateAsync(FeedSubscription feed) => ChangeAsync(() => _feeds.Update(feed));

    public Task UnsubscribeAsync(FeedRow feed) => ChangeAsync(() => _feeds.Unsubscribe(feed.Id));

    public Task CheckAsync(FeedRow feed) => _host.RunAsync(token => _feeds.CheckNowAsync(feed.Id, token));

    public Task CheckAllAsync() => _host.RunAsync(token => Task.WhenAll(_feeds.Feeds.Select(f => _feeds.CheckNowAsync(f.Id, token))));

    public Task DownloadAsync(FeedItemRow item) => _host.RunAsync(token => _feeds.DownloadAsync(item.FeedId, item.Item, cancellationToken: token));

    /// <summary>What a rule, saved or not, makes of the items there are now.</summary>
    public Task<IReadOnlyList<FeedPreviewEntry>> PreviewAsync(FeedRule rule) => Task.Run(() => _feeds.Preview(rule));

    /// <param name="downloadMatches">Also what matches already; the user has been asked.</param>
    public async Task SaveRuleAsync(FeedRule rule, bool downloadMatches)
    {
        if (await ChangeAsync(() => _feeds.SaveRule(rule)) && downloadMatches)
        {
            await _host.RunAsync(token => _feeds.DownloadMatchesAsync(rule.Id, token));
        }
    }

    public Task RemoveRuleAsync(FeedRuleRow rule) => ChangeAsync(() => _feeds.RemoveRule(rule.Id));

    /// <param name="offset">-1 up, 1 down.</param>
    public Task MoveRuleAsync(FeedRuleRow rule, int offset) =>
        ChangeAsync(() => _feeds.MoveRule(rule.Id, _feeds.Rules.ToList().FindIndex(r => r.Id == rule.Id) + offset));

    // Off the UI thread: every change is written through to the disk.
    private async Task<bool> ChangeAsync(Action change)
    {
        bool saved = await _host.RunAsync(_ =>
        {
            change();
            return Task.CompletedTask;
        });
        Problem = saved ? "" : Strings.Get("Feeds_SaveFailed");
        Refresh();
        return saved;
    }

    // ---- The picture ----

    partial void OnSelectedFeedChanged(FeedRow? value)
    {
        if (!_syncing)
        {
            Refresh();
        }
    }

    private void OnFeedsChanged()
    {
        if (Interlocked.Increment(ref _changes) == 1)
        {
            UiThread.Post("feeds", Refresh);
        }
    }

    /// <summary>One at a time; what changes meanwhile is in the next one.</summary>
    private async void Refresh()
    {
        Interlocked.Increment(ref _changes);
        if (!_isOpen || !IsLoaded)
        {
            Interlocked.Exchange(ref _changes, 0); // opening the page looks anew
            return;
        }

        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            while (Interlocked.Exchange(ref _changes, 0) > 0 && _isOpen && !UiThread.IsClosing)
            {
                string? selected = _wantedFeed ?? SelectedFeed?.Id;
                Picture picture = await Task.Run(() => Take(selected));
                if ((_wantedFeed ?? SelectedFeed?.Id) != selected)
                {
                    Interlocked.Increment(ref _changes); // the user chose another feed meanwhile
                }
                else if (!UiThread.IsClosing)
                {
                    Show(picture);
                }
            }
        }
        catch (Exception e)
        {
            Log.Write("feeds", $"The feeds page was not updated: {e.GetType().Name}");
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private Picture Take(string? selected)
    {
        var feeds = new List<(FeedSubscription, FeedStatus)>();
        foreach (FeedSubscription feed in _feeds.Feeds)
        {
            if (_feeds.GetStatus(feed.Id) is { } status)
            {
                feeds.Add((feed, status));
            }
        }

        string? shown = feeds.Exists(f => f.Item1.Id == selected) ? selected : feeds.Select(f => f.Item1.Id).FirstOrDefault();
        return new Picture(feeds, _feeds.Rules, shown, shown is null ? [] : _feeds.GetItems(shown));
    }

    private void Show(Picture picture)
    {
        _syncing = true;
        try
        {
            FeedRow? before = SelectedFeed;
            Sync(Feeds, picture.Feeds, f => f.Feed.Id, r => r.Id, id => new FeedRow(id), (row, f) => row.Update(f.Feed, f.Status));
            SelectedFeed = Feeds.FirstOrDefault(f => f.Id == picture.Shown);
            if (_wantedFeed == picture.Shown)
            {
                _wantedFeed = null;
            }

            FeedSubscription[] feeds = [.. picture.Feeds.Select(f => f.Feed)];
            List<FeedRule> rules = [.. picture.Rules.Where(r => TorrentQuery.MatchesSearch(FeedTexts.NameOf(r), Search))];
            Sync(Rules, rules, r => r.Id, r => r.Id, id => new FeedRuleRow(id, (row, on) => RuleToggled?.Invoke(row, on)), (row, r) => row.Update(r, feeds));

            // Another feed: its items are others, even where the site gives them the same keys.
            if (before != SelectedFeed)
            {
                Items.Clear();
            }

            _allItems = picture.Items.Count;
            List<FeedEntry> items = [.. picture.Items.Where(e => TorrentQuery.MatchesSearch(e.Item.Title, Search)).DistinctBy(e => e.Item.Keys[0])];
            Sync(Items, items, e => e.Item.Keys[0], r => r.Key, key => new FeedItemRow(key), (row, e) => row.Update(picture.Shown!, e));
        }
        finally
        {
            _syncing = false;
        }

        HasFeeds = Feeds.Count > 0;
        HasRules = picture.Rules.Count > 0;
        HasSeveralRules = picture.Rules.Count > 1;
        IsNothingFound = _allItems > 0 && Items.Count == 0;
        NoItemsText = _allItems > 0 || SelectedFeed is null ? ""
            : SelectedFeed.IsChecking ? Strings.Get("Feeds_Checking")
            : SelectedFeed.HasProblem || SelectedFeed.IsWaitingForNetwork ? ""
            : Strings.Get("Feeds_NoItems");
    }

    /// <summary>
    /// Makes the rows match the models with as few changes as possible, so that the list keeps its place and selection.
    /// </summary>
    private static void Sync<TRow, TModel>(
        ObservableCollection<TRow> rows, IReadOnlyList<TModel> models, Func<TModel, string> keyOf, Func<TRow, string> keyOfRow,
        Func<string, TRow> create, Action<TRow, TModel> update)
    {
        HashSet<string> keys = [.. models.Select(keyOf)];
        for (int i = rows.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(keyOfRow(rows[i])))
            {
                rows.RemoveAt(i);
            }
        }

        Dictionary<string, TRow> known = rows.ToDictionary(keyOfRow);
        for (int i = 0; i < models.Count; i++)
        {
            string key = keyOf(models[i]);
            if (!known.TryGetValue(key, out TRow? row))
            {
                row = create(key);
                update(row, models[i]);
                rows.Insert(i, row);
                continue;
            }

            update(row, models[i]);
            if (!ReferenceEquals(rows[i], row))
            {
                rows.Move(rows.IndexOf(row), i);
            }
        }
    }

    private sealed record Picture(
        IReadOnlyList<(FeedSubscription Feed, FeedStatus Status)> Feeds, IReadOnlyList<FeedRule> Rules, string? Shown, IReadOnlyList<FeedEntry> Items);
}
