using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Wintor.App.Services;
using Wintor.Core;

namespace Wintor.App.ViewModels;

public partial class TorrentsViewModel : ObservableObject
{
    private readonly ITorrentEngine _engine;
    private readonly AppSettings _settings;
    private readonly SpeedHistory _speedHistory;
    private readonly UiTimer _timer;
    private readonly Dictionary<string, TorrentItemViewModel> _items = [];
    private readonly Queue<AddRequest> _pendingAdds = [];
    private IReadOnlyList<TorrentSnapshot> _snapshots = [];
    private Task? _initialization;
    private bool _refreshedOnce;

    // Being checked before they are seeded for the first time (SeedAsync): the end of that is no finished download.
    private readonly HashSet<string> _made = [];

    // The queue runs after a refresh and changes torrents the user may be changing at the same moment; a user action
    // bumps this, and a queue run that sees it change stops instead of undoing what the user just did.
    private int _userActions;
    private bool _runningQueue;

    // Rows are being dragged: the list itself moves them in Torrents, so a refresh must not put them back meanwhile.
    private bool _dragging;

    public TorrentsViewModel(ITorrentEngine engine, AppSettings settings, SpeedHistory speedHistory)
    {
        _engine = engine;
        _settings = settings;
        _speedHistory = speedHistory;
        Sort = settings.Sort;
        SortDescending = settings.SortDescending;
        foreach (string label in settings.Labels)
        {
            Labels.Add(new LabelItem(label, ColorOf(label)));
        }

        // Created on the UI thread, so the timer ticks there too.
        _timer = new UiTimer("refresh", TimeSpan.FromSeconds(1), () =>
        {
            Refresh();
            // Only on the tick, not on every filter or search change: one sample per second.
            _speedHistory.Record(_snapshots);
        });

        // Without a network torrents just sit at 0 B/s; say why instead of leaving the user to guess.
        IsOffline = !NetworkInterface.GetIsNetworkAvailable();
        NetworkChange.NetworkAvailabilityChanged += (_, e) => UiThread.Post("network", () => IsOffline = !e.IsAvailable);
    }

    [ObservableProperty]
    public partial bool IsOffline { get; set; }

    /// <summary>A torrent finished downloading while Wintor was running.</summary>
    public event Action<TorrentSnapshot>? Completed;

    /// <summary>An add from outside (file or magnet link) is waiting for the page to show its dialog.</summary>
    public event Action? AddRequested;

    /// <summary>The rows that pass the current view and search, sorted.</summary>
    public ObservableCollection<TorrentItemViewModel> Torrents { get; } = [];

    /// <summary>Labels for the side pane, in the user's order.</summary>
    public ObservableCollection<LabelItem> Labels { get; } = [];

    /// <summary>Set by the page from the table's selection (several with Ctrl/Shift).</summary>
    public IReadOnlyList<TorrentItemViewModel> SelectedTorrents { get; private set; } = [];

    public bool HasSelection => SelectedTorrents.Count > 0;

