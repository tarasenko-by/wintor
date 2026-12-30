using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Windows.System;
using Wintor.App.Icons;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core;
using Wintor.Core.Feeds;

namespace Wintor.App.Views;

/// <summary>Feeds: sites' lists of new torrents, what is in them, and what to download from them by itself.</summary>
public sealed partial class FeedsPage : Page, ISearchablePage
{
    /// <summary>Below this the feeds stand above their items instead of beside them.</summary>
    private const double SideBySideWidth = 640;

    private readonly AppSettings _settings = App.Services.GetRequiredService<AppSettings>();
    private bool _isAsking;

    public FeedsPage()
    {
        InitializeComponent();
        ShowTab();
    }

    public FeedsViewModel ViewModel { get; } = App.Services.GetRequiredService<FeedsViewModel>();

    public string SearchPlaceholder => Strings.Get("Search_Feeds");

    public static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleUnless(bool value) => VisibleIf(!value);

    public static Visibility VisibleIfText(string? text) => VisibleIf(HasText(text));

    public static Visibility VisibleIfEmpty(bool isLoaded, bool hasFeeds) => VisibleIf(isLoaded && !hasFeeds);

    public static bool HasText(string? text) => !string.IsNullOrEmpty(text);

    public void ApplySearch(string text) => ViewModel.Search = text.Trim();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.RuleToggled += OnRuleToggled;
        await ViewModel.OpenAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.RuleToggled -= OnRuleToggled;
        ViewModel.Close();
    }

    private bool IsOnRules => ReferenceEquals(Tabs.SelectedItem, RulesTab);

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => ShowTab();

    private void ShowTab()
    {
        if (AddButtonText is null)
        {
            return; // still loading
        }

        FeedsPanel.Visibility = VisibleUnless(IsOnRules);
        RulesView.Visibility = VisibleIf(IsOnRules);
        CheckAllButton.Visibility = VisibleUnless(IsOnRules);
        AddButtonText.Text = Strings.Get(IsOnRules ? "Feeds_NewRule" : "Feeds_Add");
        AutomationProperties.SetName(AddButton, AddButtonText.Text);
        ToolTipService.SetToolTip(AddButton, AddButtonText.Visibility == Visibility.Visible ? null : AddButtonText.Text);
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool isWide = e.NewSize.Width >= SideBySideWidth;
        ListColumn.Width = isWide ? new GridLength(260) : new GridLength(1, GridUnitType.Star);
        ItemsColumn.Width = isWide ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        ListRow.Height = isWide ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        ItemsRow.Height = isWide ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        FeedList.MaxHeight = isWide ? double.PositiveInfinity : 132;
        Grid.SetRow(ItemsCard, isWide ? 0 : 1);
        Grid.SetColumn(ItemsCard, isWide ? 1 : 0);
        FeedsView.ColumnSpacing = isWide ? 12 : 0;
        FeedsView.RowSpacing = isWide ? 0 : 12;
        AddButtonText.Visibility = VisibleIf(e.NewSize.Width >= 480);
        ShowTab();
    }

    // ---- Feeds ----

    private async void Add_Click(object sender, RoutedEventArgs e)
    {
        if (IsOnRules)
        {
            await EditRuleAsync(new FeedRule { FeedIds = ViewModel.SelectedFeed is { } feed ? [feed.Id] : [] }, isNew: true);
            return;
        }

        await AskAsync(async () =>
        {
            FeedDialog dialog = Dialogs.Prepare(new FeedDialog(ViewModel, null), XamlRoot);
            await dialog.ShowQueuedAsync();
            if (dialog is { Address: { } address, Found: { } content })
            {
                await ViewModel.SubscribeAsync(address, content);
            }
        });
    }

    private async void CheckAll_Click(object sender, RoutedEventArgs e) => await ViewModel.CheckAllAsync();

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedFeed is { } feed)
        {
            await ViewModel.CheckAsync(feed);
        }
    }

    /// <summary>In a narrow window the list shows two or three feeds: a new one must not be chosen out of sight.</summary>
    private void FeedList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (FeedList.SelectedItem is { } feed)
        {
            FeedList.ScrollIntoView(feed);
        }
    }

    private void FeedMore_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedFeed is { } feed)
        {
            FeedMenu(feed).ShowAt(FeedMoreButton);
        }
    }

    private void FeedList_ContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
        ShowMenu<FeedRow>(FeedList, args, FeedMenu);

    private MenuFlyout FeedMenu(FeedRow feed)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Feeds_CheckNow", HugeIconKind.Refresh01, () => ViewModel.CheckAsync(feed)));
        menu.Items.Add(Item("Feeds_Edit", HugeIconKind.PencilEdit02, () => EditFeedAsync(feed)));
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Feeds_Remove", HugeIconKind.Delete02, () => RemoveFeedAsync(feed)));
        return menu;
    }

    private Task EditFeedAsync(FeedRow feed) => AskAsync(async () =>
    {
        FeedDialog dialog = Dialogs.Prepare(new FeedDialog(ViewModel, feed.Feed), XamlRoot);
        await dialog.ShowQueuedAsync();
        if (dialog.Address is { } address)
        {
            await ViewModel.UpdateAsync(feed.Feed with { Address = address, Name = dialog.FeedName, Interval = dialog.Interval });
        }
    });

    private Task RemoveFeedAsync(FeedRow feed) => AskAsync(async () =>
    {
        if (await ConfirmRemovalAsync("Feeds_RemoveTitle", Strings.Format("Feeds_RemoveText", feed.Name), "FeedRemoveDialog"))
        {
            await ViewModel.UnsubscribeAsync(feed);
        }
    });

    // ---- Items ----

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is FeedItemRow item)
        {
            await ViewModel.DownloadAsync(item);
        }
    }

    private void ItemMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FeedItemRow item } button)
        {
            ItemMenu(item).ShowAt(button);
        }
    }

    private void ItemList_ContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
        ShowMenu<FeedItemRow>(ItemList, args, ItemMenu);

    private MenuFlyout ItemMenu(FeedItemRow item)
    {
        var menu = new MenuFlyout();
        if (item.Item.CanDownload)
        {
            string text = item.State == FeedItemState.Added ? "Feeds_DownloadAgain" : "Feeds_Download";
            menu.Items.Add(Item(text, HugeIconKind.Download01, () => ViewModel.DownloadAsync(item)));
        }

        menu.Items.Add(Item("Feeds_Similar", HugeIconKind.MagicWand01, () => EditRuleAsync(
            new FeedRule { FeedIds = [item.FeedId], Contains = FeedRuleSuggestion.GetWords(item.Title) }, isNew: true)));

        // The address is the feed's, not the user's: nothing but a web page may be opened.
        if (FeedAddress.IsWeb(item.Item.Page))
        {
            menu.Items.Add(Item("Feeds_OpenPage", HugeIconKind.LinkSquare02, async () => await Launcher.LaunchUriAsync(item.Item.Page)));
        }

        return menu;
    }

    // ---- Rules ----

    private void RuleMore_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: FeedRuleRow rule } button)
        {
            RuleMenu(rule).ShowAt(button);
        }
    }

    private void RuleList_ContextRequested(UIElement sender, ContextRequestedEventArgs args) =>
        ShowMenu<FeedRuleRow>(RuleList, args, RuleMenu);

    private MenuFlyout RuleMenu(FeedRuleRow rule)
    {
        var menu = new MenuFlyout();
        menu.Items.Add(Item("Feeds_Edit", HugeIconKind.PencilEdit02, () => EditRuleAsync(rule.Rule, isNew: false)));
        int index = ViewModel.Rules.IndexOf(rule);
        if (ViewModel is { HasSeveralRules: true, Search: "" })
        {
            MenuFlyoutItem up = Item("Feeds_MoveUp", HugeIconKind.ArrowUp01, () => ViewModel.MoveRuleAsync(rule, -1));
            up.IsEnabled = index > 0;
            menu.Items.Add(up);
            MenuFlyoutItem down = Item("Feeds_MoveDown", HugeIconKind.ArrowDown01, () => ViewModel.MoveRuleAsync(rule, 1));
            down.IsEnabled = index < ViewModel.Rules.Count - 1;
            menu.Items.Add(down);
        }

        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(Item("Feeds_Remove", HugeIconKind.Delete02, () => RemoveRuleAsync(rule)));
        return menu;
    }

    private Task EditRuleAsync(FeedRule rule, bool isNew) => AskAsync(async () =>
    {
        FeedRuleDialog dialog = Dialogs.Prepare(new FeedRuleDialog(ViewModel, rule, isNew, _settings), XamlRoot);
        if (await dialog.ShowQueuedAsync() != ContentDialogResult.Primary)
        {
            return;
        }

        FeedRule edited = dialog.Rule;

        // Another folder or label is no reason to ask about the old items again.
        bool looksForTheSame = !isNew && rule == edited with
        {
            Name = rule.Name, SaveDirectory = rule.SaveDirectory, Label = rule.Label, AddPaused = rule.AddPaused, FeedIds = rule.FeedIds,
        } && rule.FeedIds.SequenceEqual(edited.FeedIds);
        await SaveRuleAsync(edited, ask: edited.IsEnabled && !looksForTheSame);
        if (isNew)
        {
            Tabs.SelectedItem = RulesTab;
        }
    });

    private async void OnRuleToggled(FeedRuleRow row, bool isOn)
    {
        await AskAsync(() => SaveRuleAsync(row.Rule with { IsEnabled = isOn }, ask: isOn));
        row.ResetSwitch(); // the rule by now, whatever the answer was
    }

    /// <summary>What matches already is never downloaded without asking: the first rule could bring hundreds of torrents.</summary>
    private async Task SaveRuleAsync(FeedRule rule, bool ask)
    {
        bool downloadMatches = false;
        if (ask)
        {
            List<string> matches = [.. (await ViewModel.PreviewAsync(rule)).Where(e => e.Match == FeedMatch.Matches).Select(e => e.Item.Title)];
            if (matches.Count > 0)
            {
                var content = new StackPanel { Spacing = 12 };
                content.Children.Add(new TextBlock { Text = Strings.Format("Feeds_AskText", matches.Count), TextWrapping = TextWrapping.Wrap });
                foreach (string title in matches.Take(5))
                {
                    content.Children.Add(new TextBlock
                    {
                        Text = title,
                        Style = (Style)Application.Current.Resources["SecondaryCaptionStyle"],
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        TextWrapping = TextWrapping.NoWrap,
                    });
                }

                ContentDialog dialog = Dialogs.Prepare(new ContentDialog
                {
                    Title = Strings.Get("Feeds_AskTitle"),
                    Content = content,
                    PrimaryButtonText = Strings.Format("Feeds_AskAll", matches.Count),
                    SecondaryButtonText = Strings.Get("Feeds_AskOnlyNew"),
                    CloseButtonText = Strings.Get("Cancel"),
                    DefaultButton = ContentDialogButton.Secondary,
                }, XamlRoot);
                AutomationProperties.SetAutomationId(dialog, "FeedAskDialog");
                ContentDialogResult answer = await dialog.ShowQueuedAsync();
                if (answer == ContentDialogResult.None)
                {
                    return;
                }

                downloadMatches = answer == ContentDialogResult.Primary;
            }
        }

        await ViewModel.SaveRuleAsync(rule, downloadMatches);
    }

    private Task RemoveRuleAsync(FeedRuleRow rule) => AskAsync(async () =>
    {
        if (await ConfirmRemovalAsync("Feeds_RemoveRuleTitle", Strings.Format("Feeds_RemoveRuleText", rule.Name), "FeedRuleRemoveDialog"))
        {
            await ViewModel.RemoveRuleAsync(rule);
        }
    });

    // ---- Shared ----

    /// <summary>One question at a time: a second click while a dialog is on its way must not queue another.</summary>
    private async Task AskAsync(Func<Task> ask)
    {
        if (_isAsking)
        {
            return;
        }

        _isAsking = true;
        try
        {
            await ask();
        }
        finally
        {
            _isAsking = false;
        }
    }

    private async Task<bool> ConfirmRemovalAsync(string title, string text, string id)
    {
        ContentDialog dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get(title),
            Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Get("Feeds_Remove"),
            CloseButtonText = Strings.Get("Cancel"),
        }, XamlRoot);
        dialog.MakeDestructive();
        AutomationProperties.SetAutomationId(dialog, id);
        return await dialog.ShowQueuedAsync() == ContentDialogResult.Primary;
    }

    private static MenuFlyoutItem Item(string text, HugeIconKind icon, Func<Task> action)
    {
        var item = new MenuFlyoutItem { Text = Strings.Get(text), Icon = HugeIcons.Create(icon) };
        AutomationProperties.SetAutomationId(item, text);
        item.Click += async (_, _) => await action();
        return item;
    }

    /// <summary>The row's menu under the pointer, or at the row that has the focus (Shift+F10).</summary>
    private static void ShowMenu<T>(ListView list, ContextRequestedEventArgs args, Func<T, MenuFlyout> create) where T : class
    {
        T? row = (args.OriginalSource as FrameworkElement)?.DataContext as T
            ?? (args.OriginalSource is DependencyObject source ? list.ItemFromContainer(source) as T : null);
        if (row is null || args.OriginalSource is not FrameworkElement target)
        {
            return;
        }

        args.Handled = true;
        MenuFlyout menu = create(row);
        if (args.TryGetPosition(target, out Windows.Foundation.Point position))
        {
            menu.ShowAt(target, position);
        }
        else
        {
            menu.ShowAt(target);
        }
    }
}
