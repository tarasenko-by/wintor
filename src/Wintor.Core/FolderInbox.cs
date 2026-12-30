namespace Wintor.Core;

/// <summary>A .torrent file as the folder's listing shows it.</summary>
public sealed record FolderFile(string Name, long Length, DateTime ModifiedUtc);

/// <summary>
/// A file in the watched folder that is dealt with: added, left alone on purpose, or no torrent at all
/// (<see cref="IsBad"/>). Saved with the settings, so a restart does not add it again.
/// </summary>
/// <param name="Hash">Of the file's content; empty when it could not be read.</param>
public sealed record HandledFile(string Name, long Length, DateTime ModifiedUtc, string Hash, bool IsBad = false);

/// <summary>
/// Which files of the watched folder are to be added now. The files stay where they are, so Wintor remembers the ones it
/// has seen, for as long as they lie there: a torrent the user removed does not come back, and the same file dropped in
/// again later is added again. Reads nothing itself; the times are any clock that only runs forward.
/// </summary>
public sealed class FolderInbox(List<HandledFile> handled)
{
    /// <summary>A file still being copied keeps changing: it has to stay the same this long.</summary>
    public static readonly TimeSpan Settle = TimeSpan.FromSeconds(2);

    /// <summary>Not a torrent, but maybe only half of one: how long it is tried again before giving up on it.</summary>
    public static readonly TimeSpan Doubt = TimeSpan.FromSeconds(30);

    /// <summary>The torrent could not be added (say, the download folder's disk is gone): the next try.</summary>
    public static readonly TimeSpan Retry = TimeSpan.FromSeconds(30);

    private readonly Dictionary<string, Pending> _pending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Files that are no torrents, as long as they lie there.</summary>
    public IEnumerable<string> BadFiles => handled.Where(h => h.IsBad).Select(h => h.Name);

    /// <summary>Some file is waiting for its turn: look again soon.</summary>
    public bool NeedsLook(TimeSpan now) => _pending.Values.Any(p => p.NotBefore <= now);

    /// <summary>
    /// The folder's current files. Only for a listing that succeeded: a network folder that is away for a while must not
    /// look like an empty one. True when a remembered file is gone, which is worth saving.
    /// </summary>
    public bool Update(IReadOnlyCollection<FolderFile> listing, TimeSpan now)
    {
        var names = listing.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int gone = handled.RemoveAll(h => !names.Contains(h.Name));

        // A browser puts an empty file in place first and fills it when the download is done.
        Dictionary<string, FolderFile> open = listing.Where(f => f.Length > 0 && !IsHandled(f))
            .ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        foreach (string name in _pending.Keys.Where(n => !open.ContainsKey(n)).ToList())
        {
            _pending.Remove(name);
        }

        foreach (FolderFile file in open.Values)
        {
            if (!_pending.TryGetValue(file.Name, out Pending? pending) || pending.File != file)
            {
                _pending[file.Name] = new Pending(file, now) { NotBefore = now + Settle };
            }
        }

        return gone > 0;
    }

    /// <summary>The files to try now, oldest first, so that the queue has them in the order they came.</summary>
    public IReadOnlyList<FolderFile> Ready(TimeSpan now) =>
        [.. _pending.Values.Where(p => p.NotBefore <= now).Select(p => p.File)
            .OrderBy(f => f.ModifiedUtc).ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>A copy or a renamed file: this content was dealt with already.</summary>
    public bool IsKnown(string hash) => handled.Any(h => !h.IsBad && h.Hash.Length > 0 && h.Hash == hash);

    /// <summary>Added, or not to be added.</summary>
    public void Done(FolderFile file, string hash) => Remember(file, hash, isBad: false);

    /// <summary>The content is no torrent. True when Wintor gives up on it (until the file changes); report it then.</summary>
    public bool NotATorrent(FolderFile file, string hash, TimeSpan now)
    {
        if (_pending.TryGetValue(file.Name, out Pending? pending) && now - pending.Since < Doubt)
        {
            return false;
        }

        Remember(file, hash, isBad: true);
        return true;
    }

    /// <summary>A good torrent that could not be added now. True the first time, when it is worth reporting.</summary>
    public bool CouldNotAdd(FolderFile file, TimeSpan now)
    {
        if (!_pending.TryGetValue(file.Name, out Pending? pending))
        {
            return false;
        }

        bool first = !pending.IsReported;
        pending.IsReported = true;
        pending.NotBefore = now + Retry;
        return first;
    }

    /// <summary>Files of a listing that Wintor has not dealt with yet.</summary>
    public IReadOnlyList<FolderFile> Unknown(IEnumerable<FolderFile> listing) => [.. listing.Where(f => !IsHandled(f))];

    private bool IsHandled(FolderFile file) => handled.Any(h =>
        h.Length == file.Length && h.ModifiedUtc == file.ModifiedUtc && string.Equals(h.Name, file.Name, StringComparison.OrdinalIgnoreCase));

    private void Remember(FolderFile file, string hash, bool isBad)
    {
        _pending.Remove(file.Name);
        handled.RemoveAll(h => string.Equals(h.Name, file.Name, StringComparison.OrdinalIgnoreCase));
        handled.Add(new HandledFile(file.Name, file.Length, file.ModifiedUtc, hash, isBad));
    }

    private sealed class Pending(FolderFile file, TimeSpan since)
    {
        public FolderFile File => file;

        /// <summary>When it was first seen like this.</summary>
        public TimeSpan Since => since;

        public TimeSpan NotBefore { get; set; }

        public bool IsReported { get; set; }
    }
}
