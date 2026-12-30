using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core.Feeds;

namespace Wintor.App.Views;

/// <summary>An item the feeds have now, and what the rule being written would do with it.</summary>
public sealed class FeedPreviewRow(FeedPreviewEntry entry)
{
    public string Title { get; } = entry.Item.Title;

    public bool Matches { get; } = entry.Match == FeedMatch.Matches;

    /// <summary>Why not; nothing for a match.</summary>
    public string Reason { get; } = entry.Match == FeedMatch.Matches ? "" : Strings.Get("FeedMatch_" + entry.Match);

    public double Opacity => Matches ? 1 : 0.6;

    public string FullText => Matches ? $"{Title}, {Strings.Get("FeedMatch_Matches")}" : $"{Title}, {Reason}";
}

/// <summary>
/// What to download from the feeds by itself. While it is being written, the list in the middle shows which of the items
/// there are now it would take; what few people need is under "More options".
/// </summary>
public sealed partial class FeedRuleDialog : ContentDialog
{
    private const double GiB = 1024 * 1024 * 1024;
    private const int MaxPreviewRows = 200;

    private readonly FeedsViewModel _feeds;
    private readonly AppSettings _settings;
    private readonly FeedRule _rule;
    private readonly List<string> _feedIds = []; // after "All feeds"
    private readonly UiTimer _previewTimer;
    private string? _folder;
    private int _previews;
    private bool _isReady;

    public FeedRuleDialog(FeedsViewModel feeds, FeedRule rule, bool isNew, AppSettings settings)
    {
        InitializeComponent();
        _feeds = feeds;
        _settings = settings;
        _rule = rule;
        Title = Strings.Get(isNew ? "FeedRule_NewTitle" : "FeedRule_EditTitle");
        PrimaryButtonText = Strings.Get(isNew ? "FeedRule_Create" : "FeedDialog_Save");
        CloseButtonText = Strings.Get("Cancel");

        ContainsBox.Text = rule.Contains;
        ExcludesBox.Text = rule.Excludes;
        FeedBox.Items.Add(Strings.Get("Feeds_AllFeeds"));
        foreach (FeedRow feed in feeds.Feeds)
        {
            _feedIds.Add(feed.Id);
            FeedBox.Items.Add(feed.Name);
        }

        FeedBox.SelectedIndex = rule.AllFeeds ? 0 : _feedIds.FindIndex(rule.FeedIds.Contains) is >= 0 and int index ? index + 1 : -1;
        _folder = rule.SaveDirectory;
        ShowFolder();
        foreach (string label in settings.Labels)
        {
            LabelBox.Items.Add(label);
        }

        if (rule.Label is { Length: > 0 } old)
        {
            if (!LabelBox.Items.Contains(old))
            {
                LabelBox.Items.Add(old); // deleted since; it comes back with the next torrent
            }

            LabelBox.SelectedItem = old;
        }

        PausedBox.IsChecked = rule.AddPaused;
        NameBox.Text = rule.Name;
        MinSizeBox.Value = rule.MinSize is { } min ? Math.Round(min / GiB, 3) : double.NaN;
        MaxSizeBox.Value = rule.MaxSize is { } max ? Math.Round(max / GiB, 3) : double.NaN;
        EpisodeBox.IsChecked = rule.OncePerEpisode;
        ProperBox.IsChecked = rule.ReplaceWithProper;
        RegexBox.IsChecked = rule.UseRegex;

        // A little after the last key: a feed may have a thousand items.
        _previewTimer = new UiTimer("feeds", TimeSpan.FromMilliseconds(250), ShowPreview);
        _isReady = true;
        Update();
        Loaded += (_, _) => ContainsBox.Focus(FocusState.Programmatic);
    }

