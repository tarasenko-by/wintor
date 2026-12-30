using CommunityToolkit.Mvvm.ComponentModel;
using Wintor.App.Icons;
using Wintor.App.Services;
using Wintor.Core;

namespace Wintor.App.ViewModels;

/// <summary>One row of the torrent table. Updated in place from engine snapshots so the list does not flicker.</summary>
public partial class TorrentItemViewModel(string id) : ObservableObject
{
    public string Id { get; } = id;

    /// <summary>The latest engine state behind this row.</summary>
    public TorrentSnapshot? Snapshot { get; private set; }

    [ObservableProperty]
    public partial int QueueNumber { get; set; }

    [ObservableProperty]
    public partial string Name { get; set; } = "";

    [ObservableProperty]
    public partial string? Label { get; set; }

    [ObservableProperty]
    public partial bool HasLabel { get; set; }

    /// <summary>The label's color for the dot on its pill.</summary>
    [ObservableProperty]
    public partial Microsoft.UI.Xaml.Media.Brush? LabelBrush { get; set; }

    private string? _labelColor;

    [ObservableProperty]
    public partial TorrentStatus Status { get; set; }

    /// <summary>0–100 for the ProgressBar.</summary>
    [ObservableProperty]
    public partial double ProgressPercent { get; set; }

    [ObservableProperty]
    public partial string ProgressText { get; set; } = "";

    [ObservableProperty]
    public partial bool IsIndeterminate { get; set; }

    [ObservableProperty]
    public partial bool IsError { get; set; }

    // The progress bar's color tells the state at a glance: blue downloading, green finished and seeding,
    // grey when nothing moves (paused, stopped, error). One of the three is shown.
    [ObservableProperty]
    public partial bool ShowDownloadingBar { get; set; }

    [ObservableProperty]
    public partial bool ShowSeedingBar { get; set; }

