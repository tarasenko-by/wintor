using System.Security.Cryptography;
using System.Text;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// The engine behind "wintor --demo": a fixed set of legal torrents (Linux images, Blender Studio's open films, open
/// data) in every state, with speeds that move like real ones. Nothing touches the network or the disk, so screenshots
/// for the README and the Store never show anyone's real downloads.
/// </summary>
public sealed class DemoEngine : ITorrentEngine
{
    private const long MiB = 1024 * 1024;
    private const long GiB = 1024 * MiB;
    private const string Folder = @"C:\Downloads";

    private sealed class Item(string name, long size, double progress, TorrentStatus status, long down, long up, int seeds, int leechers)
    {
        public string Id { get; } = IdOf(name);
        public string Name { get; } = name;
        public long Size { get; } = size;
        public double Progress { get; set; } = progress;
        public TorrentStatus Status { get; set; } = status;
        public long BaseDown { get; } = down;
        public long BaseUp { get; } = up;
        public int Seeds { get; } = seeds;
        public int Leechers { get; } = leechers;
        public double Phase { get; } = name.Length % 7;
        public (string Path, double Share)[] Files { get; init; } = [(name, 1)];
        public SeedingLimit? SeedingLimit { get; set; }

        public SeedingStop Stop { get; set; }

        /// <summary>Paused by its limit, not by the user.</summary>
        public bool IsLimited { get; set; }

        public string[] Trackers { get; set; } = ["udp://tracker.opentrackr.org:1337/announce"];
        public string? Label { get; init; }
        public TimeSpan Active { get; init; } = TimeSpan.FromHours(2);
        public DownloadOrder Order { get; set; } = DownloadOrder.Default;
        public Dictionary<int, FilePriority> Priorities { get; } = [];

        public string Folder { get; set; } = DemoEngine.Folder;

        /// <summary>What is done with its files, and when its turn came or comes (see Begin).</summary>
        public FileWorkKind Work { get; set; }

        public double? WorkFrom { get; set; }

        public string? MovesTo { get; set; }
    }

    private readonly List<Item> _items =
    [
        new("ubuntu-24.04.1-desktop-amd64.iso", 5_920 * MiB, 0.62, TorrentStatus.Downloading, 11_200_000, 640_000, 148, 23)
        {
            Label = "Linux",
            Trackers = ["https://torrent.ubuntu.com/announce", "https://ipv6.torrent.ubuntu.com/announce"],
            Active = TimeSpan.FromMinutes(14),
        },
        new("Sintel (2010) 4K", 6_140 * MiB, 1, TorrentStatus.Seeding, 0, 1_240_000, 0, 31)
        {
            Label = "Movies",
            Files = [("sintel-2010-4k.mkv", 0.97), ("subtitles/sintel_en.srt", 0.01), ("subtitles/sintel_de.srt", 0.01), ("poster.jpg", 0.01)],
            Active = TimeSpan.FromHours(26),
        },
        new("debian-12.7.0-amd64-DVD-1.iso", 3_780 * MiB, 0.18, TorrentStatus.Downloading, 4_300_000, 210_000, 64, 12)
        {
            Label = "Linux",
            Trackers = ["http://bttracker.debian.org:6969/announce"],
            Active = TimeSpan.FromMinutes(6),
        },
        new("Big Buck Bunny (2008) 1080p", 885 * MiB, 1, TorrentStatus.Stopped, 0, 0, 0, 0)
        {
            Label = "Movies",
            Files = [("bbb_sunflower_1080p_60fps_normal.mp4", 0.99), ("poster.jpg", 0.01)],
            Active = TimeSpan.FromHours(3),
        },
        new("enwiki-20241001-pages-articles-multistream.xml.bz2", 22_400 * MiB, 0.07, TorrentStatus.Downloading, 2_100_000, 90_000, 37, 9)
        {
            Label = "Open data",
            Active = TimeSpan.FromMinutes(21),
        },
        new("Fedora-Workstation-Live-x86_64-41", 2_250 * MiB, 0.41, TorrentStatus.Paused, 0, 0, 0, 0)
        {
            Label = "Linux",
            Files = [("Fedora-Workstation-Live-x86_64-41-1.4.iso", 0.999), ("Fedora-Workstation-41-1.4-x86_64-CHECKSUM", 0.001)],
            Trackers = ["http://torrent.fedoraproject.org:6969/announce"],
        },
        new("archlinux-2024.10.01-x86_64.iso", 1_150 * MiB, 1, TorrentStatus.Seeding, 0, 340_000, 0, 8)
        {
            Label = "Linux",
            Active = TimeSpan.FromHours(9),
        },
        new("Tears of Steel (2012) 4K", 6_310 * MiB, 0.73, TorrentStatus.Checking, 0, 0, 0, 0)
        {
            Label = "Movies",
            Files = [("tears_of_steel_4k.mov", 0.98), ("subtitles/tos_en.srt", 0.01), ("subtitles/tos_fr.srt", 0.01)],
        },
        new("LibreOffice_24.8.2_Win_x86-64.msi", 345 * MiB, 1, TorrentStatus.Seeding, 0, 95_000, 0, 3)
        {
            Active = TimeSpan.FromHours(5),
        },
        new("Spring (2019) — Blender Studio", 0, 0, TorrentStatus.FetchingMetadata, 0, 0, 2, 0) { Label = "Movies" },
        // Waits for a free slot: the demo's settings allow five downloads at a time (see Demo.CreateSettings).
        new("Cosmos Laundromat (2015) 1080p", 1_640 * MiB, 0, TorrentStatus.Queued, 3_600_000, 150_000, 52, 14)
        {
            Label = "Movies",
            Files = [("cosmos_laundromat_1080p.mp4", 0.99), ("poster.jpg", 0.01)],
        },
    ];

