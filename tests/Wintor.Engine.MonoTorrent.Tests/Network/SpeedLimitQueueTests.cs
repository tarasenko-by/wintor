using MonoTorrent;
using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>
/// MonoTorrent has one queue per process for everything a speed limit holds back, and it goes strictly in order. What
/// one torrent leaves there must not hold up the others.
/// </summary>
[Collection(NetworkCollection.Name)]
public sealed class SpeedLimitQueueTests : IAsyncDisposable
{
    private const int Size = 8 << 20;
    private const int Limit = 150_000;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));
    private readonly List<ClientEngine> _others = [];

    [Fact]
    public void KnowsMonoTorrentsQueues() => Assert.True(LimitedTraffic.IsSupported);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StoppingALimitedTorrent_DoesNotStopTheOthers(bool upload)
    {
        await using var swarm = await StartAsync(upload, Limit);
        await AssertMovesAsync(swarm, "both running");
        for (int round = 0; round < 3; round++)
        {
            await swarm.Engine.PauseAsync(swarm.Ids[0]);
            await AssertMovesAsync(swarm, $"paused for the {round + 1}. time");
            await swarm.Engine.StartAsync(swarm.Ids[0]);
            await Task.Delay(1000);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SlowTorrentWithManyPeers_DoesNotSlowDownTheOthers(bool upload)
    {
        await using var swarm = await StartAsync(upload, limit: 4096, peers: 10);
        await AssertMovesAsync(swarm, "next to a slow one");
    }

    private static async Task AssertMovesAsync(Swarm swarm, string when)
    {
        long before = swarm.Moved(1);
        await Task.Delay(4000);
        long moved = swarm.Moved(1) - before;
        Assert.True(moved > 2 * Limit, $"The other torrent, {when}, moved {moved} bytes in 4 s at a limit of {Limit} bytes/s.");
    }

    private sealed record Swarm(MonoTorrentEngine Engine, string[] Ids, Func<int, long> Moved) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Engine.DisposeAsync();
    }

    /// <summary>Two torrents with their own limit between the engine under test and a plain one each.</summary>
    private async Task<Swarm> StartAsync(bool upload, int limit, int peers = 1)
    {
        int port = LocalSwarm.FreePort();
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = Path.Combine(_root, "data"), ListenPort = port });
        await engine.InitializeAsync();
        var ids = new string[2];
        int[] limits = [limit, Limit];
        var managers = new List<TorrentManager>();
        for (int i = 0; i < ids.Length; i++)
        {
            string source = Path.Combine(_root, $"seed{i}");
            Directory.CreateDirectory(source);
            string file = Path.Combine(source, $"{i}.bin");
            var data = new byte[Size];

            // Different every time: test runs side by side would find each other's copy in the local network and share the limit.
            Random.Shared.NextBytes(data);
            await File.WriteAllBytesAsync(file, data);
            string torrent = Path.Combine(_root, $"{i}.torrent");
            await new TorrentCreator(TorrentType.V1Only).CreateAsync(new TorrentFileSource(file), torrent);

            string empty = Path.Combine(_root, $"leech{i}");
            ids[i] = await engine.AddTorrentFileAsync(torrent, upload ? source : empty);
            await LocalSwarm.WaitAsync(() => engine.GetSnapshots().Single(s => s.Id == ids[i]).Status == (upload ? TorrentStatus.Seeding : TorrentStatus.Downloading));
            await engine.SetSpeedLimitsAsync(ids[i], upload ? 0 : limits[i], upload ? limits[i] : 0);

            // Limits apply from the next second on.
            await Task.Delay(1200);
            for (int peer = 0; peer < (i == 0 ? peers : 1); peer++)
            {
                var other = new ClientEngine(new EngineSettingsBuilder
                {
                    CacheDirectory = Path.Combine(_root, $"cache{i}-{peer}"),
                    AllowLocalPeerDiscovery = false,
                    AllowPortForwarding = false,
                    DhtEndPoint = null,
                    ListenEndPoints = [],
                }.ToSettings());
                _others.Add(other);
                TorrentManager manager = await other.AddAsync(await Torrent.LoadAsync(torrent), upload ? $"{empty}-{peer}" : source);
                await manager.StartAsync();
                await LocalSwarm.WaitAsync(() => manager.State is TorrentState.Downloading or TorrentState.Seeding);
                await manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
                if (peer == 0)
                {
                    managers.Add(manager);
                }
            }
        }

        long Moved(int i) => managers[i].Monitor is var m && upload ? m.DataBytesReceived : m.DataBytesSent;
        await LocalSwarm.WaitAsync(() => Moved(1) > 0);
        return new Swarm(engine, ids, Moved);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (ClientEngine engine in _others)
        {
            await engine.StopAllAsync(TimeSpan.FromSeconds(1));
            engine.Dispose();
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS cleans the temp folder eventually.
        }
    }
}
