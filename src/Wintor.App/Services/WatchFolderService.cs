using System.Security.Cryptography;
using Wintor.App.ViewModels;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// Adds the .torrent files that appear in a folder of the user's choice, without a dialog, to the download folder and by
/// the rules of the queue (what counts as new: <see cref="FolderInbox"/>). Windows' change notifications only make it
/// quicker: they are lost on many network folders, so the folder is also listed every half minute.
/// </summary>
public sealed class WatchFolderService
{
    private static readonly TimeSpan ListEvery = TimeSpan.FromSeconds(30);

    private readonly AppSettings _settings;
    private readonly ITorrentEngine _engine;
    private readonly TorrentsViewModel _torrents;
    private readonly UiTimer _timer;

    private FolderInbox _inbox;
    private FileSystemWatcher? _watcher;
    private volatile bool _changed;
    private TimeSpan? _lastListing;
    private bool _looking;
    private Task _adding = Task.CompletedTask;

    public WatchFolderService(AppSettings settings, ITorrentEngine engine, TorrentsViewModel torrents)
    {
        _settings = settings;
        _engine = engine;
        _torrents = torrents;
        _inbox = new FolderInbox(settings.WatchedFiles);
        // Created on the UI thread, so the timer ticks there too.
        _timer = new UiTimer("watchfolder", TimeSpan.FromSeconds(2), () => _ = LookAsync());
    }

    /// <summary>The folder went away or came back, or a file turned out to be no torrent. On the UI thread.</summary>
    public event Action? Changed;

    public bool IsOn => _settings.WatchFolderIsOn && _settings.WatchFolder.Length > 0;

    /// <summary>The folder does not answer: deleted, or its disk or network is away.</summary>
    public bool IsMissing { get; private set; }

    public IReadOnlyList<string> BadFiles => IsOn ? [.. _inbox.BadFiles] : [];

    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Once the engine has loaded its torrents: adding before that would lose them.</summary>
    public void Start()
    {
        if (IsOn)
        {
            _timer.Start();
        }
    }

    /// <summary>Quitting: the add under way is finished, the rest waits for the next start.</summary>
    public async Task StopAsync()
    {
        _timer.Stop();
        DropWatcher();
        try
        {
            await _adding;
        }
        catch (Exception)
        {
            // Reported where it was started, or not worth it any more.
        }
    }

    /// <summary>Files lying in <paramref name="folder"/> that Wintor has not dealt with; empty when it does not answer.</summary>
    public async Task<IReadOnlyList<FolderFile>> FindNewAsync(string folder)
    {
        IReadOnlyList<FolderFile> files = await Task.Run(() => List(folder)) ?? [];
        return IsSameFolder(folder) ? _inbox.Unknown(files) : files;
    }

    /// <summary>
    /// Watches <paramref name="folder"/> from now on. The files in <paramref name="leave"/> were there before and are not
    /// to be added.
    /// </summary>
    public async Task TurnOnAsync(string folder, IReadOnlyList<FolderFile> leave)
    {
        List<(FolderFile File, string Hash)> left = await Task.Run(() => leave.Select(f => (f, HashOf(Path.Combine(folder, f.Name)) ?? "")).ToList());
        if (!IsSameFolder(folder))
        {
            _settings.WatchedFiles.Clear();
            _inbox = new FolderInbox(_settings.WatchedFiles);
        }

        foreach ((FolderFile file, string hash) in left)
        {
            _inbox.Done(file, hash);
        }

        _settings.WatchFolder = folder;
        _settings.WatchFolderIsOn = true;
        _settings.Save();
        Restart();
        _timer.Start();
    }

    /// <summary>
    /// A .torrent Wintor itself has just written: in the watched folder it would be added, and its files downloaded.
    /// </summary>
    public void Leave(string path)
    {
        if (IsOn && IsSameFolder(Path.GetDirectoryName(path) ?? "") && HashOf(path) is { } hash)
        {
            var file = new FileInfo(path);
            _inbox.Done(new FolderFile(file.Name, file.Length, file.LastWriteTimeUtc), hash);
            _settings.Save();
        }
    }

    public void TurnOff()
    {
        _settings.WatchFolderIsOn = false;
        _settings.Save();
        _timer.Stop();
        Restart();
    }

    private void Restart()
    {
        DropWatcher();
        _lastListing = null;
        IsMissing = false;
        Changed?.Invoke();
    }

    private bool IsSameFolder(string folder) => string.Equals(folder, _settings.WatchFolder, StringComparison.OrdinalIgnoreCase);

