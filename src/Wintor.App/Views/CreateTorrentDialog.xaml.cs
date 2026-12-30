using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core;

namespace Wintor.App.Views;

/// <summary>
/// Makes a .torrent of a file or folder: what to share, trackers, where to save; then the progress, and what became of it.
/// All in one dialog, so Cancel while the files are read comes back to what was typed.
/// </summary>
public sealed partial class CreateTorrentDialog : ContentDialog
{
    private readonly ITorrentCreator _creator = App.Services.GetRequiredService<ITorrentCreator>();
    private readonly TorrentsViewModel _torrents = App.Services.GetRequiredService<TorrentsViewModel>();
    private readonly WatchFolderService _watchFolder = App.Services.GetRequiredService<WatchFolderService>();
    private readonly UiTimer _timer;

    private string? _savePath;
    private bool _savePathChosen;
    private CancellationTokenSource? _working;
    private bool _isDone;

    // Written by the threads that read the files, shown by the timer.
    private double _progress;

    public CreateTorrentDialog()
    {
        InitializeComponent();
        _timer = new UiTimer("create", TimeSpan.FromMilliseconds(100), ShowProgress);
        Loaded += (_, _) => SourceBox.Focus(FocusState.Programmatic);
        UiThread.Closing += Cancel;
        Closed += (_, _) =>
        {
            UiThread.Closing -= Cancel;
            _timer.Dispose();
        };
    }

    // "Copy as path" in Explorer adds quotes.
    private string Source => SourceBox.Text.Trim().Trim('"');

    private void SourceBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_savePathChosen)
        {
            ShowSavePath(Path.IsPathFullyQualified(Source) ? TorrentCreateRequest.DefaultTorrentPath(Source) : null);
        }

        Validate();
    }

    private void Trackers_Changed(object sender, RoutedEventArgs e) => Validate();

    private async void PickFile_Click(object sender, RoutedEventArgs e) => SourceBox.Text = await Shell.PickFileAsync() ?? SourceBox.Text;

    private async void PickFolder_Click(object sender, RoutedEventArgs e) => SourceBox.Text = await Shell.PickFolderAsync() ?? SourceBox.Text;

    private async void ChangeSave_Click(object sender, RoutedEventArgs e)
    {
        if (_savePath is { } suggested && await Shell.PickTorrentToSaveAsync(suggested) is { } picked)
        {
            _savePathChosen = true;
            ShowSavePath(picked);
            Validate();
        }
    }

    private void ShowSavePath(string? path)
    {
        _savePath = path;
        SaveText.Text = path ?? "—";
        ToolTipService.SetToolTip(SaveText, path);
        ChangeSaveButton.IsEnabled = path is not null;
    }

    /// <summary>A change takes back what was wrong. Trackers are judged on Create: an address half typed is no mistake.</summary>
    private void Validate()
    {
        ShowProblem(null);
        IsPrimaryButtonEnabled = _savePath is not null;
    }

    private void ShowProblem(string? text)
    {
        Problem.Message = text ?? "";
        Problem.IsOpen = text is not null;
        Problem.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible; // closed, it still takes its spacing
        if (text is not null)
        {
            Problem.UpdateLayout(); // it has only just opened: without a place there is nothing to scroll to
            Problem.StartBringIntoView();
        }
    }

    private async void Create_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_isDone)
        {
            Shell.OpenFolder(Path.GetDirectoryName(_savePath)!);
            return;
        }

        args.Cancel = true; // the dialog stays for the progress
        if (_working is not null || _savePath is null)
        {
            return;
        }

        IReadOnlyList<IReadOnlyList<string>> trackers = TrackerList.Parse(TrackersBox.Text, out string? bad);
        if (bad is not null || (PrivateBox.IsChecked == true && trackers.Count == 0))
        {
            TrackersBox.Focus(FocusState.Programmatic);
            ShowProblem(bad is not null ? Strings.Format("CreateDialog_BadTracker", bad) : Strings.Get("CreateDialog_PrivateNeedsTracker"));
            return;
        }

        // A name the user picked themselves may replace a file: the picker has asked. A suggested one must not.
        string target = _savePathChosen ? _savePath : TorrentCreateRequest.FreePath(_savePath, File.Exists);
        var request = new TorrentCreateRequest(Source, target)
        {
            Trackers = trackers,
            IsPrivate = PrivateBox.IsChecked == true,
            Comment = CommentBox.Text,
        };
        using var working = new CancellationTokenSource();
        _working = working;
        ShowWorking(true);
        try
        {
            string folder = await _creator.CreateAsync(request, p => Volatile.Write(ref _progress, p), working.Token);
            _watchFolder.Leave(target);
            string? note = SeedBox.IsChecked == true && !UiThread.IsClosing ? await SeedAsync(target, folder) : null;
            _working = null;
            ShowDone(target, note);
        }
        catch (OperationCanceledException)
        {
            Back(null);
        }
        catch (TorrentCreateException ex)
        {
            Back(Strings.Get("CreateDialog_" + ex.Problem));
        }
        catch (Exception ex)
        {
            Log.Write("create", "A torrent was not created", ex);
            Back(Strings.Format("CreateDialog_Failed", ex.Message));
        }

        void Back(string? problem)
        {
            _working = null;
            if (!UiThread.IsClosing)
            {
                ShowWorking(false);
                ShowProblem(problem);
            }
        }
    }

    private async Task<string> SeedAsync(string torrent, string folder)
    {
        try
        {
            await _torrents.SeedAsync(torrent, folder);
            return Strings.Get("CreateDialog_Seeding");
        }
        catch (Exception ex)
        {
            Log.Write("create", "A new torrent was not added", ex);
            return Strings.Format("CreateDialog_SeedFailed", ex.Message);
        }
    }

    private void ShowWorking(bool on)
    {
        Volatile.Write(ref _progress, 0);
        Progress.Value = 0;
        ShowProgress();
        WorkingName.Text = Path.GetFileName(Path.TrimEndingDirectorySeparator(Source));
        Form.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        Working.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        IsPrimaryButtonEnabled = !on;
        if (on)
        {
            _timer.Start();
        }
        else
        {
            _timer.Stop();
        }
    }

    private void ShowProgress()
    {
        // The threads report out of order: the bar must not step back.
        Progress.Value = Math.Max(Progress.Value, Volatile.Read(ref _progress));
        ProgressText.Text = Strings.Format("CreateDialog_Working", Formatting.Percent(Progress.Value));
    }

    private void ShowDone(string path, string? note)
    {
        if (UiThread.IsClosing)
        {
            return;
        }

        _isDone = true;
        _timer.Stop();
        _savePath = path;
        Title = Strings.Get("CreateDialog_Done");
        DonePath.Text = path;
        DoneNote.Text = note ?? "";
        DoneNote.Visibility = note is null ? Visibility.Collapsed : Visibility.Visible;
        Working.Visibility = Visibility.Collapsed;
        Done.Visibility = Visibility.Visible;
        PrimaryButtonText = Strings.Get("Notification_OpenFolder");
        CloseButtonText = Strings.Get("WhatsNew_Close");
        IsPrimaryButtonEnabled = true;
    }

    /// <summary>Cancel and Esc while the files are read stop that and come back to the form; the next one closes.</summary>
    private void Dialog_Closing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_working is not null && !UiThread.IsClosing)
        {
            args.Cancel = true;
            Cancel();
        }
    }

    private void Cancel() => _working?.Cancel();
}