    private readonly DateTime _start = DateTime.UtcNow;
    private double _lastSeconds;
    private SeedingLimit _generalSeedingLimit = SeedingLimit.None;

    // A check or a move takes this long for every torrent, one after the other.
    private const double WorkSeconds = 20;

    /// <summary>Downloads at a time in the demo: the five running ones, so the last torrent waits in the queue.</summary>
    public const int MaxActiveDownloads = 5;

    /// <summary>The labels, their colors and which torrent has which, for the demo's own settings.</summary>
    public static IReadOnlyList<(string Name, string Color)> Labels { get; } =
        [("Linux", "Blue"), ("Movies", "Purple"), ("Open data", "Green")];

    public IEnumerable<(string Id, string Label)> TorrentLabels =>
        _items.Where(i => i.Label is not null).Select(i => (i.Id, i.Label!));

    public IEnumerable<string> Order => _items.Select(i => i.Id);

    /// <summary>Five minutes of speeds already behind every torrent, so the speed graph is full from the start.</summary>
    public void Prefill(SpeedHistory history)
    {
        for (int t = -history.Length; t < 0; t++)
        {
            history.Record(_items.Select(i => ToSnapshot(i, t)).ToList());
        }
    }

    public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public NetworkStatus NetworkStatus => NetworkStatus.Unrestricted;

    public event Action<NetworkStatus>? NetworkStatusChanged
    {
        add { }
        remove { }
    }

    public Task ApplyOptionsAsync(EngineOptions options) => Task.CompletedTask;

    public Task<string> AddMagnetAsync(string magnetLink, string saveDirectory, AddAs addAs = AddAs.Started) =>
        throw new InvalidOperationException("The demo does not add torrents.");

    /// <summary>Whatever file is picked, the add dialog shows this one; adding it fails like any other.</summary>
    public Task<TorrentMetadata> ReadTorrentFileAsync(string torrentFilePath)
    {
        Item sintel = _items.First(i => i.Files.Length > 3);
        return Task.FromResult(new TorrentMetadata(
            sintel.Name,
            sintel.Size,
            sintel.Files.Select((f, i) => new TorrentMetadataFile(i, f.Path, (long)(sintel.Size * f.Share))).ToList()));
    }

    public Task<string> AddTorrentFileAsync(string torrentFilePath, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, AddAs addAs = AddAs.Started) =>
        throw new InvalidOperationException("The demo does not add torrents.");

