using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Wintor.App.Icons;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core;

namespace Wintor.App.Views;

public sealed partial class TorrentsPage : Page, ISearchablePage
{
    private const double DefaultPaneHeight = 300;
    private const double MinPaneHeight = 140;
    private const double NormalButtonWidth = 68;
    private const double CompactButtonWidth = 48;

    private readonly AppSettings _settings = App.Services.GetRequiredService<AppSettings>();
    private readonly MenuFlyout _itemMenu = new();
    private Density? _density;
    private Density? _commandBarDensity;
    private bool _showingDialog;
    private bool _draggingRows;
    private double _paneHeightAtDragStart;

    public TorrentsPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        _itemMenu.Opening += ItemMenu_Opening;
        Commands.Loaded += (_, _) => ReloadCommandBar();

        // Also when the table, which takes drops of its own rows, marks them handled: a .torrent dropped on it is an add.
        AddHandler(DragOverEvent, new DragEventHandler(Page_DragOver), handledEventsToo: true);
        AddHandler(DropEvent, new DragEventHandler(Page_Drop), handledEventsToo: true);
        ViewModel.AddRequested += () => UiThread.Post("add", () => _ = ShowPendingAddsAsync());
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;

        PaneRow.Height = new GridLength(Math.Max(_settings.DetailsPaneHeight, MinPaneHeight));
        _settings.DetailsPaneHeight = PaneRow.Height.Value;
        Splitter.DragStarted += (_, _) => _paneHeightAtDragStart = PaneRow.ActualHeight;
        Splitter.DragDelta += (_, offset) => SetPaneHeight(_paneHeightAtDragStart - offset);
        Splitter.DragCompleted += (_, _) => SavePaneHeight();
        Splitter.ResetRequested += (_, _) =>
        {
            SetPaneHeight(DefaultPaneHeight);
            SavePaneHeight();
        };