    private async Task LookAsync()
    {
        if (_looking || !(_changed || _lastListing is not { } last || Now - last >= ListEvery || _inbox.NeedsLook(Now)))
        {
            return;
        }

        _looking = true;
        try
        {
            FolderInbox inbox = _inbox;
            string folder = _settings.WatchFolder;
            _changed = false;
            // Off the UI thread: a network folder can take its time.
            IReadOnlyList<FolderFile>? files = await Task.Run(() => List(folder));
            if (!IsCurrent(inbox))
            {
                return;
            }

            _lastListing = Now;
            if (IsMissing != files is null)
            {
                IsMissing = files is null;
                Changed?.Invoke();
            }

            if (files is null)
            {
                DropWatcher();
                return;
            }

            Watch(folder);
            if (inbox.Update(files, Now))
            {
                _settings.Save();
                Changed?.Invoke();
            }

            await AddAsync(inbox, folder);
        }
        catch (Exception ex)
        {
            Log.Write("watchfolder", "Could not look at the watched folder", ex);
        }
        finally
        {
            _looking = false;
        }
    }

    private async Task AddAsync(FolderInbox inbox, string folder)
    {
        var bad = new List<string>();
        string? error = null;
        foreach (FolderFile file in inbox.Ready(Now))
        {
            string path = Path.Combine(folder, file.Name);
            string? hash = await Task.Run(() => HashOf(path));
            if (!IsCurrent(inbox))
            {
                return;
            }

            if (hash is null)
            {
                continue; // still open for writing somewhere, or just gone: the next look tells
            }

            if (inbox.IsKnown(hash) || IsDownloadedFile(path))
            {
                Done();
                continue;
            }

            try
            {
                await _engine.ReadTorrentFileAsync(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            catch (Exception)
            {
                if (IsCurrent(inbox) && inbox.NotATorrent(file, hash, Now))
                {
                    _settings.Save();
                    bad.Add(file.Name);
                }

                continue;
            }

            if (!IsCurrent(inbox))
            {
                return;
            }

            try
            {
                Task adding = _torrents.AddQuietlyAsync(path);
                _adding = adding;
                await adding;
                Done(); // also when the user has just turned the folder off: it is in the list now
            }
            catch (Exception ex)
            {
                Log.Write("watchfolder", "A torrent from the watched folder was not added", ex);
                if (inbox.CouldNotAdd(file, Now))
                {
                    error = Strings.Format("WatchFolder_AddFailed", file.Name, ex.Message);
                }
            }

            void Done()
            {
                inbox.Done(file, hash);
                _settings.Save();
            }
        }

        if (bad.Count > 0)
        {
            error = DescribeBad(bad);
            Changed?.Invoke();
        }

        if (error is not null)
        {
            _torrents.ErrorMessage = error;
        }
    }

    /// <summary>"Damaged or not a torrent: a.torrent, b.torrent…"</summary>
    public static string DescribeBad(IReadOnlyList<string> files) =>
        Strings.Format("WatchFolder_Bad", string.Join(", ", files.Take(3)) + (files.Count > 3 ? "…" : ""));

    /// <summary>
    /// The watched folder is often the download folder, too: what a torrent itself brings must not be added, or anyone
    /// could make Wintor download more than the user asked for.
    /// </summary>
    private bool IsDownloadedFile(string path) => _engine.GetSnapshots().Any(t =>
        string.Equals(Path.Combine(t.SavePath, t.Name), path, StringComparison.OrdinalIgnoreCase));

    private bool IsCurrent(FolderInbox inbox) => IsOn && inbox == _inbox && !UiThread.IsClosing;

    private void Watch(string folder)
    {
        if (_watcher is not null)
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(folder, "*.torrent");
            // These come on another thread; the timer picks the flag up.
            watcher.Created += (_, _) => _changed = true;
            watcher.Changed += (_, _) => _changed = true;
            watcher.Renamed += (_, _) => _changed = true;
            watcher.Error += (_, _) => _changed = true; // too many at once, or the folder is gone
            watcher.EnableRaisingEvents = true;
            _watcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            // This folder does not tell (some network shares): the regular listing has to do.
        }
    }

    private void DropWatcher()
    {
        _watcher?.Dispose();
        _watcher = null;
    }

    /// <summary>The .torrent files right in the folder, or null when it does not answer.</summary>
    private static IReadOnlyList<FolderFile>? List(string folder)
    {
        try
        {
            return [.. new DirectoryInfo(folder).EnumerateFiles("*.torrent").Where(f => TorrentInput.IsTorrentFile(f.Name))
                .Select(f => new FolderFile(f.Name, f.Length, f.LastWriteTimeUtc))];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>Of the content, or null while the file cannot be read or someone still writes it.</summary>
    private static string? HashOf(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return Convert.ToHexString(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
