using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core;

namespace Wintor.App.Views;

/// <summary>The pane under the torrent table: details of the selected torrent, so nobody has to drill in.</summary>
public sealed partial class TorrentDetailsPane : UserControl
{
    private readonly MenuFlyout _fileMenu = new();

    public TorrentDetailsPane()
    {
        InitializeComponent();
        _fileMenu.Opening += FileMenu_Opening;
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(TorrentDetailsViewModel.HasTorrent))
            {
                UpdateViews();
            }
        };
    }

    public TorrentDetailsViewModel ViewModel { get; } = App.Services.GetRequiredService<TorrentDetailsViewModel>();

    private async void PlayFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index } && ViewModel.Id is { } id
            && await Torrents.PlayAsync(id, index) is { } link)
        {
            await NoPlayerDialog.ShowAsync(XamlRoot, link);
        }
    }

    private void FilesList_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        ViewModel.SelectedFiles = FilesList.SelectedItems.OfType<FileItemViewModel>().ToList();

    private void FilesList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        args.ItemContainer.ContextFlyout ??= _fileMenu;

    /// <summary>The priorities, one menu for every row, with a dot on the one all the chosen files have.</summary>
    private void FileMenu_Opening(object? sender, object e)
    {
        _fileMenu.Items.Clear();
        if (_fileMenu.Target is not ListViewItem container || FilesList.ItemFromContainer(container) is not FileItemViewModel file)
        {
            return;
        }

        IReadOnlyList<FileItemViewModel> targets = ViewModel.TargetsOf(file);
        foreach (FilePriority priority in new[] { FilePriority.High, FilePriority.Normal, FilePriority.Low, FilePriority.Skip })
        {
            var entry = new RadioMenuFlyoutItem
            {
                Text = Strings.Get($"Priority{priority}/Content"),
                GroupName = "FilePriority",
                IsChecked = targets.All(f => f.PriorityIndex == (int)priority),
            };
            AutomationProperties.SetAutomationId(entry, "FileMenu_" + priority);
            entry.Click += (_, _) => _ = ViewModel.SetPriorityAsync(targets, priority);
            _fileMenu.Items.Add(entry);
        }
    }

    private async void AddTrackers_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Id is not { } id)
        {
            return;
        }

        var input = new TextBox
        {
            Header = Strings.Get("TrackersDialog_Header"),
            AcceptsReturn = true,
            IsSpellCheckEnabled = false,
            MinHeight = 120,
            MaxHeight = 200,
        };
        AutomationProperties.SetAutomationId(input, "TrackersInput");
        var problem = new InfoBar { IsClosable = false, Severity = InfoBarSeverity.Error, Visibility = Visibility.Collapsed };
        AutomationProperties.SetAutomationId(problem, "TrackersProblem");
        AutomationProperties.SetLiveSetting(problem, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
        ContentDialog dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get("TrackersDialog_Title"),
            Content = new StackPanel { MinWidth = 400, Spacing = 12, Children = { input, problem } },
            PrimaryButtonText = Strings.Get("TrackersDialog_Add"),
            CloseButtonText = Strings.Get("Cancel"),
            IsPrimaryButtonEnabled = false,
        }, XamlRoot);
        List<string> urls = [];
        input.TextChanged += (_, _) =>
        {
            dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
            problem.IsOpen = false;
            problem.Visibility = Visibility.Collapsed;
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            urls = [.. TrackerList.Parse(input.Text, out string? bad).SelectMany(tier => tier)];
            if (bad is not null)
            {
                args.Cancel = true;
                problem.Message = Strings.Format("CreateDialog_BadTracker", bad);
                problem.Visibility = Visibility.Visible;
                problem.IsOpen = true;
                input.Focus(FocusState.Programmatic);
            }
        };
        if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
        {
            await Torrents.AddTrackersAsync(id, urls);
        }
    }

    // Asked first: an address with a personal key is hard to get back.
    private async void RemoveTracker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || ViewModel.Id is not { } id)
        {
            return;
        }

        ContentDialog dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get("RemoveTrackerDialog_Title"),
            Content = new TextBlock { Text = url, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            PrimaryButtonText = Strings.Get("RemoveDialog_Remove"),
            CloseButtonText = Strings.Get("Cancel"),
        }, XamlRoot);
        dialog.MakeDestructive();
        if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
        {
            await Torrents.RemoveTrackerAsync(id, url);
        }
    }

    private async void AskTrackers_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Id is { } id)
        {
            ViewModel.NoteTrackersAsked();
            await Torrents.AskTrackersAsync(id);
        }
    }

    // Through the table's view model, so a failure shows in the page's error bar like any other action.
    private static TorrentsViewModel Torrents => App.Services.GetRequiredService<TorrentsViewModel>();

    private void Tabs_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args) => UpdateViews();

    /// <summary>Shows the chosen tab's view, or none while nothing is selected.</summary>
    private void UpdateViews()
    {
        string tab = Tabs.SelectedItem?.Tag as string ?? "General";
        GeneralView.Visibility = Show(tab == "General");
        FilesView.Visibility = Show(tab == "Files");
        PeersView.Visibility = Show(tab == "Peers");
        TrackersView.Visibility = Show(tab == "Trackers");
        SpeedView.Visibility = Show(tab == "Speed");

        Visibility Show(bool visible) => visible && ViewModel.HasTorrent ? Visibility.Visible : Visibility.Collapsed;
    }
}