    [ObservableProperty]
    public partial bool ShowInactiveBar { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = "";

    /// <summary>Drawn before <see cref="StatusText"/>, so the state reads at a glance and in a narrow column.</summary>
    [ObservableProperty]
    public partial HugeIconKind StatusIcon { get; set; }

    [ObservableProperty]
    public partial string SizeText { get; set; } = "";

    [ObservableProperty]
    public partial string DownText { get; set; } = "";

    [ObservableProperty]
    public partial string UpText { get; set; } = "";

    [ObservableProperty]
    public partial string TimeLeftText { get; set; } = "";

    [ObservableProperty]
    public partial string SeedsText { get; set; } = "";

    [ObservableProperty]
    public partial string PeersText { get; set; } = "";

    /// <summary>For screen readers: the whole row in one line.</summary>
    [ObservableProperty]
    public partial string AccessibleName { get; set; } = "";

    /// <summary>A paused torrent whose files are being checked or moved is still paused. Pausing a running one ends its check.</summary>
    public bool CanPause =>
        Status is not (TorrentStatus.Paused or TorrentStatus.Stopped or TorrentStatus.Stopping) && Snapshot?.FileWork is not { ThenRuns: false };

    /// <summary>Stopped, or waiting in the queue: resuming starts it now. A queued torrent can be paused too.</summary>
    public bool CanResume => !CanPause || IsQueued;

    /// <summary>The user asked for a check of its files (<see cref="ITorrentEngine.RecheckAsync"/>).</summary>
    public bool IsRechecking => Snapshot?.FileWork?.Kind == FileWorkKind.Check;

    /// <summary>Its files are going to another folder (<see cref="ITorrentEngine.MoveAsync"/>).</summary>
    public bool IsMoving => Snapshot?.FileWork?.Kind == FileWorkKind.Move;

    public bool IsMissingFiles => Snapshot?.Problem == TorrentProblem.FilesMissing;

    public bool HasMetadata => Snapshot?.HasMetadata == true;

    public bool IsQueued => Status == TorrentStatus.Queued;

    public bool IsComplete => Snapshot?.IsComplete == true;

    public string ContentPath => Snapshot?.ContentPath ?? "";

    public DownloadOrder Order => Snapshot?.Order ?? DownloadOrder.Default;

    /// <summary>The file "Play" opens, or null when nothing in the torrent plays (or its files are not known yet).</summary>
    public int? MediaFileIndex => Snapshot?.MediaFileIndex;

    public void Update(TorrentSnapshot s, int queueNumber, string? label, string? labelColor)
    {
        Snapshot = s;
        QueueNumber = queueNumber;
        Name = s.Name;
        Label = label;
        HasLabel = !string.IsNullOrEmpty(label);
        // A new brush only when the color changes, not on every refresh.
        if (labelColor != _labelColor || LabelBrush is null)
        {
            _labelColor = labelColor;
            LabelBrush = LabelColors.BrushOf(labelColor);
        }
        Status = s.Status;
        ProgressPercent = s.ShownProgress * 100;
        ProgressText = s.TotalSize > 0 ? Formatting.Percent(s.ShownProgress) : "";
        IsIndeterminate = s.Status is TorrentStatus.FetchingMetadata or TorrentStatus.Starting;
        IsError = s.Status == TorrentStatus.Error;

        bool active = s.Status is TorrentStatus.Downloading or TorrentStatus.Seeding or TorrentStatus.FetchingMetadata
            or TorrentStatus.Starting or TorrentStatus.Checking or TorrentStatus.Moving;
        ShowSeedingBar = active && s.IsComplete;
        ShowDownloadingBar = active && !s.IsComplete;
        ShowInactiveBar = !active;

        StatusText = s.Status switch
        {
            TorrentStatus.Error when s.Problem is not (TorrentProblem.None or TorrentProblem.Other) => Strings.Get("Problem_" + s.Problem),
            TorrentStatus.Error when s.ErrorMessage is not null => Strings.Format("Status_ErrorDetails", s.ErrorMessage),
            TorrentStatus.Checking when s.FileWork is { Progress: null } => Strings.Get("Status_CheckWaiting"),
            TorrentStatus.Moving when s.FileWork is { Progress: null } => Strings.Get("Status_MoveWaiting"),
            _ when s.IsSeedingLimitReached => Strings.Get("Status_SeedingLimit"),
            TorrentStatus.Stopped or TorrentStatus.Paused when s.IsComplete => Strings.Get("Status_Done"),
            _ => Strings.Get("Status_" + s.Status),
        };

        StatusIcon = StatusGroups.Of(s) switch
        {
            StatusGroup.Downloading => HugeIconKind.Download01,
            StatusGroup.Seeding => HugeIconKind.Upload01,
            StatusGroup.Queued => HugeIconKind.Clock01,
            StatusGroup.WaitingForNetwork => HugeIconKind.NoInternet,
            StatusGroup.Preparing => HugeIconKind.Loading03,
            StatusGroup.Paused => HugeIconKind.Pause,
            StatusGroup.Stopped => HugeIconKind.Stop,
            StatusGroup.Done => HugeIconKind.CheckmarkCircle01,
            _ => HugeIconKind.AlertCircle,
        };

        SizeText = s.TotalSize > 0 ? Formatting.Bytes(s.TotalSize) : "";
        bool transferring = s.Status is TorrentStatus.Downloading or TorrentStatus.Seeding;
        DownText = transferring && s.DownloadRate > 0 ? Formatting.Rate(s.DownloadRate) : "";
        UpText = transferring && s.UploadRate > 0 ? Formatting.Rate(s.UploadRate) : "";
        TimeLeftText = s.EstimatedTimeLeft is { } eta ? Formatting.Duration(eta) : s.IsComplete ? "" : s.Status == TorrentStatus.Downloading ? "∞" : "";
        SeedsText = transferring || s.Status == TorrentStatus.FetchingMetadata ? s.Seeds.ToString() : "";
        PeersText = transferring || s.Status == TorrentStatus.FetchingMetadata ? s.Leechers.ToString() : "";

        AccessibleName = string.Join(", ", new[] { Name, Label, StatusText, ProgressText, SizeText, DownText, UpText }
            .Where(p => !string.IsNullOrEmpty(p)));
        OnPropertyChanged(nameof(CanPause));
        OnPropertyChanged(nameof(CanResume));
        OnPropertyChanged(nameof(IsQueued));
    }
}
