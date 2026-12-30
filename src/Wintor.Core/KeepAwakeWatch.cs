namespace Wintor.Core;

/// <summary>
/// Decides when the PC must not go to sleep by itself: while torrents download, or while "When done" still has something
/// to wait for. The app asks Windows (Services/KeepAwakeService); the times are any clock that only runs forward and
/// keeps running while the PC sleeps.
/// </summary>
public sealed class KeepAwakeWatch
{
    /// <summary>
    /// How long nothing may arrive before the PC is let go: a torrent nobody seeds any more would keep it on for good.
    /// Long enough for a new download to find peers, and for one whose only seed drops out for a while.
    /// </summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(30);

    /// <summary>After <see cref="LetSleep"/>: the PC needs a moment to go to sleep, and it was asked to.</summary>
    public static readonly TimeSpan Quiet = TimeSpan.FromMinutes(2);

    // The app calls every few seconds; a gap this long means that the PC slept.
    private static readonly TimeSpan Gap = TimeSpan.FromMinutes(1);

    private HashSet<string> _waitedFor = [];
    private TimeSpan _lastProgress;
    private TimeSpan _lastCheck;
    private TimeSpan? _quietUntil;

    /// <summary>"When done" counts down: the PC falling asleep now would leave it neither done nor cancelled.</summary>
    public bool IsCountingDown { get; set; }

    /// <summary>The PC is about to be put to sleep on purpose: do not hold it awake for a while.</summary>
    public void LetSleep(TimeSpan now) => _quietUntil = now + Quiet;

    /// <summary>Call every few seconds: whether the PC has to stay awake.</summary>
    public bool Check(IReadOnlyList<TorrentSnapshot> torrents, WhenDoneRule rule, TimeSpan now)
    {
        // "When everything finishes" waits for the seeding ones too.
        bool seedingCounts = !rule.IsOff && rule.Condition == WhenDoneCondition.AllFinished;
        List<TorrentSnapshot> waitedFor =
            torrents.Where(t => WhenDoneWatch.IsDownloading(t) || (seedingCounts && WhenDoneWatch.IsSeeding(t))).ToList();

        // Something new to wait for, or a PC that has just woken up, starts the patience over.
        bool progress = now - _lastCheck > Gap
            || waitedFor.Any(t => !_waitedFor.Contains(t.Id) || MakesProgress(t));
        _waitedFor = waitedFor.Select(t => t.Id).ToHashSet();
        _lastCheck = now;
        if (progress)
        {
            _lastProgress = now;
        }

        if (now < _quietUntil)
        {
            return false;
        }

        return IsCountingDown || (waitedFor.Count > 0 && now - _lastProgress < Patience);
    }

    private static bool MakesProgress(TorrentSnapshot t) =>
        t.Status is TorrentStatus.Checking or TorrentStatus.Moving || t.DownloadRate > 0 || (t.IsComplete && t.UploadRate > 0);
}
