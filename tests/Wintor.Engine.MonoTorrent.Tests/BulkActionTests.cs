using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>
/// Many torrents paused, resumed and removed at once. Their tracker is a local port that accepts connections and never
/// answers, which used to hold every single resume up for about 40 seconds.
/// </summary>
public sealed class BulkActionTests : IDisposable
{
    private const int Many = 40;

    // Far less than one answer of the tracker would take, and generous for a busy machine.
    private static readonly TimeSpan Quick = TimeSpan.FromSeconds(10);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));
    private readonly TcpListener _tracker = new(IPAddress.Loopback, 0);
    private readonly List<TcpClient> _connections = [];

    public BulkActionTests()
    {
        _tracker.Start();
        _ = AcceptAsync();
    }

    [Fact]
    public async Task PauseAndResume_ShowAtOnce_AndDoNotWaitForTheTracker()
    {
        await using var engine = await CreateEngineAsync();
        List<string> ids = await AddAsync(engine, Many);

        var watch = Stopwatch.StartNew();
        Task pausing = engine.PauseAsync(ids);
        Assert.All(engine.GetSnapshots(), s => Assert.Equal(TorrentStatus.Paused, s.Status));
        await pausing;
        Assert.All(engine.GetSnapshots(), s => Assert.Equal(TorrentStatus.Paused, s.Status));

        Task resuming = engine.StartAsync(ids);
        Assert.All(engine.GetSnapshots(), s => Assert.Contains(s.Status, new[] { TorrentStatus.Starting, TorrentStatus.Checking, TorrentStatus.Downloading }));
        await resuming;
        await WaitForAllAsync(engine, TorrentStatus.Downloading);
        Assert.True(watch.Elapsed < Quick, $"Took {watch.Elapsed}.");
    }

    [Fact]
    public async Task PausedOnes_AreAllPausedAfterARestart()
    {
        List<string> ids;
        await using (var engine = await CreateEngineAsync())
        {
            ids = await AddAsync(engine, Many);
            // Quitting right after the click must not lose it.
            _ = engine.PauseAsync(ids);
        }

        await using var restarted = await CreateEngineAsync();
        Assert.Equal(Many, restarted.GetSnapshots().Count);
        Assert.All(restarted.GetSnapshots(), s => Assert.Equal(TorrentStatus.Paused, s.Status));
    }

    [Theory]
    [InlineData(TorrentStatus.Paused)]
    [InlineData(TorrentStatus.Queued)]
    [InlineData(TorrentStatus.Downloading)]
    public async Task QuickClicks_TheLastOneWins(TorrentStatus last)
    {
        await using var engine = await CreateEngineAsync();
        List<string> ids = await AddAsync(engine, 30, settled: false);

        var actions = new List<Task>();
        for (int i = 0; i < 6; i++)
        {
            actions.Add(engine.PauseAsync(ids));
            await Task.Delay(i * 15);
            actions.Add(engine.StartAsync(ids));
            await Task.Delay(i * 10);
        }

        actions.Add(last switch
        {
            TorrentStatus.Paused => engine.PauseAsync(ids),
            TorrentStatus.Queued => engine.QueueAsync(ids),
            _ => engine.StartAsync(ids),
        });
        await Task.WhenAll(actions).WaitAsync(Quick);

        await WaitForAllAsync(engine, last);
        // And they stay that way: a torrent stopped while it was starting used to come back on by itself.
        await Task.Delay(1500);
        Assert.All(engine.GetSnapshots(), s => Assert.Equal(last, s.Status));
    }

    [Fact]
    public async Task OneThatCannotStart_DoesNotHoldBackTheOthers()
    {
        await using var engine = await CreateEngineAsync();
        List<string> ids = await AddAsync(engine, 30);
        await engine.PauseAsync(ids);
        string broken = ids[3];
        string folder = engine.GetSnapshots().Single(s => s.Id == broken).SavePath;
        Directory.Delete(folder, recursive: true);
        await File.WriteAllTextAsync(folder, "a file where the folder should be");

        var error = await Assert.ThrowsAsync<TorrentActionException>(() => engine.StartAsync([.. ids, "GONE"]));

        Assert.Equal([broken, "GONE"], error.Failures.Select(f => f.Id).OrderBy(id => id == "GONE"));
        await WaitUntilAsync(() => engine.GetSnapshots().Where(s => s.Id != broken).All(s => s.Status == TorrentStatus.Downloading));
        Assert.Equal(TorrentStatus.Paused, engine.GetSnapshots().Single(s => s.Id == broken).Status);
    }

    [Fact]
    public async Task PauseWhileGettingMetadata_ReallyStops()
    {
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync($"magnet:?xt=urn:btih:{new string('a', 40)}&tr={Uri.EscapeDataString(TrackerUrl)}", _root);
        Assert.Equal(TorrentStatus.FetchingMetadata, engine.GetSnapshots().Single().Status);

        await engine.PauseAsync(id);

        Assert.Equal(TorrentStatus.Paused, engine.GetSnapshots().Single().Status);
    }

    [Fact]
    public async Task Remove_HidesThemAtOnce_AndDeletesTheirFiles()
    {
        await using var engine = await CreateEngineAsync();
        List<string> ids = await AddAsync(engine, Many, complete: true);
        string[] files = Directory.GetFiles(Path.Combine(_root, "downloads"), "*.bin", SearchOption.AllDirectories);
        Assert.Equal(Many, files.Length);

        Task removing = engine.RemoveAsync(ids.Skip(1).ToList(), deleteFiles: true);
        Assert.Equal(ids[0], Assert.Single(engine.GetSnapshots()).Id);
        await removing.WaitAsync(Quick);

        Assert.Equal(ids[0], Assert.Single(engine.GetSnapshots()).Id);
        Assert.Single(files, File.Exists);
    }

    [Fact]
    public async Task RemoveRightAfterStart_ThenQuit_LeavesNothingBehind()
    {
        await using (var engine = await CreateEngineAsync())
        {
            List<string> ids = await AddAsync(engine, 30);
            await engine.PauseAsync(ids);

            // Neither action fails because of the other, whichever gets to a torrent first.
            Task both = Task.WhenAll(engine.StartAsync(ids), engine.RemoveAsync(ids.Take(20).ToList(), deleteFiles: false));
            await both.WaitAsync(Quick);
            Assert.Equal(10, engine.GetSnapshots().Count);

            // Quitting lets a removal finish.
            _ = engine.RemoveAsync(ids.Skip(20).ToList(), deleteFiles: false);
        }

        await using var restarted = await CreateEngineAsync();
        Assert.Empty(restarted.GetSnapshots());
    }

    [Fact]
    public async Task Quit_DoesNotWaitForTheTracker()
    {
        var engine = await CreateEngineAsync();
        List<string> ids = await AddAsync(engine, Many);
        _ = engine.PauseAsync(ids.Take(20).ToList());

        var watch = Stopwatch.StartNew();
        await engine.DisposeAsync();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), $"Took {watch.Elapsed}.");
    }

    public void Dispose()
    {
        _tracker.Stop();
        lock (_connections)
        {
            _connections.ForEach(c => c.Dispose());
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

    private string TrackerUrl => $"http://127.0.0.1:{((IPEndPoint)_tracker.LocalEndpoint).Port}/announce";

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await _tracker.AcceptTcpClientAsync();
                lock (_connections)
                {
                    _connections.Add(client);
                }
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The test is over.
        }
    }

    private async Task<MonoTorrentEngine> CreateEngineAsync()
    {
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = Path.Combine(_root, "data"), ListenPort = 0 });
        await engine.InitializeAsync();
        return engine;
    }

    /// <summary>Private torrents of our own random data, each in its own folder; no peers and no DHT.</summary>
    private async Task<List<string>> AddAsync(MonoTorrentEngine engine, int count, bool settled = true, bool complete = false)
    {
        string source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        var ids = new List<string>();
        for (int i = 0; i < count; i++)
        {
            string file = Path.Combine(source, $"{i}.bin");
            var data = new byte[60_000];
            new Random(i).NextBytes(data);
            await File.WriteAllBytesAsync(file, data);
            var creator = new global::MonoTorrent.TorrentCreator { Private = true };
            creator.Announces.Add([TrackerUrl]);
            byte[] torrent = (await creator.CreateAsync(new global::MonoTorrent.TorrentFileSource(file))).Encode();
            await File.WriteAllBytesAsync(file + ".torrent", torrent);
            string folder = Path.Combine(_root, "downloads", i.ToString());
            Directory.CreateDirectory(folder);
            if (complete)
            {
                File.Copy(file, Path.Combine(folder, $"{i}.bin"));
            }

            ids.Add(await engine.AddTorrentFileAsync(file + ".torrent", folder));
        }

        if (settled)
        {
            await WaitForAllAsync(engine, complete ? TorrentStatus.Seeding : TorrentStatus.Downloading);
        }

        return ids;
    }

    private static Task WaitForAllAsync(MonoTorrentEngine engine, TorrentStatus status) =>
        WaitUntilAsync(() => engine.GetSnapshots().All(s => s.Status == status));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the engine.");
            await Task.Delay(20);
        }
    }
}
