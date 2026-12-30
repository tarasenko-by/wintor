using CommunityToolkit.Mvvm.ComponentModel;
using Wintor.App.Icons;
using Wintor.App.Services;
using Wintor.Core;
using Wintor.Core.Feeds;

namespace Wintor.App.ViewModels;

/// <summary>What the feeds say about themselves, in the user's words. Never an address: it may hold a personal key.</summary>
public static class FeedTexts
{
    public static string Describe(FeedFailure failure) => failure == FeedFailure.None ? "" : Strings.Get("FeedProblem_" + failure);

    /// <summary>"14:02" today, with the date on other days.</summary>
    public static string Time(DateTimeOffset time)
    {
        DateTime local = time.LocalDateTime;
        return local.Date == DateTime.Now.Date ? local.ToString("t") : local.ToString("g");
    }

    /// <summary>A rule's own name, or what it looks for.</summary>
    public static string NameOf(FeedRule rule) =>
        rule.Name.Length > 0 ? rule.Name
        : string.IsNullOrWhiteSpace(rule.Contains) ? Strings.Get("Feeds_RuleAnything")
        : rule.Contains.Trim();
}

/// <summary>A feed in the list on the left.</summary>
public sealed partial class FeedRow(string id) : ObservableObject
{
    public string Id { get; } = id;

    public FeedSubscription Feed { get; private set; } = null!;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    public partial bool HasProblem { get; set; }

    [ObservableProperty]
    public partial bool IsChecking { get; set; }

    /// <summary>No network is not the feed's fault, so it is not shown as an error.</summary>
    [ObservableProperty]
    public partial bool IsWaitingForNetwork { get; set; }

    [ObservableProperty]
    public partial string ProblemText { get; set; } = "";

    /// <summary>For screen readers: all the row says.</summary>
    [ObservableProperty]
    public partial string FullText { get; set; } = "";

    public void Update(FeedSubscription feed, FeedStatus status)
    {
        Feed = feed;
        Name = feed.Name;
        IsChecking = status.IsChecking;
        IsWaitingForNetwork = status.Failure == FeedFailure.NetworkClosed;
        HasProblem = status.Failure != FeedFailure.None && !IsWaitingForNetwork;
        ProblemText = IsWaitingForNetwork ? FeedTexts.Describe(status.Failure)
            : HasProblem ? $"{FeedTexts.Describe(status.Failure)} {Strings.Format("Feeds_NextTry", FeedTexts.Time(status.NextCheck))}"
            : "";
        StatusText = status.IsChecking ? Strings.Get("Feeds_Checking")
            : IsWaitingForNetwork ? Strings.Get("Feeds_Waiting")
            : HasProblem ? Strings.Get("Feeds_NotChecked")
            : status.LastSuccess is { } time ? Strings.Format("Feeds_CheckedAt", FeedTexts.Time(time))
            : Strings.Get("Feeds_NotYetChecked");
        FullText = $"{Name}, {StatusText}";
    }

    public override string ToString() => FullText;
}

/// <summary>Something a feed offers, and what became of it.</summary>
public sealed partial class FeedItemRow(string key) : ObservableObject
{
    public string Key { get; } = key;

    public string FeedId { get; private set; } = "";

    public FeedItem Item { get; private set; } = null!;

    public FeedItemState State { get; private set; }

    [ObservableProperty]
    public partial string Title { get; set; } = "";

    [ObservableProperty]
    public partial string Details { get; set; } = "";

    [ObservableProperty]
    public partial string StateText { get; set; } = "";

    [ObservableProperty]
    public partial HugeIconKind StateIcon { get; set; }

    [ObservableProperty]
    public partial bool HasState { get; set; }

    [ObservableProperty]
    public partial bool IsFailed { get; set; }

    /// <summary>The button next to it: not for what is added already (that is in the row's menu) or has no torrent.</summary>
    [ObservableProperty]
    public partial bool OffersDownload { get; set; }