    public string DownloadDirectory => _settings.DownloadDirectory;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty), nameof(IsNothingFound))]
    public partial bool IsLoading { get; set; } = true;

    /// <summary>The status group shown; ignored while <see cref="LabelFilter"/> is set.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewTitle))]
    public partial TorrentFilter Filter { get; set; }

    /// <summary>Show only torrents with this label (a label picked in the side pane).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewTitle))]
    public partial string? LabelFilter { get; set; }

    [ObservableProperty]
    public partial string Search { get; set; } = "";

    [ObservableProperty]
    public partial TorrentSort Sort { get; set; }

    [ObservableProperty]
    public partial bool SortDescending { get; set; }

    [ObservableProperty]
    public partial int AllCount { get; set; }

    [ObservableProperty]
    public partial int DownloadingCount { get; set; }

    [ObservableProperty]
    public partial int CompletedCount { get; set; }

    [ObservableProperty]
    public partial int PausedCount { get; set; }

    public string ViewTitle => LabelFilter ?? Strings.Get("View_" + Filter);

    /// <summary>No torrents at all: the welcome state.</summary>
    public bool IsEmpty => !IsLoading && _items.Count == 0;

    /// <summary>There are torrents, but none passes the view or search.</summary>
    public bool IsNothingFound => !IsLoading && _items.Count > 0 && Torrents.Count == 0;

    public bool HasVisibleTorrents => Torrents.Count > 0;

    /// <summary>"3 torrents · ↓ 1.2 MB/s ↑ 20 KB/s" under the page title.</summary>
    [ObservableProperty]
    public partial string SummaryText { get; set; } = "";

    /// <summary>Total speed, or empty when nothing moves (for the tray tooltip).</summary>
    [ObservableProperty]
    public partial string TotalSpeedText { get; set; } = "";

    [ObservableProperty]
    public partial string? ErrorMessage { get; set; }

    /// <summary>Starts the engine once; safe to call again.</summary>
    public Task InitializeAsync() => _initialization ??= InitializeCoreAsync();

    public void ShowFilter(TorrentFilter filter)
    {
        LabelFilter = null;
        Filter = filter;
    }

    public void ShowLabel(string label)
    {
        Filter = TorrentFilter.All;
        LabelFilter = label;
    }

    public void SetSelection(IReadOnlyList<TorrentItemViewModel> selection)
    {
        SelectedTorrents = selection;
        OnPropertyChanged(nameof(HasSelection));
        UpdatePlayPause();
    }

    /// <summary>A column header was clicked: sort by it, or flip the direction if it already is.</summary>
    public void SortBy(TorrentSort column)
    {
        if (Sort == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            Sort = column;
            // Numbers people scan for "most" read best biggest-first; names and the queue A→Z / 1→n.
            SortDescending = column is TorrentSort.Size or TorrentSort.Progress or TorrentSort.DownloadSpeed
                or TorrentSort.UploadSpeed or TorrentSort.Seeds or TorrentSort.Peers;
        }
    }

    // --- Adding ---

    public void RequestAdd(AddRequest request)
    {
        _pendingAdds.Enqueue(request);
        AddRequested?.Invoke();
    }

    public bool TryTakePendingAdd(out AddRequest request) => _pendingAdds.TryDequeue(out request!);

    public Task<TorrentMetadata> ReadTorrentFileAsync(string path) => _engine.ReadTorrentFileAsync(path);

    // With a limit, a new torrent joins the end of the queue; the refresh after the add starts it if a slot is free.
    public async Task AddMagnetAsync(string magnetLink, string? folder = null) =>
        await RunAsync(async () => Reveal(await _engine.AddMagnetAsync(magnetLink, folder ?? _settings.DownloadDirectory, NewDownload)));

    public async Task AddTorrentFileAsync(string path, string? folder = null, IReadOnlyDictionary<int, FilePriority>? priorities = null) =>
        await RunAsync(async () => Reveal(await _engine.AddTorrentFileAsync(path, folder ?? _settings.DownloadDirectory, priorities, NewDownload)));

    /// <summary>From the watched folder: no user is waiting for it, so the view stays as it is. Throws when it fails.</summary>
    public Task AddQuietlyAsync(string path) => _engine.AddTorrentFileAsync(path, _settings.DownloadDirectory, null, NewDownload);

    /// <summary>
    /// Seeds a torrent made of files on this PC (<see cref="ITorrentCreator"/>). It checks them first, which looks like a
    /// download to the queue: it must not wait there. Throws when it fails.
    /// </summary>
    public async Task SeedAsync(string path, string folder)
    {
        string id = await _engine.AddTorrentFileAsync(path, folder);
        _made.Add(id);
        _userActions++; // a plan of the queue made before this no longer fits
        Force(id, isComplete: false);
        _settings.Save();
        if (_engine.GetSnapshots().Any(t => t.Id == id && t.Status is (TorrentStatus.Queued or TorrentStatus.Paused or TorrentStatus.Stopped)))
        {
            await _engine.StartAsync([id]);
        }

        Reveal(id);
        Refresh();
    }

    // --- Actions ---

    public async Task RemoveAsync(IReadOnlyList<TorrentItemViewModel> items, bool deleteFiles) =>
        await RunAsync(async () =>
        {
            string[] ids = [.. items.Select(i => i.Id)];
            string[] failed = [];
            try
            {
                await _engine.RemoveAsync(ids, deleteFiles);
            }
            catch (TorrentActionException e)
            {
                failed = [.. e.Failures.Select(f => f.Id)];
                throw;
            }
            finally
            {
                foreach (string id in ids.Except(failed))
                {
                    _settings.Queue.Remove(id);
                    _settings.ForcedDownloads.Remove(id);
                    _settings.TorrentLabels.Remove(id);
                }

                _settings.Save();
            }
        });

    /// <summary>Pauses torrents, queued ones included: a paused torrent leaves the queue until it is resumed.</summary>
    public Task PauseAsync(IEnumerable<TorrentItemViewModel> items) =>
        RunAsync(() =>
        {
            string[] ids = [.. items.Where(i => i.CanPause).Select(i => i.Id)];
            _settings.ForcedDownloads.RemoveAll(ids.Contains);
            _settings.Save();
            return _engine.PauseAsync(ids);
        });

    /// <summary>
    /// Starts the torrents the user picked, paused or queued, right away: past the download limit if every slot is
    /// taken (see <see cref="DownloadQueue"/>). Nothing else is paused to make room.
    /// </summary>
    public Task ResumeAsync(IEnumerable<TorrentItemViewModel> items) =>
        RunAsync(() =>
        {
            List<TorrentItemViewModel> resumed = items.Where(i => i.CanResume).ToList();
            foreach (TorrentItemViewModel item in resumed)
            {
                Force(item.Id, item.IsComplete);
            }

            _settings.Save();
            return _engine.StartAsync([.. resumed.Select(i => i.Id)]);
        });

    /// <summary>
    /// "Resume all" keeps to the limit: paused downloads go back into the queue, which starts as many as fit. Finished
    /// torrents just seed, except those that have seeded enough: they are done, not waiting.
    /// </summary>
    public Task ResumeAllAsync() =>
        RunAsync(() =>
        {
            ILookup<bool, string> waits = _items.Values
                .Where(i => !i.CanPause && i.Snapshot?.IsSeedingLimitReached != true)
                .ToLookup(i => HasQueueLimit && !i.IsComplete, i => i.Id);
            return TorrentActionException.WhenAllAsync(_engine.QueueAsync([.. waits[true]]), _engine.StartAsync([.. waits[false]]));
        });

    /// <summary>Checks the files of torrents again; paused and queued ones stay that way.</summary>
    public Task RecheckAsync(IReadOnlyList<TorrentItemViewModel> items) =>
        RunAsync(() => _engine.RecheckAsync([.. items.Where(CanRecheck).Select(i => i.Id)]));

    public Task CancelRecheckAsync(IReadOnlyList<TorrentItemViewModel> items) =>
        RunAsync(() => _engine.CancelRecheckAsync([.. items.Where(i => i.IsRechecking).Select(i => i.Id)]));

    /// <summary>Its files are known, and nobody has asked for it yet.</summary>
    public static bool CanRecheck(TorrentItemViewModel item) => item.HasMetadata && !item.IsRechecking && !item.IsMoving;

    /// <summary>Moves what was downloaded, and what is still to come goes there too.</summary>
    public Task MoveFilesAsync(IReadOnlyList<TorrentItemViewModel> items, string folder) =>
        RunAsync(() => _engine.MoveAsync([.. items.Where(CanMoveFiles).Select(i => i.Id)], folder));

    public Task CancelMoveAsync(IReadOnlyList<TorrentItemViewModel> items) =>
        RunAsync(() => _engine.CancelMoveAsync([.. items.Where(i => i.IsMoving).Select(i => i.Id)]));

    public static bool CanMoveFiles(TorrentItemViewModel item) => !item.IsMoving && !item.IsMissingFiles;

    /// <summary>The user moved the files: uses them from there.</summary>
    public Task LocateFilesAsync(IReadOnlyList<TorrentItemViewModel> items, string folder) =>
        RunAsync(() => _engine.LocateFilesAsync([.. items.Where(CanLocateFiles).Select(i => i.Id)], folder));

    public static bool CanLocateFiles(TorrentItemViewModel item) => item.HasMetadata && !item.IsMoving;

    public Task AddTrackersAsync(string id, IReadOnlyCollection<string> urls) => RunAsync(() => _engine.AddTrackersAsync(id, urls));

    public Task RemoveTrackerAsync(string id, string url) => RunAsync(() => _engine.RemoveTrackerAsync(id, url));

    /// <summary>Asks the trackers for peers now. Ends when all have answered, or did not.</summary>
    public Task AskTrackersAsync(string id) => RunAsync(() => _engine.ReannounceAsync(id));

    /// <summary>Per-torrent limits in KiB/s; 0 = none of its own (the global limit from Settings still applies).</summary>
    public Task SetSpeedLimitsAsync(IReadOnlyList<TorrentItemViewModel> items, int downloadKiB, int uploadKiB) =>
        RunAsync(async () =>
        {
            foreach (TorrentItemViewModel item in items)
            {
                await _engine.SetSpeedLimitsAsync(item.Id, Math.Max(downloadKiB, 0) * 1024, Math.Max(uploadKiB, 0) * 1024);
            }
        });

    /// <summary>When torrents without their own limit have seeded enough (Settings).</summary>
    public SeedingLimit GeneralSeedingLimit => _settings.SeedingLimit;

    /// <summary>When these torrents have seeded enough; null goes by the general limit.</summary>
    public Task SetSeedingLimitAsync(IReadOnlyList<TorrentItemViewModel> items, SeedingLimit? limit) =>
        RunAsync(() => _engine.SetSeedingLimitAsync([.. items.Select(i => i.Id)], limit));

    /// <summary>Turns one part of the download order on or off for every torrent given, keeping the other part.</summary>
    public Task SetDownloadOrderAsync(IReadOnlyList<TorrentItemViewModel> items, Func<DownloadOrder, DownloadOrder> change) =>
        RunAsync(async () =>
        {
            foreach (TorrentItemViewModel item in items)
            {
                await _engine.SetDownloadOrderAsync(item.Id, change(item.Order));
            }
        });

    /// <summary>
    /// Plays a file of a torrent (see <see cref="Playback"/>). Returns the stream link when no player can open it,
    /// for the page to offer; null when a player opened or it failed (the error is shown).
    /// </summary>
    public async Task<Uri?> PlayAsync(string id, int fileIndex)
    {
        Uri? link = null;
        if (_items.GetValueOrDefault(id)?.IsMoving == true)
        {
            ErrorMessage = Strings.Get("Error_PlayWhileMoving");
            return null;
        }

        await RunAsync(async () =>
        {
            // Playing starts the torrent: the user asked for it, so it does not wait in the queue.
            if (_items.TryGetValue(id, out TorrentItemViewModel? item))
            {
                Force(id, item.IsComplete);
                _settings.Save();
            }

            link = await Playback.PlayAsync(_engine, id, fileIndex);
        });
        return link;
    }

    public Task PauseAllAsync() => PauseAsync(_items.Values);

    [RelayCommand(CanExecute = nameof(CanPause))]
    private Task PauseSelectedAsync() => PauseAsync(SelectedTorrents);

    private bool CanPause() => SelectedTorrents.Any(t => t.CanPause);

    [RelayCommand(CanExecute = nameof(CanResume))]
    private Task ResumeSelectedAsync() => ResumeAsync(SelectedTorrents);

    // A queued torrent can be both: paused (it leaves the queue) or started now (past the limit).
    private bool CanResume() => SelectedTorrents.Any(t => t.CanResume);

    // Generated command names read better without "Selected" in XAML.
    public IAsyncRelayCommand PauseCommand => PauseSelectedCommand;

    public IAsyncRelayCommand ResumeCommand => ResumeSelectedCommand;

    /// <summary>
    /// Resume and Pause share one place in the command bar: Pause while everything selected runs, Resume otherwise
    /// (nothing selected, or some of it stopped), so there is never a pair where one half is useless.
    /// </summary>
    public bool ShowPauseButton => SelectedTorrents.Count > 0 && SelectedTorrents.All(t => t.CanPause);

    public bool ShowResumeButton => !ShowPauseButton;

    private void UpdatePlayPause()
    {
        PauseCommand.NotifyCanExecuteChanged();
        ResumeCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowPauseButton));
        OnPropertyChanged(nameof(ShowResumeButton));
    }

    /// <summary>
    /// Moves torrents in the user's order (the № column): by <paramref name="step"/> places, or to the very top
    /// (int.MinValue) / bottom (int.MaxValue). Switches the table to that order so the move is visible.
    /// </summary>
    public void Move(IReadOnlyList<TorrentItemViewModel> items, int step)
    {
        List<string> queue = _settings.Queue;
        var ids = items.Select(i => i.Id).ToHashSet();
        var moving = queue.Where(ids.Contains).ToList();
        if (moving.Count == 0)
        {
            return;
        }

        if (step is int.MinValue or int.MaxValue)
        {
            queue.RemoveAll(moving.Contains);
            queue.InsertRange(step == int.MinValue ? 0 : queue.Count, moving);
        }
        else
        {
            // Move one at a time, nearest to the destination first, so a selected block keeps its shape.
            foreach (string id in step < 0 ? moving : Enumerable.Reverse(moving))
            {
                int from = queue.IndexOf(id);
                int to = Math.Clamp(from + step, 0, queue.Count - 1);
                queue.RemoveAt(from);
                queue.Insert(to, id);
            }
        }

        _settings.Save();
        Sort = TorrentSort.Queue;
        SortDescending = false;
        Refresh();
    }

    /// <summary>"Download first" has something to do: an unfinished torrent that others are ahead of.</summary>
    public bool CanDownloadFirst(IReadOnlyList<TorrentItemViewModel> items)
    {
        var ids = Unfinished(items).Select(i => i.Id).ToHashSet();
        return ids.Count > 0 && !QueueOrder.AreFirst(_snapshots, _settings.Queue, ids);
    }

    /// <summary>The part of a selection that still downloads: finished torrents have no use for "Download first".</summary>
    public static IReadOnlyList<TorrentItemViewModel> Unfinished(IReadOnlyList<TorrentItemViewModel> items) =>
        items.Where(i => !i.IsComplete).ToList();

    /// <summary>The user starts dragging rows; only in the № order. <see cref="EndDrag"/> must follow.</summary>
    public void BeginDrag() => _dragging = true;

    /// <summary>
    /// The drag is over and the list has moved the rows in <see cref="Torrents"/>: the user's order takes that over.
    /// Returns false when nothing moved (dropped in place, or cancelled).
    /// </summary>
    public bool EndDrag(IReadOnlyList<TorrentItemViewModel> dragged)
    {
        if (!_dragging)
        {
            return false;
        }

        _dragging = false;
        var shown = Torrents.Select(t => t.Id).ToList();
        if (SortDescending)
        {
            shown.Reverse();
        }

        bool moved = QueueOrder.ApplyDrag(_settings.Queue, shown, dragged.Select(t => t.Id).ToHashSet());
        if (moved)
        {
            _settings.Save();
        }

        Refresh();
        return moved;
    }

    /// <summary>
    /// After a change of the order: the download limit to offer when there is none, because without it the order does
    /// nothing. Offered once, then never again.
    /// </summary>
    public int? TakeLimitOffer()
    {
        if (_settings.OrderHintShown
            || QueueOrder.LimitToOffer(_snapshots, _settings.MaxActiveDownloads ?? 0, AppSettings.DefaultMaxActiveDownloads) is not { } limit)
        {
            return null;
        }

        _settings.OrderHintShown = true;
        _settings.Save();
        return limit;
    }

    public void SetDownloadLimit(int limit)
    {
        _settings.MaxActiveDownloads = limit;
        _settings.Save();
        Refresh();
    }

    // --- Labels ---

    public void SetLabel(IReadOnlyList<TorrentItemViewModel> items, string? label)
    {
        label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        if (label is not null && !_settings.Labels.Contains(label, StringComparer.CurrentCultureIgnoreCase))
        {
            _settings.Labels.Add(label);
            Labels.Add(new LabelItem(label, ColorOf(label)));
        }

        foreach (TorrentItemViewModel item in items)
        {
            if (label is null)
            {
                _settings.TorrentLabels.Remove(item.Id);
            }
            else
            {
                _settings.TorrentLabels[item.Id] = _settings.Labels.First(l => string.Equals(l, label, StringComparison.CurrentCultureIgnoreCase));
            }
        }

        _settings.Save();
        Refresh();
    }

    public void SetLabelColor(string label, string color)
    {
        _settings.LabelColors[label] = color;
        _settings.Save();
        if (Labels.FirstOrDefault(l => l.Name == label) is { } item)
        {
            item.Color = color;
        }

        Refresh();
    }

    /// <summary>A label's color; a label without one (new, or from before colors) gets the least used color.</summary>
    private string ColorOf(string label)
    {
        if (!_settings.LabelColors.TryGetValue(label, out string? color))
        {
            color = LabelColors.Next(_settings.LabelColors.Values);
            _settings.LabelColors[label] = color;
            _settings.Save();
        }

        return color;
    }

    public void DeleteLabel(string label)
    {
        _settings.Labels.Remove(label);
        _settings.LabelColors.Remove(label);
        foreach (string id in _settings.TorrentLabels.Where(p => p.Value == label).Select(p => p.Key).ToList())
        {
            _settings.TorrentLabels.Remove(id);
        }

        _settings.Save();
        if (Labels.FirstOrDefault(l => l.Name == label) is { } item)
        {
            Labels.Remove(item);
        }

        if (LabelFilter == label)
        {
            ShowFilter(TorrentFilter.All);
        }

        Refresh();
    }

    partial void OnFilterChanged(TorrentFilter value) => Refresh();

    partial void OnLabelFilterChanged(string? value) => Refresh();

    partial void OnSearchChanged(string value) => Refresh();

    partial void OnSortChanged(TorrentSort value) => SaveSort();

    partial void OnSortDescendingChanged(bool value) => SaveSort();

    private void SaveSort()
    {
        _settings.Sort = Sort;
        _settings.SortDescending = SortDescending;
        _settings.Save();
        Refresh();
    }

    private async Task InitializeCoreAsync()
    {
        try
        {
            await _engine.SetGeneralSeedingLimitAsync(_settings.SeedingLimit);
            await _engine.InitializeAsync();
        }
        catch (Exception e)
        {
            ErrorMessage = Strings.Format("Error_EngineStart", e.Message);
        }

        IsLoading = false;
        Refresh();
        _timer.Start();
    }

    private bool HasQueueLimit => _settings.MaxActiveDownloads > 0;

    /// <summary>With a queue, a new download waits for it to say when.</summary>
    private AddAs NewDownload => HasQueueLimit ? AddAs.Queued : AddAs.Started;

    /// <summary>A torrent the user starts by hand runs past the limit until it is done (see <see cref="DownloadQueue"/>).</summary>
    private void Force(string id, bool isComplete)
    {
        if (HasQueueLimit && !isComplete && !_settings.ForcedDownloads.Contains(id))
        {
            _settings.ForcedDownloads.Add(id);
        }
    }

    /// <summary>
    /// Starts queued torrents as slots free up and holds back the extra ones (Core/DownloadQueue). Runs after every
    /// refresh, so a finished, paused or removed download makes room within a second.
    /// </summary>
    private void RunQueue()
    {
        if (_runningQueue || IsLoading)
        {
            return;
        }

        // Done, gone, or the limit is off: nothing left to run past.
        var unfinished = _snapshots.Where(s => !s.IsComplete).Select(s => s.Id).ToHashSet();
        if (_settings.ForcedDownloads.RemoveAll(id => !HasQueueLimit || !unfinished.Contains(id)) > 0)
        {
            _settings.Save();
        }

        QueuePlan plan = DownloadQueue.Plan(
            _snapshots, _settings.Queue, _settings.MaxActiveDownloads ?? 0, _settings.ForcedDownloads.ToHashSet());
        if (!plan.IsEmpty)
        {
            _ = ApplyQueueAsync(plan);
        }
    }

    private async Task ApplyQueueAsync(QueuePlan plan)
    {
        _runningQueue = true;
        int actions = _userActions;
        try
        {
            // Lets the refresh that asked for this finish with its snapshots first.
            await Task.Yield();
            if (actions == _userActions)
            {
                await TorrentActionException.WhenAllAsync(_engine.QueueAsync(plan.Hold), _engine.StartAsync(plan.Start));
            }
        }
        catch (Exception e)
        {
            ErrorMessage = Describe(e);
        }
        finally
        {
            // Shows the result now instead of on the next tick; the queue itself runs again on that tick, so a start
            // that keeps failing cannot loop.
            Refresh();
            _runningQueue = false;
        }
    }

    private async Task RunAsync(Func<Task> action, [CallerMemberName] string name = "")
    {
        Log.Action(name);
        _userActions++;
        ErrorMessage = null;
        try
        {
            Task running = action();
            // The engine already shows what was asked for, while the torrents are still on their way there.
            Refresh();
            await running;
        }
        catch (Exception e)
        {
            ErrorMessage = Describe(e);
        }

        Refresh();
    }

    /// <summary>What went wrong, with the names of the torrents it went wrong for (the first few of them).</summary>
    private string Describe(Exception e)
    {
        const int Shown = 3;
        if (e is not TorrentActionException failed)
        {
            return e.Message;
        }

        var lines = failed.Failures.Take(Shown)
            .Select(f => _items.TryGetValue(f.Id, out TorrentItemViewModel? item) ? $"{item.Name}: {TextOf(f.Error)}" : TextOf(f.Error))
            .ToList();
        if (failed.Failures.Count > Shown)
        {
            lines.Add(Strings.Format("Error_MoreTorrents", failed.Failures.Count - Shown));
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static string TextOf(Exception e) => e is not FilesMoveException move ? e.Message : move.Problem switch
    {
        FilesMoveProblem.Other => move.Message,
        FilesMoveProblem.NotEnoughSpace when move.Needed > 0 =>
            Strings.Format("AddDialog_NotEnoughSpace", Formatting.Bytes(move.Free), Formatting.Bytes(move.Needed)),
        FilesMoveProblem.NotEnoughSpace => Strings.Get("FilesMove_DiskFull"),
        _ => Strings.Format("FilesMove_" + move.Problem, move.Path),
    };

    /// <summary>A new torrent should be visible: drop a view or search that would hide it.</summary>
    private void Reveal(string id)
    {
        Refresh();
        if (_items.TryGetValue(id, out TorrentItemViewModel? item) && !Torrents.Contains(item))
        {
            Search = "";
            ShowFilter(TorrentFilter.All);
        }
    }

    private void Refresh()
    {
        if (_engine is null)
        {
            return; // property callbacks during construction
        }

        if (UiThread.IsClosing)
        {
            return; // an action that finishes while Wintor quits: the engine and then the window are gone
        }

        _snapshots = _engine.GetSnapshots();
        UpdateQueue();

        var seen = new HashSet<string>();
        foreach (TorrentSnapshot snapshot in _snapshots)
        {
            seen.Add(snapshot.Id);
            if (!_items.TryGetValue(snapshot.Id, out TorrentItemViewModel? item))
            {
                item = new TorrentItemViewModel(snapshot.Id);
                _items[snapshot.Id] = item;
            }
            else if (_refreshedOnce && !item.IsComplete && snapshot.IsComplete && !_made.Remove(snapshot.Id) && !item.IsRechecking)
            {
                Completed?.Invoke(snapshot);
            }

            _settings.TorrentLabels.TryGetValue(snapshot.Id, out string? label);
            string? color = label is not null && _settings.LabelColors.TryGetValue(label, out string? c) ? c : null;
            item.Update(snapshot, _settings.Queue.IndexOf(snapshot.Id) + 1, label, color);
        }

        foreach (string gone in _items.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            _items.Remove(gone);
        }

        _refreshedOnce = !IsLoading;
        SyncVisible();
        UpdateCounts();
        RunQueue();
    }

    /// <summary>New torrents join the end of the user's order; removed ones leave it.</summary>
    private void UpdateQueue()
    {
        var ids = _snapshots.Select(s => s.Id).ToHashSet();
        bool changed = _settings.Queue.RemoveAll(id => !ids.Contains(id)) > 0;
        foreach (TorrentSnapshot s in _snapshots)
        {
            if (!_settings.Queue.Contains(s.Id))
            {
                _settings.Queue.Add(s.Id);
                changed = true;
            }
        }

        if (changed && !IsLoading)
        {
            _settings.Save();
        }
    }

    private bool InView(TorrentSnapshot s)
    {
        if (LabelFilter is not null)
        {
            return _settings.TorrentLabels.TryGetValue(s.Id, out string? label) && label == LabelFilter
                && TorrentQuery.MatchesSearch(s.Name, Search);
        }

        return TorrentQuery.Matches(s, Filter, Search);
    }

    /// <summary>Updates the visible list in place (moves, inserts, removes) so selection and scroll survive.</summary>
    private void SyncVisible()
    {
        if (_dragging)
        {
            return; // EndDrag catches up
        }

        List<TorrentItemViewModel> wanted = TorrentQuery.Sort(_snapshots.Where(InView).ToList(), Sort, SortDescending, _settings.Queue)
            .Select(s => _items[s.Id])
            .ToList();
        var wantedSet = wanted.ToHashSet();

        for (int i = Torrents.Count - 1; i >= 0; i--)
        {
            if (!wantedSet.Contains(Torrents[i]))
            {
                Torrents.RemoveAt(i);
            }
        }

        for (int i = 0; i < wanted.Count; i++)
        {
            int current = Torrents.IndexOf(wanted[i]);
            if (current == -1)
            {
                Torrents.Insert(i, wanted[i]);
            }
            else if (current != i)
            {
                Torrents.Move(current, i);
            }
        }
    }

    private void UpdateCounts()
    {
        AllCount = _snapshots.Count;
        DownloadingCount = _snapshots.Count(s => TorrentQuery.MatchesFilter(s, TorrentFilter.Downloading));
        CompletedCount = _snapshots.Count(s => TorrentQuery.MatchesFilter(s, TorrentFilter.Completed));
        PausedCount = _snapshots.Count(s => TorrentQuery.MatchesFilter(s, TorrentFilter.Paused));
        foreach (LabelItem label in Labels)
        {
            label.Count = _settings.TorrentLabels.Count(p => p.Value == label.Name);
        }

        long down = _snapshots.Sum(s => s.DownloadRate), up = _snapshots.Sum(s => s.UploadRate);
        TotalSpeedText = down + up > 0 ? $"↓ {Formatting.Rate(down)}   ↑ {Formatting.Rate(up)}" : "";
        int shown = Torrents.Count;
        string count = Strings.Format(shown == 1 ? "Summary_OneTorrent" : "Summary_Torrents", shown);
        SummaryText = _snapshots.Count == 0 ? "" : TotalSpeedText.Length > 0 ? $"{count} · {TotalSpeedText}" : count;

        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(IsNothingFound));
        OnPropertyChanged(nameof(HasVisibleTorrents));
        UpdatePlayPause();
    }
}
