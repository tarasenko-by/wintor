namespace Wintor.EngineBench;

/// <summary>A repeatable local test. What each one is for is in README.md.</summary>
internal sealed record Scenario(string Name, int Torrents, long TorrentSize, int Seeders)
{
    /// <summary>Bytes per second of one seeder; 0 = as fast as it goes.</summary>
    public long SeederRate { get; init; }

    /// <summary>How long a request waits before it is answered, as over a real distance.</summary>
    public int LatencyMs { get; init; }

    /// <summary>Addresses the tracker also names but where nobody answers, per torrent.</summary>
    public int DeadPeers { get; init; }

    public bool SeedersPerTorrent { get; init; }

    /// <summary>The files are complete on disk before the torrent is added: only hashing is left.</summary>
    public bool Preloaded { get; init; }

    /// <summary>Keep sampling this long after 100 %, for the memory and CPU of a client that only seeds.</summary>
    public int IdleSeconds { get; init; } = 5;

    public long TotalSize => Torrents * TorrentSize;

    public static readonly IReadOnlyList<Scenario> All =
    [
        new("smoke", 1, 64L << 20, 4) { IdleSeconds = 2 },
        new("peak", 1, 4L << 30, 8),
        new("latency", 1, 2L << 30, 40) { SeederRate = 4 << 20, LatencyMs = 50 },
        new("slowpeers", 1, 1L << 30, 300) { SeederRate = 256 << 10, LatencyMs = 50, DeadPeers = 300 },
        new("parallel", 4, 512L << 20, 150) { SeederRate = 256 << 10, LatencyMs = 50, SeedersPerTorrent = true },
        new("hundred", 100, 32L << 20, 8) { IdleSeconds = 60 },
        new("hash", 1, 4L << 30, 1) { Preloaded = true },
    ];
}