    public Task<string> AddTorrentFileAsync(ReadOnlyMemory<byte> torrentFile, string saveDirectory, IReadOnlyDictionary<int, FilePriority>? priorities = null, AddAs addAs = AddAs.Started) =>
        throw new InvalidOperationException("The demo does not add torrents.");

    public bool HasTorrent(string id) => _items.Any(i => i.Id == id);

    // A magnet link whose files are not known yet goes back to getting them.
    public Task StartAsync(IReadOnlyCollection<string> ids)
    {
        foreach (Item item in ids.Select(Get))
        {
            item.Stop = SeedingStop.None;
            item.IsLimited = false;
        }

        return SetStatus(ids, item => item.Progress >= 1 ? TorrentStatus.Seeding
            : item.Size == 0 ? TorrentStatus.FetchingMetadata
            : TorrentStatus.Downloading);
    }

    public Task PauseAsync(IReadOnlyCollection<string> ids) => SetStatus(ids, _ => TorrentStatus.Paused);

    public Task RecheckAsync(IReadOnlyCollection<string> ids) => Begin(ids, FileWorkKind.Check);

    public Task CancelRecheckAsync(IReadOnlyCollection<string> ids) => End(ids, FileWorkKind.Check);

    public Task MoveAsync(IReadOnlyCollection<string> ids, string saveDirectory) => Begin(ids, FileWorkKind.Move, saveDirectory);

    public Task CancelMoveAsync(IReadOnlyCollection<string> ids) => End(ids, FileWorkKind.Move);

    public Task LocateFilesAsync(IReadOnlyCollection<string> ids, string directory)
    {
        foreach (string id in ids)
        {
            Get(id).Folder = directory;
        }

        return RecheckAsync(ids);
    }

    public Task AddTrackersAsync(string id, IReadOnlyCollection<string> urls)
    {
        Get(id).Trackers = [.. Get(id).Trackers.Union(urls)];
        return Task.CompletedTask;
    }

    public Task RemoveTrackerAsync(string id, string url)
    {
        Get(id).Trackers = [.. Get(id).Trackers.Where(t => t != url)];
        return Task.CompletedTask;
    }

    public Task ReannounceAsync(string id) => Task.CompletedTask;

    private Task Begin(IReadOnlyCollection<string> ids, FileWorkKind work, string? movesTo = null)
    {
        double turn = Math.Max(Now, _items.Where(i => i.Work == work).Max(i => i.WorkFrom + WorkSeconds) ?? 0);
        foreach (Item item in _items.Where(i => ids.Contains(i.Id)))
        {
            (item.Work, item.WorkFrom, item.MovesTo) = (work, turn, movesTo);
            turn += WorkSeconds;
        }

        return Task.CompletedTask;
    }

    private Task End(IReadOnlyCollection<string> ids, FileWorkKind work)
    {
        foreach (Item item in _items.Where(i => ids.Contains(i.Id) && i.Work == work))
        {
            item.WorkFrom = null;
        }

        return Task.CompletedTask;
    }

    private double Now => (DateTime.UtcNow - _start).TotalSeconds;

    public Task QueueAsync(IReadOnlyCollection<string> ids) => SetStatus(ids, _ => TorrentStatus.Queued);

    public Task RemoveAsync(IReadOnlyCollection<string> ids, bool deleteFiles)
    {
        _items.RemoveAll(i => ids.Contains(i.Id));
        return Task.CompletedTask;
    }

    private Task SetStatus(IReadOnlyCollection<string> ids, Func<Item, TorrentStatus> status)
    {
        foreach (string id in ids)
        {
            Get(id).Status = status(Get(id));
        }

        return Task.CompletedTask;
    }

    public Task SetFilePriorityAsync(string id, IReadOnlyCollection<int> fileIndexes, FilePriority priority)
    {
        foreach (int index in fileIndexes)
        {
            Get(id).Priorities[index] = priority;
        }

        return Task.CompletedTask;
    }

    public Task SetSpeedLimitsAsync(string id, int maxDownloadRate, int maxUploadRate) => Task.CompletedTask;

