using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using MonoTorrent.Client;
using MonoTorrent.Trackers;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// Trackers the user added or removed. MonoTorrent reads a torrent's trackers from its .torrent at every launch, so the
/// changes are kept here and made again. Addresses may hold a personal key: they never go into the log, not even inside
/// an exception.
/// </summary>
public sealed partial class MonoTorrentEngine
{
    // MonoTorrent asks a tracker again only when its interval is over, except for one tracker by hand, and then it drops
    // the peers it gets.
    private static readonly PropertyInfo? SinceLastAnnounce = Settable(nameof(TrackerTier.TimeSinceLastAnnounce), typeof(TimeSpan));
    private static readonly PropertyInfo? ActiveTracker = Settable("ActiveTrackerIndex", typeof(int));

    private readonly SemaphoreSlim _trackersLock = new(1, 1);
    private Dictionary<string, TrackerChanges> _trackerChanges = [];

    internal static bool CanAskTrackersAgain => SinceLastAnnounce is not null && ActiveTracker is not null;

    private string TrackersPath => Path.Combine(_options.DataDirectory, "trackers.json");

    public async Task AddTrackersAsync(string id, IReadOnlyCollection<string> urls)
    {
        TorrentManager manager = Get(id);
        ThrowIfPrivate(manager);
        if (urls.Any(u => !TrackerList.IsTracker(u)))
        {
            // Without the address: this text may end up in a log.
            throw new ArgumentException("Not a tracker address.", nameof(urls));
        }

        await ChangeTrackersAsync(id, async changes =>
        {
            foreach (string url in urls)
            {
                await AddTrackerAsync(manager, url);
                changes.Removed.RemoveAll(u => IsSameTracker(u, url));
                if (!changes.Added.Any(u => IsSameTracker(u, url)))
                {
                    changes.Added.Add(url);
                }
            }
        });

        if (!manager.HasMetadata)
        {
            _ = KeepPrivateAsync(id, manager);
        }

        // Only the new ones: for the others it is too early.
        _ = AnnounceAsync(manager);
    }

    public async Task RemoveTrackerAsync(string id, string url)
    {
        TorrentManager manager = Get(id);
        ThrowIfPrivate(manager);
        await ChangeTrackersAsync(id, async changes =>
        {
            await RemoveTrackerAsync(manager, url);
            changes.Added.RemoveAll(u => IsSameTracker(u, url));
            if (!changes.Removed.Any(u => IsSameTracker(u, url)))
            {
                changes.Removed.Add(url);
            }
        });
    }

    public Task ReannounceAsync(string id)
    {
        TorrentManager manager = Get(id);
        foreach (TrackerTier tier in manager.TrackerManager.Tiers)
        {
            SinceLastAnnounce?.SetValue(tier, TimeSpan.FromDays(1));
        }

        return AnnounceAsync(manager);
    }

    /// <summary>Asks the trackers whose time has come. One that does not answer is shown as such and is no error here.</summary>
    private async Task AnnounceAsync(TorrentManager manager)
    {
        if (manager.State is not (TorrentState.Downloading or TorrentState.Seeding or TorrentState.Metadata))
        {
            return; // it asks them when it starts
        }

        try
        {
            await manager.TrackerManager.AnnounceAsync(CancellationToken.None);
        }
        catch (Exception e)
        {
            Log?.Invoke($"Trackers could not be asked ({e.GetType().Name}).", null);
        }
    }

    private static void ThrowIfPrivate(TorrentManager manager)
    {
        if (manager.Torrent?.IsPrivate == true)
        {
            throw new InvalidOperationException("The trackers of a private torrent cannot be changed.");
        }
    }

    private static async Task AddTrackerAsync(TorrentManager manager, string url)
    {
        if (!TrackersOf(manager).Any(t => IsSameTracker(t.Uri.OriginalString, url)))
        {
            await manager.TrackerManager.AddTrackerAsync(new Uri(url));
        }
    }

    private static async Task RemoveTrackerAsync(TorrentManager manager, string url)
    {
        // The same address can be in several tiers.
        foreach (ITracker tracker in TrackersOf(manager).Where(t => IsSameTracker(t.Uri.OriginalString, url)).ToList())
        {
            await manager.TrackerManager.RemoveTrackerAsync(tracker);
        }

        foreach (TrackerTier tier in manager.TrackerManager.Tiers)
        {
            // MonoTorrent may leave the tier pointing past its last tracker, and then asks none of the torrent's trackers.
            if (ActiveTracker?.GetValue(tier) is int active && active >= tier.Trackers.Count)
            {
                ActiveTracker.SetValue(tier, 0);
            }
        }
    }

    private static IEnumerable<ITracker> TrackersOf(TorrentManager manager) =>
        manager.TrackerManager.Tiers.SelectMany(t => t.Trackers);