    /// <summary>The rule as it stands in the dialog.</summary>
    public FeedRule Rule => _rule with
    {
        Name = NameBox.Text.Trim(),
        Contains = ContainsBox.Text.Trim(),
        Excludes = ExcludesBox.Text.Trim(),
        UseRegex = RegexBox.IsChecked == true,
        MinSize = ToBytes(MinSizeBox.Value, _rule.MinSize),
        MaxSize = ToBytes(MaxSizeBox.Value, _rule.MaxSize),
        AllFeeds = FeedBox.SelectedIndex == 0,
        FeedIds = FeedBox.SelectedIndex > 0 ? [_feedIds[FeedBox.SelectedIndex - 1]] : [],
        SaveDirectory = _folder,
        Label = LabelBox.Text?.Trim() is { Length: > 0 } label ? label : null,
        AddPaused = PausedBox.IsChecked == true,
        OncePerEpisode = EpisodeBox.IsChecked == true,
        ReplaceWithProper = EpisodeBox.IsChecked == true && ProperBox.IsChecked == true,
    };

    // An untouched box keeps the exact number, not the rounded one it shows.
    private static long? ToBytes(double value, long? old) =>
        double.IsNaN(value) || value <= 0 ? null
        : old is { } bytes && Math.Round(bytes / GiB, 3) == value ? bytes
        : (long)(value * GiB);

    private void Text_Changed(object sender, TextChangedEventArgs e) => Update();

    private void Feed_Changed(object sender, SelectionChangedEventArgs e) => Update();

    private void Size_Changed(NumberBox sender, NumberBoxValueChangedEventArgs args) => Update();

    private void Option_Click(object sender, RoutedEventArgs e) => Update();

    private void Update()
    {
        if (!_isReady)
        {
            return;
        }

        bool isValid = RegexBox.IsChecked != true
            || (FeedRuleMatcher.IsValidPattern(ContainsBox.Text) && FeedRuleMatcher.IsValidPattern(ExcludesBox.Text));
        PatternError.Visibility = isValid ? Visibility.Collapsed : Visibility.Visible;
        ProperBox.IsEnabled = EpisodeBox.IsChecked == true;
        IsPrimaryButtonEnabled = isValid && FeedBox.SelectedIndex >= 0;
        _previewTimer.Stop();
        _previewTimer.Start();
    }

    private async void ShowPreview()
    {
        _previewTimer.Stop();
        int number = ++_previews;
        IReadOnlyList<FeedPreviewEntry> entries;
        try
        {
            entries = await _feeds.PreviewAsync(Rule);
        }
        catch (Exception e)
        {
            Log.Write("feeds", $"No preview of a rule: {e.GetType().Name}");
            return;
        }

        if (number != _previews)
        {
            return; // the user typed on
        }

        int matches = entries.Count(e => e.Match == FeedMatch.Matches);
        PreviewSummary.Text = FeedBox.SelectedIndex < 0 ? Strings.Get("FeedRule_ChooseFeed")
            : entries.Count == 0 ? Strings.Get("FeedRule_PreviewNoItems")
            : matches == 0 ? Strings.Get("FeedRule_PreviewNone")
            : Strings.Format("FeedRule_Preview", matches, entries.Count);
        // Then the near misses: what has the words but is left out for another reason.
        PreviewList.ItemsSource = entries.OrderBy(e => e.Match switch { FeedMatch.Matches => 0, FeedMatch.MissingWord => 2, _ => 1 }).Take(MaxPreviewRows).Select(e => new FeedPreviewRow(e)).ToList();
        PreviewList.Visibility = entries.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await Shell.PickFolderAsync() is { } picked)
        {
            _folder = picked;
            ShowFolder();
        }
    }

    private void DefaultFolder_Click(object sender, RoutedEventArgs e)
    {
        _folder = null;
        ShowFolder();
    }

    private void ShowFolder()
    {
        FolderText.Text = _folder ?? _settings.DownloadDirectory;
        ToolTipService.SetToolTip(FolderText, FolderText.Text);
        DefaultFolderButton.Visibility = _folder is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args) => _previewTimer.Dispose();
}