    public Task SetSeedingLimitAsync(IReadOnlyCollection<string> ids, SeedingLimit? limit)
    {
        foreach (Item item in ids.Select(Get))
        {
            item.SeedingLimit = limit;
        }

        ApplySeedingLimits(ids.Select(Get));
        return Task.CompletedTask;
    }

    public Task SetGeneralSeedingLimitAsync(SeedingLimit limit)
    {
        _generalSeedingLimit = limit;
        ApplySeedingLimits(_items.Where(i => i.SeedingLimit is null));
        return Task.CompletedTask;
    }

    private void ApplySeedingLimits(IEnumerable<Item> items)
    {
        foreach (Item item in items)
        {
            item.Stop = (item.SeedingLimit ?? _generalSeedingLimit).Check(Uploaded(item) / (double)Math.Max(item.Size, 1), item.Active);
            if (item.Status == TorrentStatus.Seeding && item.Stop != SeedingStop.None)
            {
                item.Status = TorrentStatus.Paused;
                item.IsLimited = true;
            }
            else if (item.IsLimited && item.Stop == SeedingStop.None)
            {
                item.Status = TorrentStatus.Seeding;
                item.IsLimited = false;
            }
        }
    }

    private static long Uploaded(Item item) => (long)(item.Size * item.Progress * (item.Progress >= 1 ? 1.8 : 0.12));

    public Task SetDownloadOrderAsync(string id, DownloadOrder order)
    {
        Get(id).Order = order;
        return Task.CompletedTask;
    }

    public Task<Uri> StreamFileAsync(string id, int fileIndex) =>
        throw new InvalidOperationException("The demo does not play files.");

    public IReadOnlyList<TorrentSnapshot> GetSnapshots()
    {
        double now = Now;
        foreach (Item item in _items.Where(i => i.WorkFrom + WorkSeconds < now))
        {
            item.WorkFrom = null;
            item.Folder = item.Work == FileWorkKind.Move ? item.MovesTo ?? item.Folder : item.Folder;
        }

        double elapsed = Math.Clamp(now - _lastSeconds, 0, 5);
        _lastSeconds = now;
        foreach (Item item in _items.Where(i => i.Status == TorrentStatus.Downloading && i.WorkFrom is null))
        {
            // Downloads creep forward but never finish: a "download finished" notification would spoil a screenshot.
            item.Progress = Math.Min(0.985, item.Progress + Rate(item.BaseDown, item, now) * elapsed / item.Size);
        }

        return _items.Select(i => ToSnapshot(i, now)).ToList();
    }

    public Task<TorrentDetails?> GetDetailsAsync(string id)
    {
        Item? item = _items.FirstOrDefault(i => i.Id == id);
        if (item is null)
        {
            return Task.FromResult<TorrentDetails?>(null);
        }

        double now = Now;
        TorrentSnapshot summary = ToSnapshot(item, now);
        var random = new Random(item.Id.GetHashCode());
        bool running = item.WorkFrom is null && item.Status is TorrentStatus.Downloading or TorrentStatus.Seeding;
        long pieceLength = item.Size > 4 * GiB ? 8 * MiB : 4 * MiB;
        int pieces = item.Size > 0 ? (int)Math.Max(1, item.Size / pieceLength) : 0;

        var files = item.Size > 0
            ? item.Files.Select((f, i) => new TorrentFileEntry(i, f.Path, (long)(item.Size * f.Share), item.Progress, item.Priorities.GetValueOrDefault(i, FilePriority.Normal))).ToList()
            : [];
        var peers = running
            ? Enumerable.Range(0, 7 + random.Next(6)).Select(_ => Peer(random, item)).OrderByDescending(p => p.DownloadRate + p.UploadRate).ToList()
            : [];
        var trackers = item.Trackers.Select(url => new TrackerEntry(url, running ? TrackerStatus.Working : TrackerStatus.Unknown, null)).ToList();

        return Task.FromResult<TorrentDetails?>(new TorrentDetails(
            summary,
            item.Id,
            $"magnet:?xt=urn:btih:{item.Id.ToLowerInvariant()}&dn={Uri.EscapeDataString(item.Name)}",
            null,
            new DateTime(2024, 10, 1),
            false,
            files,
            peers,
            trackers)
        {
            Transfer = new TransferInfo(
                item.Active,
                (long)(item.Size * item.Progress),
                Uploaded(item),
                (long)(item.Size * (1 - item.Progress)),
                item.Size / 2000,
                pieces,
                pieceLength,
                running ? item.Seeds : 0,
                running ? item.Leechers : 0),
            Downloaded = PieceMap.Fold(pieces, p => p < pieces * item.Progress ? random.NextDouble() > 0.04 : random.NextDouble() < 0.03),
            Available = PieceMap.Fold(pieces, _ => running && random.NextDouble() > 0.02),
            Availability = running ? 6 + random.NextDouble() * 20 : 0,
        });
    }

