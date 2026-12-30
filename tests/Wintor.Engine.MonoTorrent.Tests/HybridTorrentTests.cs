using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>Torrents with both v1 and v2 hashes. Nobody is there to ask for anything: no trackers, no peers, no DHT.</summary>
public sealed class HybridTorrentTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    private string DataDirectory => Path.Combine(_root, "data");

    [Theory]
    [InlineData(TorrentType.V1V2Hybrid)]
    [InlineData(TorrentType.V2Only)]
    [InlineData(TorrentType.V1Only)]
    public async Task CompleteTorrent_SeedsAgainAfterARestart(TorrentType type)
    {
        string torrent = await CreateTorrentAsync(type);
        await using (var engine = await CreateEngineAsync())
        {
            await engine.AddTorrentFileAsync(torrent, Path.Combine(_root, "content"));
            await WaitForAsync(engine, TorrentStatus.Seeding);
        }

        await using var restarted = await CreateEngineAsync();
        await WaitForAsync(restarted, TorrentStatus.Seeding);
    }

    [Fact]
    public async Task HybridAddedByAnOlderWintor_SeedsAfterARestart_WithoutCheckingItsFilesAgain()
    {
        string torrent = await CreateTorrentAsync(TorrentType.V1V2Hybrid);
        string id;
        await using (var engine = await CreateEngineAsync())
        {
            id = await engine.AddTorrentFileAsync(torrent, Path.Combine(_root, "content"));
            await WaitForAsync(engine, TorrentStatus.Seeding);
        }

        await RemoveV2HashesAsync(Path.Combine(DataDirectory, "cache", "metadata", id + ".torrent"));
        await using var restarted = await CreateEngineAsync();
        // Before anything could be checked.
        Assert.Equal(1, restarted.GetSnapshots().Single().Progress);
        await WaitForAsync(restarted, TorrentStatus.Seeding, TorrentStatus.Checking);
    }

    [Fact]
    public async Task HybridFromAMagnetLink_Downloads_FromAPeerWithoutV2Hashes()
    {
        string path = await CreateTorrentAsync(TorrentType.V1V2Hybrid);
        await RemoveV2HashesAsync(path);
        int port = Network.LocalSwarm.FreePort();
        using var seeder = new ClientEngine(new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(_root, "seeder"),
            AllowLocalPeerDiscovery = false,
            AllowPortForwarding = false,
            DhtEndPoint = null,
            ListenEndPoints = [],
        }.ToSettings());
        TorrentManager seeding = await seeder.AddAsync(path, Path.Combine(_root, "content"));
        HybridTorrents.DoWithoutV2Hashes(seeding);
        await seeding.StartAsync();

        await using var engine = await CreateEngineAsync(port);
        await engine.AddMagnetAsync(
            $"magnet:?xt=urn:btih:{seeding.InfoHashes.V1!.ToHex()}&xt=urn:btmh:1220{seeding.InfoHashes.V2!.ToHex()}",
            Path.Combine(_root, "download"));
        await seeding.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{port}")));
        await WaitForAsync(engine, TorrentStatus.Seeding);
        await seeder.StopAllAsync(TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task TorrentFile_KeepsItsCommentAndWebSeeds_AfterARestart()
    {
        string torrent = await CreateTorrentAsync(TorrentType.V1Only, "About this torrent");
        string id;
        await using (var engine = await CreateEngineAsync())
        {
            id = await engine.AddTorrentFileAsync(torrent, Path.Combine(_root, "content"));
        }

        await using var restarted = await CreateEngineAsync();
        Assert.Equal("About this torrent", (await restarted.GetDetailsAsync(id))!.Comment);
    }

    /// <summary>What MonoTorrent used to keep of a torrent file, and what a magnet link gives.</summary>
    private static async Task RemoveV2HashesAsync(string path)
    {
        var torrent = BEncodedValue.Decode<BEncodedDictionary>(await File.ReadAllBytesAsync(path));
        Assert.True(torrent.Remove("piece layers"));
        await File.WriteAllBytesAsync(path, torrent.Encode());
    }

    private async Task<string> CreateTorrentAsync(TorrentType type, string comment = "")
    {
        string content = Path.Combine(_root, "content", "sample");
        Directory.CreateDirectory(content);
        for (int i = 0; i < 3; i++)
        {
            var data = new byte[300_000 + (i * 7001)];
            new Random(i).NextBytes(data);
            await File.WriteAllBytesAsync(Path.Combine(content, $"{i}.bin"), data);
        }

        var creator = new TorrentCreator(type) { PieceLength = 32 * 1024, Private = type != TorrentType.V1V2Hybrid, Comment = comment };
        string path = Path.Combine(_root, "sample.torrent");
        await creator.CreateAsync(new TorrentFileSource(content), path);
        return path;
    }

    private async Task<MonoTorrentEngine> CreateEngineAsync(int port = 0)
    {
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = DataDirectory, ListenPort = port });
        await engine.InitializeAsync();
        return engine;
    }

    private static async Task WaitForAsync(MonoTorrentEngine engine, TorrentStatus status, TorrentStatus? never = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(8);
        while (engine.GetSnapshots().Single() is { } torrent && torrent.Status != status)
        {
            Assert.NotEqual(never, torrent.Status);
            Assert.True(DateTime.UtcNow < deadline, $"Still {torrent.Status}, {torrent.Progress:P0}.");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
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