    // Host names have no case; the rest, with the key, has.
    private static bool IsSameTracker(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out Uri? x) && Uri.TryCreate(b, UriKind.Absolute, out Uri? y) && x.AbsoluteUri == y.AbsoluteUri;

    /// <summary>
    /// Whether a magnet link's torrent is private shows only when its files are known. Trackers added until then are
    /// taken out again.
    /// </summary>
    private async Task KeepPrivateAsync(string id, TorrentManager manager)
    {
        try
        {
            await manager.WaitForMetadataAsync();
            if (manager.Torrent?.IsPrivate == true)
            {
                await UndoTrackerChangesAsync(id, manager);
            }
        }
        catch (Exception e)
        {
            Log?.Invoke($"Trackers could not be taken back ({e.GetType().Name}).", null);
        }
    }

    private async Task UndoTrackerChangesAsync(string id, TorrentManager manager)
    {
        await _trackersLock.WaitAsync();
        try
        {
            if (_trackerChanges.Remove(id, out TrackerChanges? changes))
            {
                if (!manager.TrackerManager.Private)
                {
                    foreach (string url in changes.Added)
                    {
                        await RemoveTrackerAsync(manager, url);
                    }

                    foreach (string url in changes.Removed)
                    {
                        await AddTrackerAsync(manager, url);
                    }
                }

                await SaveTrackersAsync();
            }
        }
        finally
        {
            _trackersLock.Release();
        }
    }

    private async Task ChangeTrackersAsync(string id, Func<TrackerChanges, Task> change)
    {
        await _trackersLock.WaitAsync();
        try
        {
            if (!_trackerChanges.TryGetValue(id, out TrackerChanges? changes))
            {
                _trackerChanges[id] = changes = new TrackerChanges([], []);
            }

            await change(changes);
            await SaveTrackersAsync();
        }
        finally
        {
            _trackersLock.Release();
        }
    }

    private async Task ForgetTrackersAsync(Func<string, bool> isGone)
    {
        await _trackersLock.WaitAsync();
        try
        {
            if (_trackerChanges.Keys.Where(isGone).ToList() is { Count: > 0 } gone)
            {
                gone.ForEach(id => _trackerChanges.Remove(id));
                await SaveTrackersAsync();
            }
        }
        finally
        {
            _trackersLock.Release();
        }
    }

    /// <summary>At launch, before any torrent starts and asks its trackers.</summary>
    private async Task RestoreTrackersAsync()
    {
        await LoadTrackersAsync();
        foreach ((string id, TrackerChanges changes) in _trackerChanges.ToArray())
        {
            if (Managers().FirstOrDefault(m => IdOf(m) == id) is not { } manager)
            {
                continue;
            }

            if (manager.Torrent?.IsPrivate == true)
            {
                await UndoTrackerChangesAsync(id, manager);
                continue;
            }

            foreach (string url in changes.Removed)
            {
                await RemoveTrackerAsync(manager, url);
            }

            foreach (string url in changes.Added)
            {
                await AddTrackerAsync(manager, url);
            }

            if (!manager.HasMetadata)
            {
                _ = KeepPrivateAsync(id, manager);
            }
        }
    }

    private async Task LoadTrackersAsync()
    {
        if (!File.Exists(TrackersPath))
        {
            return;
        }

        try
        {
            await using FileStream file = File.OpenRead(TrackersPath);
            Dictionary<string, TrackerChanges> saved =
                await JsonSerializer.DeserializeAsync(file, TrackersJsonContext.Default.DictionaryStringTrackerChanges) ?? [];
            _trackerChanges = saved.ToDictionary(p => p.Key, p => new TrackerChanges(Valid(p.Value?.Added), Valid(p.Value?.Removed)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Log?.Invoke($"The list of changed trackers could not be read ({e.GetType().Name}).", null);
        }

        static List<string> Valid(List<string>? urls) => [.. (urls ?? []).Where(u => u is not null && TrackerList.IsTracker(u))];
    }

    /// <summary>Writes the list whole: a crash leaves the earlier one or this one. For the holder of the lock.</summary>
    private async Task SaveTrackersAsync()
    {
        string path = TrackersPath + ".new";
        await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(file, _trackerChanges, TrackersJsonContext.Default.DictionaryStringTrackerChanges);
            file.Flush(flushToDisk: true);
        }

        File.Move(path, TrackersPath, overwrite: true);
    }

    private static PropertyInfo? Settable(string name, Type type) =>
        typeof(TrackerTier).GetProperty(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic) is { CanWrite: true } property
            && property.PropertyType == type ? property : null;
}

/// <summary>What the user changed about a torrent's own trackers.</summary>
internal sealed record TrackerChanges(List<string> Added, List<string> Removed);

[JsonSerializable(typeof(Dictionary<string, TrackerChanges>))]
[JsonSourceGenerationOptions(WriteIndented = true)]
internal sealed partial class TrackersJsonContext : JsonSerializerContext;