    public Task SaveStateAsync() => Task.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Item Get(string id) => _items.First(i => i.Id == id);

    private TorrentSnapshot ToSnapshot(Item item, double seconds)
    {
        bool busy = item.WorkFrom is not null;
        bool downloading = !busy && item.Status == TorrentStatus.Downloading;
        bool transferring = downloading || (!busy && item.Status == TorrentStatus.Seeding);
        return new TorrentSnapshot(
            item.Id,
            item.Name,
            !busy ? item.Status : item.Work == FileWorkKind.Move ? TorrentStatus.Moving : TorrentStatus.Checking,
            item.Progress,
            item.Size,
            downloading ? Rate(item.BaseDown, item, seconds) : 0,
            transferring ? Rate(item.BaseUp, item, seconds + 40) : 0,
            transferring ? item.Seeds : 0,
            transferring ? item.Leechers : 0,
            item.Folder,
            null)
        {
            ContentPath = Path.Combine(item.Folder, item.Name),
            HasMetadata = item.Size > 0,
            FileWork = item.WorkFrom is { } from
                ? new FileWork(item.Work, seconds < from ? null : Math.Min((seconds - from) / WorkSeconds, 1), item.Status is not (TorrentStatus.Paused or TorrentStatus.Stopped or TorrentStatus.Queued))
                : null,
            Seeding = new SeedingInfo(Uploaded(item), item.Progress >= 1 ? item.Active : TimeSpan.Zero, item.SeedingLimit, item.SeedingLimit ?? _generalSeedingLimit, item.IsLimited ? item.Stop : SeedingStop.None),
            Order = item.Order,
            MediaFileIndex = MediaFiles.MainFile(item.Files.Select((f, i) => (i, f.Path, (long)(item.Size * f.Share)))),
        };
    }

    /// <summary>A rate that drifts around its base like a real swarm: two slow waves, never below a third.</summary>
    private static long Rate(long baseRate, Item item, double seconds) =>
        (long)(baseRate * Math.Max(0.35, 0.8 + 0.15 * Math.Sin(seconds / 11 + item.Phase) + 0.08 * Math.Sin(seconds / 3.7 + 2 * item.Phase)));

    private static PeerEntry Peer(Random random, Item item)
    {
        // Documentation address ranges (RFC 5737): they belong to nobody.
        string[] networks = ["192.0.2", "198.51.100", "203.0.113"];
        string[] clients = ["qBittorrent 5.0.1", "Transmission 4.0.6", "Deluge 2.1.1", "libtorrent 2.0.10", "BiglyBT 3.7", "Wintor 0.2"];
        bool seeder = random.NextDouble() < 0.6;
        return new PeerEntry(
            $"{networks[random.Next(networks.Length)]}.{random.Next(2, 254)}:{random.Next(10000, 65000)}",
            clients[random.Next(clients.Length)],
            seeder ? 1 : random.NextDouble(),
            item.Status == TorrentStatus.Downloading && seeder ? item.BaseDown / (4 + random.Next(8)) : 0,
            random.NextDouble() < 0.4 ? item.BaseUp / (2 + random.Next(6)) : 0,
            seeder,
            random.NextDouble() < 0.3,
            random.NextDouble() < 0.7);
    }

    private static string IdOf(string name) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(name)));
}
