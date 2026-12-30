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

    // Through the table's view model, so a failure shows in the page's error bar like any other action.
    private async void PlayFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index } && ViewModel.Id is { } id
            && await App.Services.GetRequiredService<TorrentsViewModel>().PlayAsync(id, index) is { } link)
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