    /// <summary>The buttons' names for screen readers.</summary>
    [ObservableProperty]
    public partial string DownloadName { get; set; } = "";

    [ObservableProperty]
    public partial string MoreName { get; set; } = "";

    /// <summary>For screen readers: all the row says.</summary>
    [ObservableProperty]
    public partial string FullText { get; set; } = "";

    public void Update(string feedId, FeedEntry entry)
    {
        FeedId = feedId;
        Item = entry.Item;
        State = entry.State;
        Title = entry.Item.Title;
        string reason = entry.State is FeedItemState.Waiting or FeedItemState.Failed ? FeedTexts.Describe(entry.Failure)
            : !entry.Item.CanDownload ? Strings.Get("Feeds_NoTorrent")
            : "";
        Details = string.Join(" · ", new[]
        {
            entry.Item.Published is { } date ? date.LocalDateTime.ToString("d") : "",
            entry.Item.Size is { } size ? Formatting.Bytes(size) : "",
            reason,
        }.Where(t => t.Length > 0));
        HasState = entry.State != FeedItemState.None;
        IsFailed = entry.State == FeedItemState.Failed;
        StateText = HasState ? Strings.Get("Feeds_Item" + entry.State) : "";
        StateIcon = entry.State switch
        {
            FeedItemState.Added => HugeIconKind.CheckmarkCircle01,
            FeedItemState.Failed => HugeIconKind.AlertCircle,
            _ => HugeIconKind.Clock01,
        };
        OffersDownload = entry.Item.CanDownload && entry.State is (FeedItemState.None or FeedItemState.Failed);
        DownloadName = Strings.Format("Feeds_DownloadOf", Title);
        MoreName = Strings.Format("Feeds_MoreOf", Title);
        FullText = HasState ? $"{Title}, {StateText}" : Title;
    }

    public override string ToString() => FullText;
}

/// <summary>A rule of the automatic downloads.</summary>
public sealed partial class FeedRuleRow(string id, Action<FeedRuleRow, bool> toggled) : ObservableObject
{
    public string Id { get; } = id;

    public FeedRule Rule { get; private set; } = null!;

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string Summary { get; set; } = "";

    [ObservableProperty]
    public partial string MoreName { get; set; } = "";

    /// <summary>The switch. It moves when the user moves it; whether the rule follows is decided after a question.</summary>
    [ObservableProperty]
    public partial bool IsOn { get; set; }

    /// <summary>For screen readers: all the row says.</summary>
    [ObservableProperty]
    public partial string FullText { get; set; } = "";

    public void Update(FeedRule rule, IReadOnlyList<FeedSubscription> feeds)
    {
        Rule = rule;
        Name = FeedTexts.NameOf(rule);
        MoreName = Strings.Format("Feeds_MoreOf", Name);
        string[] sources = [.. feeds.Where(f => rule.FeedIds.Contains(f.Id)).Select(f => f.Name)];
        Summary = string.Join(" · ", new[]
        {
            rule.AllFeeds ? Strings.Get("Feeds_AllFeeds")
                : sources.Length > 0 ? string.Join(", ", sources)
                : Strings.Get("Feeds_RuleNoFeed"),
            string.IsNullOrWhiteSpace(rule.Excludes) ? "" : Strings.Format("Feeds_RuleWithout", rule.Excludes.Trim()),
            rule.Label ?? "",
            rule.SaveDirectory ?? "",
            rule.AddPaused ? Strings.Get("Feeds_RulePaused") : "",
        }.Where(t => t.Length > 0));
        IsOn = rule.IsEnabled;
        FullText = $"{Name}, {Summary}";
    }

    /// <summary>The user said no after all.</summary>
    public void ResetSwitch() => IsOn = Rule.IsEnabled;

    public override string ToString() => FullText;

    partial void OnIsOnChanged(bool value)
    {
        // Rows are reused while the list scrolls, which writes the same value back.
        if (value != Rule.IsEnabled)
        {
            toggled(this, value);
        }
    }
}
