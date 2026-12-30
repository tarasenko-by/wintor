using Wintor.App.ViewModels;
using Wintor.Core;
using Wintor.Core.Feeds;

namespace Wintor.App.Services;

/// <summary>
/// Puts torrents from feeds into the list: without a dialog, by the rules of the queue, with the folder and label of the
/// rule that wanted them. The user hears about them once per batch, not once per torrent.
/// </summary>
public sealed class FeedTarget(AppSettings settings, ITorrentEngine engine, TorrentsViewModel torrents, NotificationService notifications) : IFeedTarget
{
    private readonly Lock _lock = new();
    private List<string> _batch = [];

    public bool HasTorrent(string torrentId) => engine.HasTorrent(torrentId);

    /// <summary>
    /// Settings, labels and the list belong to the UI thread. An add that has begun is never abandoned, also when Wintor
    /// quits, or the feeds would not learn that it worked.
    /// </summary>
    public async Task<string> AddAsync(FeedTorrent torrent, CancellationToken cancellationToken)
    {
        var added = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        int taken = 0;
        using CancellationTokenRegistration cancel = cancellationToken.Register(() =>
        {
            if (Interlocked.Exchange(ref taken, 1) == 0)
            {
                added.TrySetCanceled(cancellationToken);
            }
        });
        UiThread.Post("feeds", async () =>
        {
            if (Interlocked.Exchange(ref taken, 1) != 0)
            {
                return;
            }

            try
            {
                added.TrySetResult(await AddHereAsync(torrent));
            }
            catch (Exception e)
            {
                added.TrySetException(e);
            }
        });
        return await added.Task.ConfigureAwait(false);
    }

    /// <summary>All that was due is added: one notification for the lot. From any thread.</summary>
    public void FinishBatch()
    {
        List<string> titles;
        lock (_lock)
        {
            (titles, _batch) = (_batch, []);
        }

        if (titles.Count > 0 && settings.NotifyWhenComplete && !UiThread.IsClosing)
        {
            notifications.ShowAddedFromFeeds(titles);
        }
    }

    private async Task<string> AddHereAsync(FeedTorrent torrent)
    {
        HashSet<string> before = engine.GetSnapshots().Select(t => t.Id).ToHashSet();
        string folder = torrent.SaveDirectory ?? settings.DownloadDirectory;
        AddAs addAs = torrent.AddPaused ? AddAs.Paused : settings.MaxActiveDownloads > 0 ? AddAs.Queued : AddAs.Started;
        string id = torrent.File is { } file
            ? await engine.AddTorrentFileAsync(file, folder, null, addAs)
            : await engine.AddMagnetAsync(torrent.MagnetLink!, folder, addAs);
        if (before.Contains(id))
        {
            return id; // the user's own: its folder, label and state stay
        }

        if (torrent.Label is { Length: > 0 } label)
        {
            torrents.SetLabel([new TorrentItemViewModel(id)], label);
        }

        // Only where the user chose that a corrected release takes the place of the first one. Its files stay.
        List<TorrentItemViewModel> replaced = torrent.Replaces.Where(old => old != id).Select(old => new TorrentItemViewModel(old)).ToList();
        if (replaced.Count > 0)
        {
            await torrents.RemoveAsync(replaced, deleteFiles: false);
        }

        if (!torrent.IsByHand)
        {
            lock (_lock)
            {
                _batch.Add(torrent.Title);
            }
        }

        return id;
    }
}