        TableColumns.Current.Attach(_settings);
        BuildHeaders();
        TableColumns.Current.PropertyChanged += (_, e) =>
        {
            UpdateHeaderVisibility();
            if (e.PropertyName == nameof(TableColumns.MinTableWidth))
            {
                SizeTable(TableScroller.ActualWidth);
            }
        };
        ApplyDensity();
        ColumnsButton.Flyout = CreateColumnsMenu();
        HeaderGrid.ContextFlyout = CreateColumnsMenu();
        UpdateHeaders();
    }

    /// <summary>Header cells in table order: column key (as in <see cref="TableColumns"/>) and what it sorts by.</summary>
    private static readonly (string Column, TorrentSort Sort, bool RightAligned)[] HeaderColumns =
    [
        ("Queue", TorrentSort.Queue, true),
        ("Name", TorrentSort.Name, false),
        ("Size", TorrentSort.Size, true),
        ("Progress", TorrentSort.Progress, false),
        ("Status", TorrentSort.Status, false),
        ("Down", TorrentSort.DownloadSpeed, true),
        ("Up", TorrentSort.UploadSpeed, true),
        ("TimeLeft", TorrentSort.TimeLeft, true),
        ("Seeds", TorrentSort.Seeds, true),
        ("Peers", TorrentSort.Peers, true),
    ];

    private readonly Dictionary<TorrentSort, Button> _headerButtons = [];
    private readonly Dictionary<string, FrameworkElement> _headerCells = [];
    private readonly Dictionary<string, Controls.ColumnResizer> _resizers = [];

    public TorrentsViewModel ViewModel { get; } = App.Services.GetRequiredService<TorrentsViewModel>();

    public static bool HasText(string? text) => !string.IsNullOrEmpty(text);

    public static Visibility VisibleUnless(bool hidden) => hidden ? Visibility.Collapsed : Visibility.Visible;

    public string SearchPlaceholder => Strings.Get("Search_Torrents");

    public void ApplySearch(string text) => ViewModel.Search = text.Trim();

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ApplyDensity();
        await ViewModel.InitializeAsync();
        await ShowPendingAddsAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        DragTip.IsOpen = false;
        LimitTip.IsOpen = false;
        FinishDrag([]);
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TorrentsViewModel.Sort) or nameof(TorrentsViewModel.SortDescending))
        {
            UpdateHeaders();
        }
    }

    // --- Density ---

    /// <summary>
    /// Lays the page out for the density chosen in Settings: page margins, command bar and table rows. Text, the columns
    /// and the details pane stay as they are.
    /// </summary>
    private void ApplyDensity()
    {
        if (_density == _settings.Density)
        {
            return;
        }

        _density = _settings.Density;
        bool compact = _density == Density.Compact;
        LayoutRoot.Padding = compact ? new Thickness(12, 4, 12, 12) : new Thickness(24, 12, 24, 16);
        CommandArea.Margin = compact ? new Thickness(-2, 0, 0, 2) : new Thickness(-2, 0, 0, 4);
        TorrentList.ItemContainerStyle = (Style)Resources[compact ? "CompactRowStyle" : "NormalRowStyle"];

        // The buttons' template reads their height from resources: 10 + 20 + 10 px instead of 14 + 20 + 14.
        Commands.Resources["AppBarThemeCompactHeight"] = compact ? 40.0 : 48.0;
        Commands.Resources["AppBarButtonContentViewboxCollapsedMargin"] = compact ? new Thickness(0, 10, 0, 10) : new Thickness(0, 14, 0, 14);
        Commands.MaxHeight = compact ? 40 : double.PositiveInfinity; // it stays 48 on its own, whatever its buttons are
        Commands.Resources["CommandButtonWidth"] = compact ? CompactButtonWidth : NormalButtonWidth;
        ReloadCommandBar();
    }

    /// <summary>
    /// A template that is already on screen looks its resources up again only when the theme changes: flip it there and
    /// back. The "…" button takes its width from the application's resources, so it is set by hand.
    /// </summary>
    private void ReloadCommandBar()
    {
        if (!Commands.IsLoaded)
        {
            return; // Loaded comes back here
        }

        // The first time the template has just been made, with the right numbers.
        if (_commandBarDensity is not null && _commandBarDensity != _density)
        {
            Commands.RequestedTheme = Commands.ActualTheme == ElementTheme.Dark ? ElementTheme.Light : ElementTheme.Dark;
            Commands.RequestedTheme = ElementTheme.Default;
        }

        _commandBarDensity = _density;
        if (FindMoreButton(Commands) is { } more)
        {
            more.Width = _density == Density.Compact ? CompactButtonWidth : NormalButtonWidth;
        }
    }

    private static Button? FindMoreButton(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(parent, i);
            if ((child as Button is { Name: "MoreButton" } found ? found : FindMoreButton(child)) is { } more)
            {
                return more;
            }
        }

        return null;
    }

    // --- Table layout ---

    private void LayoutRoot_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Keep the table usable when the window gets shorter; grow back to the saved height when it gets taller.
        SetPaneHeight(_settings.DetailsPaneHeight, e.NewSize.Height);
    }

    private void SetPaneHeight(double height, double? pageHeight = null)
    {
        double available = pageHeight ?? LayoutRoot.ActualHeight;
        if (available <= 0)
        {
            return; // not laid out yet; SizeChanged comes with the real height
        }

        // Leave the header, the table's column titles and a few rows above the pane.
        double max = Math.Max(MinPaneHeight, available - 280);
        PaneRow.Height = new GridLength(Math.Clamp(height, MinPaneHeight, max));
    }

    private void SavePaneHeight()
    {
        _settings.DetailsPaneHeight = PaneRow.ActualHeight;
        _settings.Save();
    }

    private void TableScroller_SizeChanged(object sender, SizeChangedEventArgs e) => SizeTable(e.NewSize.Width);

    /// <summary>
    /// Fits the columns into the visible width (minus the rows' 12 px padding each side); a window narrower than every
    /// column at its minimum gets a table that wide, which the scroller then scrolls sideways.
    /// </summary>
    private void SizeTable(double viewport)
    {
        if (viewport <= 0)
        {
            return;
        }

        TableColumns.Current.Fit(viewport - 24);
        TableContent.Width = Math.Max(viewport, TableColumns.Current.MinTableWidth);
    }

    /// <summary>One cell per column: a quiet button that sorts, and (except for the name) a width handle.</summary>
    private void BuildHeaders()
    {
        for (int i = 0; i < HeaderColumns.Length; i++)
        {
            var (column, sort, right) = HeaderColumns[i];
            var button = new Button
            {
                Style = (Style)Resources[right ? "ColumnHeaderButtonRightStyle" : "ColumnHeaderButtonStyle"],
                Tag = sort.ToString(),
            };
            AutomationProperties.SetAutomationId(button, "Header" + sort);
            button.Click += Header_Click;
            _headerButtons[sort] = button;

            var cell = new Grid();
            cell.Children.Add(button);

            // The divider on this cell's right edge sits between this column and the next one shown: dragging it
            // trades width between just those two, so it follows the pointer and nothing else moves.
            var resizer = new Controls.ColumnResizer();
            AutomationProperties.SetAutomationId(resizer, "Resize" + column);
            string? neighbour = null;
            double leftStart = 0, rightStart = 0;
            resizer.DragStarted += (_, _) =>
            {
                neighbour = TableColumns.Current.NextShown(column);
                leftStart = TableColumns.Current.CurrentWidth(column);
                rightStart = neighbour is null ? 0 : TableColumns.Current.CurrentWidth(neighbour);
            };
            resizer.DragDelta += (_, offset) =>
            {
                if (neighbour is not null)
                {
                    TableColumns.Current.ResizeBetween(column, neighbour, leftStart, rightStart, offset);
                }
            };
            resizer.DragCompleted += (_, _) => TableColumns.Current.SaveWidths();
            resizer.ResetRequested += (_, _) =>
            {
                TableColumns.Current.ResetWidth(column);
                if (TableColumns.Current.NextShown(column) is { } next)
                {
                    TableColumns.Current.ResetWidth(next);
                }
            };
            cell.Children.Add(resizer);
            _resizers[column] = resizer;

            Grid.SetColumn(cell, i);
            HeaderGrid.Children.Add(cell);
            _headerCells[column] = cell;
        }

        UpdateHeaderVisibility();
    }

    /// <summary>A column at width 0 (turned off or squeezed out) must not leave its handle in the gap.</summary>
    private void UpdateHeaderVisibility()
    {
        foreach (var (column, cell) in _headerCells)
        {
            cell.Visibility = TableColumns.Current.IsShownNow(column) ? Visibility.Visible : Visibility.Collapsed;
        }

        // The last column has nobody to trade width with, so no divider after it.
        foreach (var (column, resizer) in _resizers)
        {
            resizer.Visibility = TableColumns.Current.NextShown(column) is null ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    /// <summary>Which columns show: right-click on the header or the button at its end. Locked ones stay ticked.</summary>
    private MenuFlyout CreateColumnsMenu()
    {
        var menu = new MenuFlyout { Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        menu.Opening += (_, _) =>
        {
            menu.Items.Clear();
            var name = new ToggleMenuFlyoutItem { Text = Strings.Get("Column_Name"), IsChecked = true, IsEnabled = false };
            menu.Items.Add(name);
            foreach (ColumnInfo column in TableColumns.All)
            {
                TorrentSort sort = HeaderColumns.First(h => h.Column == column.Key).Sort;
                var item = new ToggleMenuFlyoutItem
                {
                    Text = Strings.Get("Column_" + sort),
                    IsChecked = TableColumns.Current.IsChosen(column.Key),
                    IsEnabled = !column.Locked,
                };
                AutomationProperties.SetAutomationId(item, "ColumnToggle" + column.Key);
                item.Click += (_, _) => TableColumns.Current.SetChosen(column.Key, item.IsChecked);
                menu.Items.Add(item);
            }

            menu.Items.Add(new MenuFlyoutSeparator());
            var reset = new MenuFlyoutItem { Text = Strings.Get("Columns_Reset") };
            AutomationProperties.SetAutomationId(reset, "ColumnsReset");
            reset.Click += (_, _) => TableColumns.Current.Reset();
            menu.Items.Add(reset);
        };
        return menu;
    }

    /// <summary>Column titles, with an arrow on the column the table is sorted by.</summary>
    private void UpdateHeaders()
    {
        foreach (var (column, header) in _headerButtons)
        {
            string title = Strings.Get("Column_" + column);
            bool active = ViewModel.Sort == column;
            var content = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            content.Children.Add(new TextBlock { Text = title, TextTrimming = TextTrimming.CharacterEllipsis });
            if (active)
            {
                content.Children.Add(HugeIcons.Create(ViewModel.SortDescending ? HugeIconKind.ArrowDown01 : HugeIconKind.ArrowUp01, 12));
            }

            header.Content = content;
            ToolTipService.SetToolTip(header, Strings.Format("Column_SortBy", title));
            AutomationProperties.SetName(header, active
                ? Strings.Format(ViewModel.SortDescending ? "Column_SortedDescending" : "Column_SortedAscending", title)
                : title);
        }
    }

    private void Header_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && Enum.TryParse(tag, out TorrentSort column))
        {
            ViewModel.SortBy(column);
        }
    }

    // --- Adding ---

    private async void AddMagnet_Click(object sender, RoutedEventArgs e)
    {
        string? prefill = null;
        try
        {
            // Most people copy the link right before adding it — prefill from the clipboard.
            DataPackageView clipboard = Clipboard.GetContent();
            if (clipboard.Contains(StandardDataFormats.Text))
            {
                string text = await clipboard.GetTextAsync();
                prefill = TorrentInput.IsMagnetLink(text) ? text.Trim() : null;
            }
        }
        catch (Exception ex)
        {
            // The clipboard can be locked by another app, or its owner gone (RPC_S_SERVER_UNAVAILABLE); prefilling is
            // only a convenience, the dialog opens empty.
            Log.Write("clipboard", "Could not read the clipboard to prefill a magnet link", ex);
        }

        await AddMagnetWithDialogAsync(prefill);
    }

    private async void OpenFile_Click(object sender, RoutedEventArgs e) =>
        await AddTorrentFilesAsync(await Shell.PickTorrentFilesAsync());

    /// <summary>One file gets the dialog (folder, files); several are added straight to the default folder.</summary>
    private async Task AddTorrentFilesAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count == 1)
        {
            await AddTorrentFileWithDialogAsync(paths[0]);
        }
        else
        {
            foreach (string path in paths)
            {
                await ViewModel.AddTorrentFileAsync(path);
            }
        }
    }

    private async void CreateTorrent_Click(object sender, RoutedEventArgs e) =>
        await Dialogs.Prepare(new CreateTorrentDialog(), XamlRoot).ShowQueuedAsync();

    private async Task AddMagnetWithDialogAsync(string? magnetLink)
    {
        if (_showingDialog)
        {
            return;
        }

        _showingDialog = true;
        try
        {
            AddTorrentDialog dialog = Dialogs.Prepare(AddTorrentDialog.ForMagnet(ViewModel.DownloadDirectory, magnetLink), XamlRoot);
            if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
            {
                await ViewModel.AddMagnetAsync(dialog.MagnetLink, dialog.Folder);
            }
        }
        finally
        {
            _showingDialog = false;
        }
    }

    private async Task AddTorrentFileWithDialogAsync(string path)
    {
        if (_showingDialog)
        {
            return;
        }

        TorrentMetadata metadata;
        try
        {
            metadata = await ViewModel.ReadTorrentFileAsync(path);
        }
        catch (Exception)
        {
            ViewModel.ErrorMessage = Strings.Format("Error_BadTorrentFile", Path.GetFileName(path));
            return;
        }

        _showingDialog = true;
        try
        {
            AddTorrentDialog dialog = Dialogs.Prepare(AddTorrentDialog.ForTorrentFile(ViewModel.DownloadDirectory, metadata), XamlRoot);
            if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
            {
                await ViewModel.AddTorrentFileAsync(path, dialog.Folder, dialog.Priorities);
            }
        }
        finally
        {
            _showingDialog = false;
        }
    }

    /// <summary>Adds that came from a .torrent double-click or a magnet link in a browser, one dialog at a time.</summary>
    private async Task ShowPendingAddsAsync()
    {
        if (XamlRoot is null)
        {
            return; // the page is not on screen yet; OnNavigatedTo calls again
        }

        while (!_showingDialog && ViewModel.TryTakePendingAdd(out AddRequest request))
        {
            if (request.Kind == AddRequestKind.Magnet)
            {
                await AddMagnetWithDialogAsync(request.Value);
            }
            else
            {
                await AddTorrentFileWithDialogAsync(request.Value);
            }
        }
    }

    // The dragged data lives in the app it is dragged from: if that app closes or hangs mid-drag, every read fails with
    // RPC_S_SERVER_UNAVAILABLE. The drop is then ignored (and logged), never the end of Wintor.
    private void Page_DragOver(object sender, DragEventArgs e)
    {
        if (_draggingRows)
        {
            return; // the table's own rows: the table handles them
        }

        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Text))
            {
                e.AcceptedOperation = DataPackageOperation.Copy;
                e.DragUIOverride.Caption = Strings.Get("Drop_Caption");
            }
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            Log.Write("drop", "The app the data is dragged from stopped answering", ex);
        }
    }

    private async void Page_Drop(object sender, DragEventArgs e)
    {
        if (_draggingRows)
        {
            return;
        }

        List<string> files = [];
        string? magnet = null;
        try
        {
            if (e.DataView.Contains(StandardDataFormats.StorageItems))
            {
                IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
                files = items.Select(i => i.Path).Where(TorrentInput.IsTorrentFile).ToList();
            }
            else if (e.DataView.Contains(StandardDataFormats.Text))
            {
                string text = await e.DataView.GetTextAsync();
                magnet = TorrentInput.IsMagnetLink(text) ? text.Trim() : null;
            }
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            Log.Write("drop", "The app the data was dropped from stopped answering", ex);
            return;
        }

        if (files.Count > 0)
        {
            await AddTorrentFilesAsync(files);
        }
        else if (magnet is not null)
        {
            await AddMagnetWithDialogAsync(magnet);
        }
    }

    // --- Selection and actions ---

    private void TorrentList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        List<TorrentItemViewModel> selection = TorrentList.SelectedItems.OfType<TorrentItemViewModel>().ToList();
        ViewModel.SetSelection(selection);
        _ = DetailsPane.ViewModel.ShowAsync(selection.FirstOrDefault()?.Id);
    }

    private void TorrentList_ContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args) =>
        args.ItemContainer.ContextFlyout ??= _itemMenu;

    // Before the list sees it: Alt+Shift+↑/↓ is its own reordering, which would bypass the № order.
    private void TorrentList_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        bool alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        if (alt && e.Key is VirtualKey.Up or VirtualKey.Down && ViewModel.HasSelection)
        {
            Move(ViewModel.SelectedTorrents, e.Key == VirtualKey.Up ? -1 : 1);
            e.Handled = true;
        }
    }

    private void TorrentList_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && TorrentList.SelectedItems.Count > 0)
        {
            TorrentList.SelectedItems.Clear();
            e.Handled = true;
        }
    }

    private void Remove_Click(object sender, RoutedEventArgs e) => _ = ConfirmRemoveAsync(ViewModel.SelectedTorrents);

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        foreach (TorrentItemViewModel item in ViewModel.SelectedTorrents.Take(5))
        {
            Shell.OpenFolder(item.ContentPath);
        }
    }

    private void CopyMagnet_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedTorrents.FirstOrDefault() is { } item)
        {
            _ = CopyMagnetAsync(item.Id);
        }
    }

    private void ResumeAll_Click(object sender, RoutedEventArgs e) => _ = ViewModel.ResumeAllAsync();

    private void PauseAll_Click(object sender, RoutedEventArgs e) => _ = ViewModel.PauseAllAsync();

    private void SelectAll_Click(object sender, RoutedEventArgs e) => TorrentList.SelectAll();

    private void MoveUp_Click(object sender, RoutedEventArgs e) => Move(ViewModel.SelectedTorrents, -1);

    private void MoveDown_Click(object sender, RoutedEventArgs e) => Move(ViewModel.SelectedTorrents, 1);

    private void MoveTop_Click(object sender, RoutedEventArgs e) => Move(ViewModel.SelectedTorrents, int.MinValue);

    private void MoveBottom_Click(object sender, RoutedEventArgs e) => Move(ViewModel.SelectedTorrents, int.MaxValue);

    /// <summary>
    /// Moves torrents in the № order (<see cref="TorrentsViewModel.Move"/>) and keeps the selection: the list moves a
    /// row by taking it out and putting it back, which drops it from the selection once the list has caught up, and a
    /// move is often repeated (Move up, Move up…). The moved row stays in view.
    /// </summary>
    private void Move(IReadOnlyList<TorrentItemViewModel> items, int step)
    {
        List<TorrentItemViewModel> moving = items.ToList();
        List<TorrentItemViewModel> selected = ViewModel.SelectedTorrents.ToList();
        ViewModel.Move(moving, step);
        RestoreAfterMove(moving, selected);
        OfferLimit();
    }

    private void RestoreAfterMove(IReadOnlyList<TorrentItemViewModel> moving, IReadOnlyList<TorrentItemViewModel> selected) =>
        UiThread.Post("move", () =>
        {
            foreach (TorrentItemViewModel item in selected.Where(i => ViewModel.Torrents.Contains(i) && !TorrentList.SelectedItems.Contains(i)))
            {
                TorrentList.SelectedItems.Add(item);
            }

            if (moving.Count > 0)
            {
                TorrentList.ScrollIntoView(moving[0]);
            }
        }, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);

    // --- Dragging rows into the № order ---

    /// <summary>
    /// Rows can be dragged only while the table shows the № order: in any other sort they would jump right back. There
    /// a tip says so and offers the sort, instead of a drag that silently does nothing.
    /// </summary>
    private void TorrentList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (ViewModel.Sort != TorrentSort.Queue)
        {
            e.Cancel = true;
            UiThread.Post("drag tip", ShowDragTip);
            return;
        }

        e.Data.RequestedOperation = DataPackageOperation.Move;
        _draggingRows = true;
        ViewModel.BeginDrag();
    }

    private void TorrentList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args) =>
        FinishDrag(args.Items.OfType<TorrentItemViewModel>().ToList());

    private void FinishDrag(IReadOnlyList<TorrentItemViewModel> dragged)
    {
        if (!_draggingRows)
        {
            return;
        }

        _draggingRows = false;
        List<TorrentItemViewModel> selected = ViewModel.SelectedTorrents.ToList();
        if (ViewModel.EndDrag(dragged))
        {
            RestoreAfterMove(dragged, selected);
            OfferLimit();
        }
    }

    private void ShowDragTip()
    {
        string column = Strings.Get("Column_Queue");
        DragTip.Title = Strings.Format("DragTip_Title", column);
        DragTip.Subtitle = Strings.Format("DragTip_Text", column);
        DragTip.ActionButtonContent = Strings.Format("Column_SortBy", column);
        // Points at the header that sorts by it, when that column is shown.
        DragTip.Target = TableColumns.Current.IsShownNow("Queue") ? _headerButtons[TorrentSort.Queue] : null;
        DragTip.IsOpen = true;
    }

    private void DragTip_ActionButtonClick(TeachingTip sender, object args)
    {
        sender.IsOpen = false;
        ViewModel.Sort = TorrentSort.Queue;
        ViewModel.SortDescending = false;
    }

    /// <summary>Right where the order was changed: without a download limit it does nothing (once, see TakeLimitOffer).</summary>
    private void OfferLimit()
    {
        if (ViewModel.TakeLimitOffer() is not { } limit)
        {
            return;
        }

        LimitTip.Title = Strings.Get("LimitTip_Title");
        LimitTip.Subtitle = Strings.Get("LimitTip_Text");
        LimitTip.ActionButtonContent = Strings.Format("LimitTip_Action", limit);
        LimitTip.CloseButtonContent = Strings.Get("LimitTip_Close");
        LimitTip.Tag = limit;
        LimitTip.IsOpen = true;
    }

    private void LimitTip_ActionButtonClick(TeachingTip sender, object args)
    {
        sender.IsOpen = false;
        ViewModel.SetDownloadLimit((int)sender.Tag);
    }

    private async Task ConfirmRemoveAsync(IReadOnlyList<TorrentItemViewModel> items)
    {
        if (items.Count == 0 || _showingDialog)
        {
            return;
        }

        var deleteFiles = new CheckBox { Content = Strings.Get("RemoveDialog_DeleteFiles") };
        AutomationProperties.SetAutomationId(deleteFiles, "DeleteFilesCheckBox");
        string what = items.Count == 1 ? items[0].Name : Strings.Format("RemoveDialog_Several", items.Count);
        var dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get(items.Count == 1 ? "RemoveDialog_Title" : "RemoveDialog_TitleSeveral"),
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock { Text = what, TextWrapping = TextWrapping.Wrap },
                    deleteFiles,
                },
            },
            PrimaryButtonText = Strings.Get("RemoveDialog_Remove"),
            CloseButtonText = Strings.Get("Cancel"),
        }, XamlRoot);
        dialog.MakeDestructive();

        _showingDialog = true;
        try
        {
            if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
            {
                await ViewModel.RemoveAsync(items, deleteFiles.IsChecked == true);
            }
        }
        finally
        {
            _showingDialog = false;
        }
    }

    private async Task<string?> AskLabelNameAsync()
    {
        if (_showingDialog)
        {
            return null;
        }

        var input = new TextBox { Header = Strings.Get("LabelDialog_Header"), MaxLength = 40 };
        AutomationProperties.SetAutomationId(input, "LabelNameInput");
        var dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get("LabelDialog_Title"),
            Content = input,
            PrimaryButtonText = Strings.Get("LabelDialog_Create"),
            CloseButtonText = Strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        }, XamlRoot);
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);

        _showingDialog = true;
        try
        {
            return await dialog.ShowQueuedAsync() == ContentDialogResult.Primary ? input.Text.Trim() : null;
        }
        finally
        {
            _showingDialog = false;
        }
    }

    /// <summary>
    /// Download and upload limits for the chosen torrents, in KB/s (0 = none of their own). Prefilled with their
    /// current limits when they all share them.
    /// </summary>
    private async Task AskSpeedLimitsAsync(IReadOnlyList<TorrentItemViewModel> targets)
    {
        if (targets.Count == 0 || _showingDialog)
        {
            return;
        }

        static double Shared(IEnumerable<int> limits)
        {
            var distinct = limits.Distinct().ToList();
            return distinct.Count == 1 ? distinct[0] / 1024 : 0;
        }

        NumberBox Box(string header, string id, double value)
        {
            var box = new NumberBox
            {
                Header = Strings.Get(header),
                Minimum = 0,
                Value = value,
                SmallChange = 128,
                LargeChange = 1024,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            };
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }

        NumberBox down = Box("SpeedDialog_Download", "SpeedLimitDownload", Shared(targets.Select(t => t.Snapshot?.DownloadLimit ?? 0)));
        NumberBox up = Box("SpeedDialog_Upload", "SpeedLimitUpload", Shared(targets.Select(t => t.Snapshot?.UploadLimit ?? 0)));
        var dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get("SpeedDialog_Title"),
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 360,
                Children =
                {
                    new TextBlock
                    {
                        Text = targets.Count == 1 ? targets[0].Name : Strings.Format("RemoveDialog_Several", targets.Count),
                        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                    down,
                    up,
                    new TextBlock
                    {
                        Text = Strings.Get("SpeedDialog_Hint"),
                        Style = (Style)Application.Current.Resources["SecondaryCaptionStyle"],
                        TextWrapping = TextWrapping.Wrap,
                    },
                },
            },
            PrimaryButtonText = Strings.Get("SpeedDialog_Apply"),
            CloseButtonText = Strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        }, XamlRoot);

        _showingDialog = true;
        try
        {
            if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
            {
                // An empty box (NaN) means no limit.
                static int KiB(double value) => double.IsNaN(value) ? 0 : (int)Math.Clamp(value, 0, 10_000_000);
                await ViewModel.SetSpeedLimitsAsync(targets, KiB(down.Value), KiB(up.Value));
            }
        }
        finally
        {
            _showingDialog = false;
        }
    }

    /// <summary>
    /// When the chosen torrents have seeded enough: as in Settings, never, or at a limit of their own. Shows what they
    /// have now; when they differ, nothing is chosen until the user does.
    /// </summary>
    private async Task AskSeedingLimitAsync(IReadOnlyList<TorrentItemViewModel> targets)
    {
        if (targets.Count == 0 || _showingDialog)
        {
            return;
        }

        static NumberBox Box(string header, string id, double value, double small, double large)
        {
            var box = new NumberBox
            {
                Header = Strings.Get(header),
                Minimum = 0,
                Value = value,
                SmallChange = small,
                LargeChange = large,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact,
            };
            AutomationProperties.SetAutomationId(box, id);
            return box;
        }

        List<SeedingLimit?> limits = targets.Select(t => t.Snapshot?.Seeding.OwnLimit).Distinct().ToList();
        SeedingLimit general = ViewModel.GeneralSeedingLimit;
        // A limit of their own starts from the one in Settings.
        SeedingLimit start = limits is [{ IsNone: false } own] ? own : general;
        NumberBox ratio = Box("SeedingDialog_Ratio", "SeedingLimitRatio", start.Ratio ?? 0, 0.5, 1);
        NumberBox hours = Box("SeedingDialog_Hours", "SeedingLimitHours", Math.Round(start.Time?.TotalHours ?? 0, 2), 1, 24);

        static RadioButton Choice(string text, string id)
        {
            var choice = new RadioButton { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap } };
            AutomationProperties.SetName(choice, text);
            AutomationProperties.SetAutomationId(choice, id);
            return choice;
        }

        RadioButton asSettings = Choice(
            Strings.Format("SeedingDialog_AsSettings", SeedingLimitService.Describe(general) ?? Strings.Get("SeedingDialog_NoneInSettings")),
            "SeedingLimitAsSettings");
        RadioButton none = Choice(Strings.Get("SeedingDialog_NoLimit"), "SeedingLimitNone");
        RadioButton ownLimit = Choice(Strings.Get("SeedingDialog_Own"), "SeedingLimitOwn");
        var choices = new RadioButtons { Items = { asSettings, none, ownLimit } };
        AutomationProperties.SetName(choices, Strings.Get("SeedingDialog_Title"));
        var boxes = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                ratio,
                hours,
                new TextBlock
                {
                    Text = Strings.Get("SeedingDialog_Hint"),
                    Style = (Style)Application.Current.Resources["SecondaryCaptionStyle"],
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };
        var dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get("SeedingDialog_Title"),
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 360,
                Children =
                {
                    new TextBlock
                    {
                        Text = targets.Count == 1 ? targets[0].Name : Strings.Format("RemoveDialog_Several", targets.Count),
                        Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"],
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    },
                    choices,
                    boxes,
                },
            },
            PrimaryButtonText = Strings.Get("SpeedDialog_Apply"),
            CloseButtonText = Strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        }, XamlRoot);

        void ShowChoice()
        {
            boxes.Visibility = choices.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            dialog.IsPrimaryButtonEnabled = choices.SelectedIndex >= 0;
        }

        choices.SelectionChanged += (_, _) => ShowChoice();
        choices.SelectedIndex = limits switch { [null] => 0, [{ IsNone: true }] => 1, [_] => 2, _ => -1 };
        ShowChoice();

        _showingDialog = true;
        try
        {
            if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
            {
                await ViewModel.SetSeedingLimitAsync(targets, choices.SelectedIndex switch
                {
                    0 => null,
                    1 => SeedingLimit.None,
                    _ => SeedingLimit.FromHours(ratio.Value, hours.Value),
                });
            }
        }
        finally
        {
            _showingDialog = false;
        }
    }

    // --- Context menu: one menu for every row, filled for the row it opens on ---

    private void ItemMenu_Opening(object? sender, object e)
    {
        _itemMenu.Items.Clear();
        if (_itemMenu.Target is not ListViewItem container || TorrentList.ItemFromContainer(container) is not TorrentItemViewModel item)
        {
            return;
        }

        // Right-clicking a row that is part of a multi-selection acts on the whole selection.
        IReadOnlyList<TorrentItemViewModel> targets = ViewModel.SelectedTorrents.Contains(item) ? ViewModel.SelectedTorrents : [item];

        // One entry, like the command bar: Pause when all of them run, otherwise Resume. Torrents waiting in the queue
        // can also start now, past the download limit.
        if (targets.All(t => t.CanPause))
        {
            if (targets.Any(t => t.IsQueued))
            {
                _itemMenu.Items.Add(Entry("Menu_StartNow", HugeIconKind.Play, () => _ = ViewModel.ResumeAsync(targets)));
            }

            _itemMenu.Items.Add(Entry("Menu_Pause", HugeIconKind.Pause, () => _ = ViewModel.PauseAsync(targets)));
        }
        else
        {
            _itemMenu.Items.Add(Entry("Menu_Resume", HugeIconKind.Play, () => _ = ViewModel.ResumeAsync(targets)));
        }

        IReadOnlyList<TorrentItemViewModel> unfinished = TorrentsViewModel.Unfinished(targets);
        if (unfinished.Count > 0)
        {
            MenuFlyoutItem first = Entry("Menu_DownloadFirst", HugeIconKind.ArrowUpToLine, () => Move(unfinished, int.MinValue));
            first.IsEnabled = ViewModel.CanDownloadFirst(unfinished);
            _itemMenu.Items.Add(first);
        }

        if (targets.Count == 1 && item.MediaFileIndex is int media)
        {
            MenuFlyoutItem play = Entry("Menu_Play", HugeIconKind.PlayCircle, () => _ = PlayAsync(item.Id, media));
            play.IsEnabled = !item.IsMoving;
            _itemMenu.Items.Add(play);
        }

        _itemMenu.Items.Add(Entry("Menu_OpenFolder", HugeIconKind.FolderOpen, () => Shell.OpenFolder(item.ContentPath)));
        if (targets.Count == 1)
        {
            _itemMenu.Items.Add(Entry("Menu_CopyMagnet", HugeIconKind.Link01, () => _ = CopyMagnetAsync(item.Id)));
        }

        // What is going on, or the way out of a problem, is not hidden in the submenu.
        if (targets.All(t => t.IsRechecking))
        {
            _itemMenu.Items.Add(Entry("Menu_StopChecking", HugeIconKind.Cancel01, () => _ = ViewModel.CancelRecheckAsync(targets)));
        }
        else if (targets.All(t => t.IsMoving))
        {
            _itemMenu.Items.Add(Entry("Menu_StopMoving", HugeIconKind.Cancel01, () => _ = ViewModel.CancelMoveAsync(targets)));
        }
        else if (targets.All(t => t.IsMissingFiles))
        {
            _itemMenu.Items.Add(LocateEntry(targets));
        }

        _itemMenu.Items.Add(FilesMenu(targets));
        _itemMenu.Items.Add(Entry("Menu_SpeedLimit", HugeIconKind.DashboardSpeed01, () => _ = AskSpeedLimitsAsync(targets)));
        _itemMenu.Items.Add(Entry("Menu_SeedingLimit", HugeIconKind.Hourglass, () => _ = AskSeedingLimitAsync(targets)));
        _itemMenu.Items.Add(DownloadOrderMenu(targets));
        _itemMenu.Items.Add(new MenuFlyoutSeparator());
        _itemMenu.Items.Add(LabelMenu(targets));
        _itemMenu.Items.Add(OrderMenu(targets));
        _itemMenu.Items.Add(new MenuFlyoutSeparator());
        _itemMenu.Items.Add(Entry("Menu_Remove", HugeIconKind.Delete02, () => _ = ConfirmRemoveAsync(targets)));
    }

    private MenuFlyoutSubItem LabelMenu(IReadOnlyList<TorrentItemViewModel> targets)
    {
        var menu = new MenuFlyoutSubItem { Text = Strings.Get("Menu_Label"), Icon = HugeIcons.Create(HugeIconKind.Tag01) };
        string? current = targets.Select(t => t.Label).Distinct().Count() == 1 ? targets[0].Label : null;
        foreach (LabelItem label in ViewModel.Labels)
        {
            // A check mark as accelerator text, as Mail does: ToggleMenuFlyoutItem would add a gutter to every entry.
            var entry = new MenuFlyoutItem
            {
                Text = label.Name,
                Icon = MainWindow.Swatch(label.Brush),
                KeyboardAcceleratorTextOverride = label.Name == current ? "✓" : "",
            };
            AutomationProperties.SetAutomationId(entry, "LabelEntry_" + label.Name);
            if (label.Name == current)
            {
                // The check mark is only drawn; screen readers get it as the item's status.
                AutomationProperties.SetItemStatus(entry, Strings.Get("A11y_CurrentLabel"));
            }

            entry.Click += (_, _) => ViewModel.SetLabel(targets, label.Name);
            menu.Items.Add(entry);
        }

        if (ViewModel.Labels.Count > 0)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
        }

        menu.Items.Add(Entry("Menu_NewLabel", HugeIconKind.AddSquare, async () =>
        {
            if (await AskLabelNameAsync() is { } name)
            {
                ViewModel.SetLabel(targets, name);
            }
        }));
        if (targets.Any(t => t.HasLabel))
        {
            menu.Items.Add(Entry("Menu_NoLabel", HugeIconKind.Cancel01, () => ViewModel.SetLabel(targets, null)));
        }

        return menu;
    }

    /// <summary>What can be done with the files on disk. Rarely needed, so in a submenu.</summary>
    private MenuFlyoutSubItem FilesMenu(IReadOnlyList<TorrentItemViewModel> targets)
    {
        var menu = new MenuFlyoutSubItem { Text = Strings.Get("Menu_Files"), Icon = HugeIcons.Create(HugeIconKind.Folder01) };
        AutomationProperties.SetAutomationId(menu, "Menu_Files");

        MenuFlyoutItem check = Entry("Menu_CheckFiles", HugeIconKind.FileSearch, () => _ = ViewModel.RecheckAsync(targets));
        check.IsEnabled = targets.Any(TorrentsViewModel.CanRecheck);
        menu.Items.Add(check);
        MenuFlyoutItem move = Entry("Menu_MoveFiles", HugeIconKind.FolderTransfer, async () =>
        {
            if (await PickFilesFolderAsync() is { } folder)
            {
                await ViewModel.MoveFilesAsync(targets, folder);
            }
        });
        move.IsEnabled = targets.Any(TorrentsViewModel.CanMoveFiles);
        menu.Items.Add(move);
        if (!targets.All(t => t.IsMissingFiles))
        {
            menu.Items.Add(LocateEntry(targets));
        }

        return menu;
    }

    // The demo has no real files, and the UI tests cannot use the system's picker without taking over the desktop.
    private static async Task<string?> PickFilesFolderAsync() => Demo.IsOn ? @"D:\Videos" : await Shell.PickFolderAsync();

    private MenuFlyoutItem LocateEntry(IReadOnlyList<TorrentItemViewModel> targets)
    {
        MenuFlyoutItem locate = Entry("Menu_LocateFiles", HugeIconKind.FolderSearch, async () =>
        {
            if (await PickFilesFolderAsync() is { } folder)
            {
                await ViewModel.LocateFilesAsync(targets, folder);
            }
        });
        locate.IsEnabled = targets.Any(TorrentsViewModel.CanLocateFiles);
        return locate;
    }

    /// <summary>
    /// Which pieces come first. In a submenu of its own: off is right for almost everyone (DESIGN.md, advanced options
    /// hidden but reachable), and toggles there do not add a check-mark gutter to the whole row menu.
    /// </summary>
    private MenuFlyoutSubItem DownloadOrderMenu(IReadOnlyList<TorrentItemViewModel> targets)
    {
        var menu = new MenuFlyoutSubItem { Text = Strings.Get("Menu_DownloadOrder"), Icon = HugeIcons.Create(HugeIconKind.ArrangeByNumbers19) };
        AutomationProperties.SetAutomationId(menu, "Menu_DownloadOrder");

        ToggleMenuFlyoutItem Toggle(string key, Func<DownloadOrder, bool> isOn, Func<DownloadOrder, bool, DownloadOrder> set)
        {
            // Ticked when every chosen torrent has it; clicking then turns it off for all, otherwise on for all.
            bool on = targets.All(t => isOn(t.Order));
            var toggle = new ToggleMenuFlyoutItem { Text = Strings.Get(key), IsChecked = on };
            AutomationProperties.SetAutomationId(toggle, key);
            toggle.Click += (_, _) => _ = ViewModel.SetDownloadOrderAsync(targets, order => set(order, !on));
            return toggle;
        }

        menu.Items.Add(Toggle("Menu_Sequential", o => o.Sequential, (o, on) => o with { Sequential = on }));
        menu.Items.Add(Toggle("Menu_FirstLastFirst", o => o.FirstAndLastPiecesFirst, (o, on) => o with { FirstAndLastPiecesFirst = on }));
        return menu;
    }

    private async Task PlayAsync(string id, int fileIndex)
    {
        if (await ViewModel.PlayAsync(id, fileIndex) is { } link && XamlRoot is not null)
        {
            await NoPlayerDialog.ShowAsync(XamlRoot, link);
        }
    }

    private MenuFlyoutSubItem OrderMenu(IReadOnlyList<TorrentItemViewModel> targets)
    {
        var menu = new MenuFlyoutSubItem { Text = Strings.Get("Menu_Order"), Icon = HugeIcons.Create(HugeIconKind.Sorting01) };
        menu.Items.Add(Entry("Menu_MoveTop", HugeIconKind.ArrowUpDouble, () => Move(targets, int.MinValue)));
        menu.Items.Add(Entry("Menu_MoveUp", HugeIconKind.ArrowUp01, () => Move(targets, -1), "Alt+↑"));
        menu.Items.Add(Entry("Menu_MoveDown", HugeIconKind.ArrowDown01, () => Move(targets, 1), "Alt+↓"));
        menu.Items.Add(Entry("Menu_MoveBottom", HugeIconKind.ArrowDownDouble, () => Move(targets, int.MaxValue)));
        return menu;
    }

    private static MenuFlyoutItem Entry(string key, HugeIconKind icon, Action action, string? shortcut = null)
    {
        var entry = new MenuFlyoutItem { Text = Strings.Get(key), Icon = HugeIcons.Create(icon) };
        AutomationProperties.SetAutomationId(entry, key);
        if (shortcut is not null)
        {
            entry.KeyboardAcceleratorTextOverride = shortcut;
        }

        entry.Click += (_, _) => action();
        return entry;
    }

    private async Task CopyMagnetAsync(string id)
    {
        TorrentDetails? details = await App.Services.GetRequiredService<ITorrentEngine>().GetDetailsAsync(id);
        if (details?.MagnetLink is { } link)
        {
            Shell.CopyText(link);
        }
    }
}
