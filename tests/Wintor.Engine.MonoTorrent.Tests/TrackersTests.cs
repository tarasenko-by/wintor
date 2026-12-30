using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using MonoTorrent;
using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>Adding, removing and asking trackers, against trackers made up on this PC.</summary>
public sealed class TrackersTests : IDisposable
{
    private const string Key = "s3cret-passkey";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task Added_IsAskedAtOnce_AndStaysAfterARestart()
    {
        using var own = new FakeTracker();
        using var added = new FakeTracker();
        string id;
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            id = await AddAsync(engine, [[own.Url]]);
            await WaitUntilAsync(() => own.Asked == 1);

            await engine.AddTrackersAsync(id, [added.Url, own.Url, added.Url]);

            await WaitUntilAsync(() => added.Asked == 1);
            Assert.Equal([own.Url, added.Url], await TrackersOfAsync(engine, id));
            Assert.Equal(1, own.Asked);
        }

        await using MonoTorrentEngine restarted = await CreateEngineAsync();
        Assert.Equal([own.Url, added.Url], await TrackersOfAsync(restarted, id));
        await WaitUntilAsync(() => added.Asked >= 2);
    }

    [Fact]
    public async Task Removed_StaysAway_UntilItIsAddedAgain()
    {
        using var own = new FakeTracker();
        using var other = new FakeTracker();
        string id;
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            id = await AddAsync(engine, [[own.Url], [other.Url]]);
            await engine.RemoveTrackerAsync(id, own.Url);
            Assert.Equal([other.Url], await TrackersOfAsync(engine, id));
        }

        await using (MonoTorrentEngine restarted = await CreateEngineAsync())
        {
            Assert.Equal([other.Url], await TrackersOfAsync(restarted, id));
            await restarted.AddTrackersAsync(id, [own.Url]);
        }

        await using MonoTorrentEngine again = await CreateEngineAsync();
        Assert.Equal(new[] { own.Url, other.Url }.Order(), (await TrackersOfAsync(again, id)).Order());
    }

    [Fact]
    public async Task RemovedFromATier_TheOthersOfTheTierAreStillAsked()
    {
        Assert.True(MonoTorrentEngine.CanAskTrackersAgain);
        using var a = new FakeTracker();
        using var b = new FakeTracker();
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await AddAsync(engine, [[a.Url, b.Url]]);
        await WaitUntilAsync(() => a.Asked + b.Asked == 1);

        // MonoTorrent shuffles a tier. The last one answering is what it stumbles over when the first is removed.
        string[] order = await TrackersOfAsync(engine, id);
        (FakeTracker first, FakeTracker last) = order[0] == a.Url ? (a, b) : (b, a);
        first.Refuses = true;
        await engine.ReannounceAsync(id);
        await engine.RemoveTrackerAsync(id, first.Url);
        int before = last.Asked;
        await engine.ReannounceAsync(id);

        Assert.Equal(before + 1, last.Asked);
        Assert.Equal([last.Url], await TrackersOfAsync(engine, id));
    }

    [Fact]
    public async Task AskedAgain_BeforeItIsDue_AndTheNewPeersAreUsed()
    {
        using var peer = new TcpListener(IPAddress.Loopback, 0);
        using var tracker = new FakeTracker();
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await AddAsync(engine, [[tracker.Url]], isComplete: false);
        await WaitUntilAsync(() => tracker.Asked == 1);

        // While MonoTorrent takes in the answer, it does not ask again.
        await WaitUntilAsync(() => engine.GetDetailsAsync(id).Result!.Trackers.Single().Status == TrackerStatus.Working);
        await Task.Delay(200);

        peer.Start();
        tracker.PeerPort = ((IPEndPoint)peer.LocalEndpoint).Port;
        await engine.ReannounceAsync(id);

        Assert.Equal(2, tracker.Asked);
        using TcpClient connected = await peer.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task Paused_AsksNobody()
    {
        using var tracker = new FakeTracker();
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await AddAsync(engine, [], AddAs.Paused);

        await engine.AddTrackersAsync(id, [tracker.Url]);
        await engine.ReannounceAsync(id);

        await Task.Delay(500);
        Assert.Equal(0, tracker.Asked);
        await engine.StartAsync(id);
        await WaitUntilAsync(() => tracker.Asked == 1);
    }

    [Fact]
    public async Task PrivateTorrent_KeepsItsTrackers()
    {
        using var own = new FakeTracker();
        using var other = new FakeTracker();
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await AddAsync(engine, [[own.Url]], isPrivate: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.AddTrackersAsync(id, [other.Url]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.RemoveTrackerAsync(id, own.Url));
        await engine.ReannounceAsync(id);

        Assert.Equal([own.Url], await TrackersOfAsync(engine, id));
        Assert.True(own.Asked >= 1);
        Assert.Equal(0, other.Asked);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MagnetThatTurnsOutPrivate_LosesTheAddedOnes(bool isPrivate)
    {
        using var own = new FakeTracker();
        using var added = new FakeTracker();
        (string path, string content) = await CreateTorrentAsync([[own.Url]], isPrivate);
        Torrent torrent = await Torrent.LoadAsync(path);
        await using MonoTorrentEngine seeder = await CreateEngineAsync("seeder");
        await seeder.AddTorrentFileAsync(path, Path.GetDirectoryName(content)!);
        await WaitUntilAsync(() => seeder.GetSnapshots().Single().Status == TorrentStatus.Seeding);

        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync(
            $"magnet:?xt=urn:btih:{torrent.InfoHashes.V1!.ToHex()}&tr={Uri.EscapeDataString(own.Url)}", Path.Combine(_root, "files"), AddAs.Paused);
        await engine.AddTrackersAsync(id, [added.Url]);
        var saved = new FileInfo(Path.Combine(_root, "data", "trackers.json"));
        long before = saved.Length;
        own.PeerPort = _ports[seeder];
        await engine.StartAsync(id);

        await WaitUntilAsync(() => engine.GetSnapshots().Single().HasMetadata);
        string[] expected = isPrivate ? [own.Url] : [own.Url, added.Url];
        await WaitUntilAsync(() => TrackersOfAsync(engine, id).Result.SequenceEqual(expected));
        if (isPrivate)
        {
            // Saved a moment later. Reading the file meanwhile could get in the way of that; asking for its size does not.
            await WaitUntilAsync(() =>
            {
                saved.Refresh();
                return saved.Length < before;
            });
        }

        Assert.Equal(!isPrivate, File.ReadAllText(saved.FullName).Contains(added.Url));
    }

    [Fact]
    public async Task RemovedTorrent_LeavesNoAddressBehind()
    {
        using var tracker = new FakeTracker();
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await AddAsync(engine, []);
        await engine.AddTrackersAsync(id, [tracker.Url]);
        Assert.Contains(Key, File.ReadAllText(Path.Combine(_root, "data", "trackers.json")));

        await engine.RemoveAsync(id, deleteFiles: false);

        Assert.DoesNotContain(Key, File.ReadAllText(Path.Combine(_root, "data", "trackers.json")));
    }

    [Fact]
    public async Task KeysInAddresses_AreNeitherLoggedNorInErrors()
    {
        var log = new ConcurrentQueue<string>();
        using var tracker = new FakeTracker { Refuses = true };
        string id;
        await using (MonoTorrentEngine engine = await CreateEngineAsync(log: log))
        {
            id = await AddAsync(engine, []);
            await engine.AddTrackersAsync(id, [tracker.Url]);
            await engine.ReannounceAsync(id);
            Exception bad = await Assert.ThrowsAsync<ArgumentException>(() => engine.AddTrackersAsync(id, ["ftp://tracker.example/" + Key]));
            Assert.DoesNotContain(Key, bad.ToString());
        }

        // A list that cannot be read, with a key in it.
        File.WriteAllText(Path.Combine(_root, "data", "trackers.json"), $"{{\"{id}\": {{\"Added\": [\"{tracker.Url}\", {Key}");
        await using MonoTorrentEngine restarted = await CreateEngineAsync(log: log);
        Assert.Empty(await TrackersOfAsync(restarted, id));
        Assert.NotEmpty(log);
        Assert.DoesNotContain(log, l => l.Contains(Key));
    }

    private static async Task<string[]> TrackersOfAsync(MonoTorrentEngine engine, string id) =>
        [.. (await engine.GetDetailsAsync(id))!.Trackers.Select(t => t.Url)];

    private async Task<string> AddAsync(MonoTorrentEngine engine, string[][] tiers, AddAs addAs = AddAs.Started, bool isPrivate = false, bool isComplete = true)
    {
        (string path, string content) = await CreateTorrentAsync(tiers, isPrivate);
        string folder = isComplete ? Path.GetDirectoryName(content)! : Path.Combine(_root, "empty");
        string id = await engine.AddTorrentFileAsync(path, folder, addAs: addAs);
        if (addAs == AddAs.Started)
        {
            await WaitUntilAsync(() => engine.GetSnapshots().Single(s => s.Id == id).Status is TorrentStatus.Seeding or TorrentStatus.Downloading);
        }

        return id;
    }

    private async Task<(string Torrent, string Content)> CreateTorrentAsync(string[][] tiers, bool isPrivate)
    {
        string content = Path.Combine(_root, "content", "a.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(content)!);
        var bytes = new byte[64 * 1024];
        Random.Shared.NextBytes(bytes);
        await File.WriteAllBytesAsync(content, bytes);
        var creator = new TorrentCreator(TorrentType.V1Only) { PieceLength = 16 * 1024, Private = isPrivate };
        creator.Announces.AddRange(tiers.Select(t => t.ToList()));
        string path = Path.Combine(_root, "a.torrent");
        await File.WriteAllBytesAsync(path, (await creator.CreateAsync(new TorrentFileSource(content))).Encode());
        return (path, content);
    }

    private async Task<MonoTorrentEngine> CreateEngineAsync(string name = "data", ConcurrentQueue<string>? log = null)
    {
        int port = FreePort();
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = Path.Combine(_root, name), ListenPort = port })
        {
            Log = (text, e) => log?.Enqueue($"{text} {e}"),
        };
        _ports[engine] = port;
        await engine.InitializeAsync();
        return engine;
    }

    private readonly Dictionary<MonoTorrentEngine, int> _ports = [];

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out.");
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
        }
    }

    /// <summary>An HTTP tracker that counts how often it is asked for peers.</summary>
    private sealed class FakeTracker : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private int _asked;

        public FakeTracker()
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/{Key}/announce";
            _ = ServeAsync();
        }

        public string Url { get; }

        public int Asked => _asked;

        public bool Refuses { get; set; }

        public int PeerPort { get; set; }

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using TcpClient client = await _listener.AcceptTcpClientAsync();
                    await using NetworkStream stream = client.GetStream();
                    using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                    string request = await reader.ReadLineAsync() ?? "";
                    while (!string.IsNullOrEmpty(await reader.ReadLineAsync()))
                    {
                    }

                    if (request.Contains("/announce?") && !request.Contains("event=stopped"))
                    {
                        Interlocked.Increment(ref _asked);
                    }

                    byte[] peers = PeerPort == 0 ? [] : [127, 0, 0, 1, (byte)(PeerPort >> 8), (byte)PeerPort];
                    byte[] body = Refuses
                        ? "d14:failure reason7:refusede"u8.ToArray()
                        : [.. Encoding.ASCII.GetBytes($"d8:intervali1800e5:peers{peers.Length}:"), .. peers, (byte)'e'];
                    await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n"));
                    await stream.WriteAsync(body);
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
            {
                // The test is over.
            }
        }

        public void Dispose() => _listener.Stop();
    }
}
