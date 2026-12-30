using System.Net;
using System.Net.Sockets;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>
/// Exercises the adapter against the real MonoTorrent engine. No peers are needed:
/// a magnet link stays in the metadata phase, which is enough to test add/pause/remove/persistence.
/// </summary>
public sealed class MonoTorrentEngineTests : IDisposable
{
    // Big Buck Bunny (Blender Foundation, CC BY 3.0) — a legal, well-known test torrent.
    private const string Magnet = "magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c&dn=Big+Buck+Bunny";
    private const string Id = "DD8255ECDC7CA55FB0BBF81323D87062DB1F6D1C";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    private string DownloadDir => Path.Combine(_root, "downloads");

    [Fact]
    public async Task AddMagnet_AppearsInSnapshots()
    {
        await using var engine = await CreateEngineAsync();

        string id = await engine.AddMagnetAsync(Magnet, DownloadDir);

        Assert.Equal(Id, id, ignoreCase: true);
        TorrentSnapshot snapshot = Assert.Single(engine.GetSnapshots());
        Assert.Equal(id, snapshot.Id);
        Assert.Equal("Big Buck Bunny", snapshot.Name);
    }

    [Fact]
    public async Task AddingSameMagnetTwice_ReturnsSameTorrent()
    {
        await using var engine = await CreateEngineAsync();

        string first = await engine.AddMagnetAsync(Magnet, DownloadDir);
        string second = await engine.AddMagnetAsync("  " + Magnet + "  ", DownloadDir);

        Assert.Equal(first, second);
        Assert.Single(engine.GetSnapshots());
    }

    [Fact]
    public async Task Remove_DeletesTorrentFromList()
    {
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync(Magnet, DownloadDir);

        await engine.RemoveAsync(id, deleteFiles: true);

        Assert.Empty(engine.GetSnapshots());
    }

    [Fact]
    public async Task Restart_RestoresTorrentsAndKeepsPausedOnesPaused()
    {
        int port = GetFreePort();
        string id;
        await using (var engine = await CreateEngineAsync(port))
        {
            id = await engine.AddMagnetAsync(Magnet, DownloadDir);
            await engine.PauseAsync(id);
        }

        await using var restarted = await CreateEngineAsync(port);

        TorrentSnapshot snapshot = Assert.Single(restarted.GetSnapshots());
        Assert.Equal(id, snapshot.Id);
        Assert.Equal(TorrentStatus.Paused, snapshot.Status);
    }

    [Fact]
    public async Task Queue_StopsTheTorrentAndShowsItAsQueued()
    {
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync(Magnet, DownloadDir);

        await engine.QueueAsync(id);

        Assert.Equal(TorrentStatus.Queued, Assert.Single(engine.GetSnapshots()).Status);

        await engine.StartAsync(id);

        Assert.NotEqual(TorrentStatus.Queued, Assert.Single(engine.GetSnapshots()).Status);
    }

    [Fact]
    public async Task AddQueued_DoesNotStartAndStaysQueuedAfterARestart()
    {
        int port = GetFreePort();
        string id;
        await using (var engine = await CreateEngineAsync(port))
        {
            id = await engine.AddMagnetAsync(Magnet, DownloadDir, AddAs.Queued);
            Assert.Equal(TorrentStatus.Queued, Assert.Single(engine.GetSnapshots()).Status);
        }

        await using var restarted = await CreateEngineAsync(port);

        TorrentSnapshot snapshot = Assert.Single(restarted.GetSnapshots());
        Assert.Equal(id, snapshot.Id);
        Assert.Equal(TorrentStatus.Queued, snapshot.Status);
    }

    [Fact]
    public async Task PauseOfAQueuedTorrent_TakesItOutOfTheQueue()
    {
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync(Magnet, DownloadDir, AddAs.Queued);

        await engine.PauseAsync(id);

        Assert.Equal(TorrentStatus.Paused, Assert.Single(engine.GetSnapshots()).Status);
    }

    [Fact]
    public async Task ResumeFileInUseWhileStarting_TorrentStillGetsGoing()
    {
        // As when the state is saved at the very moment a torrent has checked its files.
        string torrentPath = await CreateTorrentFileAsync();
        string id = (await global::MonoTorrent.Torrent.LoadAsync(torrentPath)).InfoHashes.V1OrV2.ToHex();
        string resumeFolder = Path.Combine(_root, "data", "cache", "fastresume");
        Directory.CreateDirectory(resumeFolder);
        await using var engine = await CreateEngineAsync();
        Task adding;
        using (new FileStream(Path.Combine(resumeFolder, id + ".fresume"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            adding = engine.AddTorrentFileAsync(torrentPath, Path.Combine(_root, "source"));
            await WaitUntilAsync(() => engine.GetSnapshots() is [{ Status: TorrentStatus.Checking, Progress: 1 }]);
            await Task.Delay(200);
            Assert.Equal(TorrentStatus.Checking, engine.GetSnapshots().Single().Status);
        }

        await adding;
        await WaitUntilAsync(() => engine.GetSnapshots().Single().Status == TorrentStatus.Seeding);
    }

    [Theory]
    [InlineData(AddAs.Paused, TorrentStatus.Paused)]
    [InlineData(AddAs.Queued, TorrentStatus.Queued)]
    public async Task AddedFromBytesAsWaiting_NeverConnects_AndStillWaitsAfterARestart(AddAs addAs, TorrentStatus status)
    {
        using var tracker = new TcpListener(IPAddress.Loopback, 0);
        tracker.Start();
        byte[] torrent = await File.ReadAllBytesAsync(await CreateTorrentFileAsync($"http://127.0.0.1:{((IPEndPoint)tracker.LocalEndpoint).Port}/announce"));
        string id;
        await using (var engine = await CreateEngineAsync())
        {
            id = await engine.AddTorrentFileAsync(torrent, DownloadDir, new Dictionary<int, FilePriority> { [1] = FilePriority.Skip }, addAs);

            Assert.True(engine.HasTorrent(id));
            Assert.Equal(status, engine.GetSnapshots().Single().Status);
            Assert.Equal(FilePriority.Skip, (await engine.GetDetailsAsync(id))!.Files[1].Priority);
            Assert.Empty(Directory.GetFiles(Path.Combine(_root, "data"), "*.torrent"));
            Assert.Empty(Directory.GetFileSystemEntries(DownloadDir));
        }

        await using var restarted = await CreateEngineAsync();
        await Task.Delay(500);
        Assert.Equal(status, restarted.GetSnapshots().Single().Status);
        Assert.False(tracker.Pending(), "It asked its tracker.");

        await restarted.StartAsync(id);
        await WaitUntilAsync(tracker.Pending);
    }

    [Fact]
    public async Task AddingATorrentThatIsThere_ChangesNothing()
    {
        await using var engine = await CreateEngineAsync();
        string path = await CreateTorrentFileAsync();
        string id = await engine.AddTorrentFileAsync(path, DownloadDir, null, AddAs.Paused);

        // Also twice at once, as from a feed and from the user.
        byte[] torrent = await File.ReadAllBytesAsync(path);
        string other = Path.Combine(_root, "other");
        string[] ids = await Task.WhenAll(
            engine.AddTorrentFileAsync(torrent, other), engine.AddTorrentFileAsync(path, other), engine.AddTorrentFileAsync(torrent, other, null, AddAs.Queued));

        Assert.All(ids, i => Assert.Equal(id, i));
        TorrentSnapshot snapshot = engine.GetSnapshots().Single();
        Assert.Equal(TorrentStatus.Paused, snapshot.Status);
        Assert.Equal(DownloadDir, snapshot.SavePath);
        Assert.False(Directory.Exists(other));
    }

    [Fact]
    public async Task AddingTheSameTorrentTwiceAtOnce_AddsOne()
    {
        await using var engine = await CreateEngineAsync();
        string path = await CreateTorrentFileAsync();

        string[] ids = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => engine.AddTorrentFileAsync(path, DownloadDir, null, AddAs.Paused)));

        Assert.Single(ids.Distinct());
        Assert.Single(engine.GetSnapshots());
    }

    [Fact]
    public async Task RemovedAndAddedAgainAsPaused_IsPaused()
    {
        await using var engine = await CreateEngineAsync();
        string path = await CreateTorrentFileAsync();
        string id = await engine.AddTorrentFileAsync(path, DownloadDir);

        Task removing = engine.RemoveAsync(id, deleteFiles: false);
        Assert.False(engine.HasTorrent(id));
        await engine.AddTorrentFileAsync(path, DownloadDir, null, AddAs.Paused);
        await removing;

        Assert.Equal(TorrentStatus.Paused, engine.GetSnapshots().Single().Status);
    }

    [Fact]
    public async Task BytesThatAreNoTorrent_AddNothing()
    {
        await using var engine = await CreateEngineAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => engine.AddTorrentFileAsync("<html>Log in</html>"u8.ToArray(), DownloadDir));

        Assert.Empty(engine.GetSnapshots());
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, "data"), "*.torrent"));
    }

    [Fact]
    public async Task PauseAndResumeMidDownload_StillFinishes()
    {
        // MonoTorrent counts the written blocks of a piece per mode, and resuming from its pause starts a new mode
        // without resetting the piece picker: a piece caught half-written by the pause was never hash checked, never
        // asked for again, and the torrent sat at 99 % with seeds connected. A local tracker, seed and leech over
        // loopback, with our own random data, reproduce it without the network.
        const int pieceLength = 64 * 1024;
        string source = Path.Combine(_root, "swarm-source");
        Directory.CreateDirectory(source);
        var data = new byte[32 * pieceLength];
        new Random(1).NextBytes(data);
        await File.WriteAllBytesAsync(Path.Combine(source, "payload.bin"), data);

        int trackerPort = GetFreeUdpPort();
        using var tracker = new global::MonoTorrent.TrackerServer.TrackerServer { AllowUnregisteredTorrents = true };
        var listener = global::MonoTorrent.Connections.TrackerServer.TrackerListenerFactory.CreateUdp(IPAddress.Loopback, trackerPort);
        tracker.RegisterListener(listener);
        listener.Start();
        int announces = 0;
        tracker.PeerAnnounced += (_, _) => Interlocked.Increment(ref announces);

        var creator = new global::MonoTorrent.TorrentCreator { PieceLength = pieceLength };
        creator.Announces.Add([$"udp://127.0.0.1:{trackerPort}/announce"]);
        var torrent = await creator.CreateAsync(new global::MonoTorrent.TorrentFileSource(Path.Combine(source, "payload.bin")));
        string torrentPath = Path.Combine(_root, "swarm.torrent");
        await File.WriteAllBytesAsync(torrentPath, torrent.Encode());

        // The seed uploads slowly enough (about 8 s for the payload) that the pauses land in the middle of pieces.
        await using var seed = new MonoTorrentEngine(new EngineOptions
        {
            DataDirectory = Path.Combine(_root, "seed-data"),
            ListenPort = GetFreePort(),
            MaxUploadRate = 4 * pieceLength,
        });
        await seed.InitializeAsync();
        await seed.AddTorrentFileAsync(torrentPath, source);
        await WaitUntilAsync(() => seed.GetSnapshots().Single().IsComplete && Volatile.Read(ref announces) > 0);
        // MonoTorrent applies the rate limit on its second tick (1 s); until then the upload is unlimited.
        await Task.Delay(1500);

        await using var leech = await CreateEngineAsync();
        string id = await leech.AddTorrentFileAsync(torrentPath, DownloadDir);
        await WaitUntilAsync(() => leech.GetSnapshots().Single().Progress > 0);
        Assert.False(leech.GetSnapshots().Single().IsComplete, "Finished before the first pause; the test proves nothing.");

        // One pause strands a piece only now and then, so there are several.
        for (int i = 0; i < 5 && !leech.GetSnapshots().Single().IsComplete; i++)
        {
            await leech.PauseAsync(id);
            await Task.Delay(200);
            await leech.StartAsync(id);
            await Task.Delay(200);
        }

        await WaitUntilAsync(() => leech.GetSnapshots().Single().IsComplete, TimeSpan.FromSeconds(30));

        // MonoTorrent may still have it open for writing, which File.ReadAllBytes does not put up with.
        await using var file = new FileStream(Path.Combine(DownloadDir, "payload.bin"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var copy = new MemoryStream();
        await file.CopyToAsync(copy);
        Assert.Equal(data, copy.ToArray());
    }

    [Fact]
    public async Task ReadTorrentFile_ListsFilesWithoutAdding()
    {
        string torrentPath = await CreateTorrentFileAsync();
        await using var engine = await CreateEngineAsync();

        TorrentMetadata metadata = await engine.ReadTorrentFileAsync(torrentPath);

        Assert.Equal("payload", metadata.Name);
        Assert.Equal(["a.txt", "b.txt"], metadata.Files.Select(f => f.Path).Order());
        Assert.Equal(metadata.Files.Sum(f => f.Size), metadata.TotalSize);
        Assert.Empty(engine.GetSnapshots());
    }

    [Fact]
    public async Task AddTorrentFile_AppliesChosenPriorities()
    {
        string torrentPath = await CreateTorrentFileAsync();
        await using var engine = await CreateEngineAsync();
        TorrentMetadata metadata = await engine.ReadTorrentFileAsync(torrentPath);
        int a = metadata.Files.Single(f => f.Path == "a.txt").Index;
        int b = metadata.Files.Single(f => f.Path == "b.txt").Index;

        string id = await engine.AddTorrentFileAsync(
            torrentPath, DownloadDir, new Dictionary<int, FilePriority> { [a] = FilePriority.High, [b] = FilePriority.Skip });

        TorrentDetails details = (await engine.GetDetailsAsync(id))!;
        Assert.Equal(FilePriority.High, details.Files.Single(f => f.Path == "a.txt").Priority);
        Assert.Equal(FilePriority.Skip, details.Files.Single(f => f.Path == "b.txt").Priority);
    }

    [Fact]
    public async Task SkippedFiles_DoNotCountInSizeOrProgress()
    {
        // a.txt fills exactly two pieces, so no piece is shared with the skipped b.txt.
        const int pieceLength = 16 * 1024;
        string source = Path.Combine(_root, "partial-source", "payload");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), new string('a', 2 * pieceLength));
        await File.WriteAllTextAsync(Path.Combine(source, "b.txt"), new string('b', 5 * pieceLength));
        var creator = new global::MonoTorrent.TorrentCreator { PieceLength = pieceLength };
        var torrent = await creator.CreateAsync(new global::MonoTorrent.TorrentFileSource(source));
        string torrentPath = Path.Combine(_root, "partial.torrent");
        await File.WriteAllBytesAsync(torrentPath, torrent.Encode());

        // Only a.txt is on disk where the torrent is saved.
        string saveDir = Path.Combine(_root, "partial-save");
        Directory.CreateDirectory(Path.Combine(saveDir, "payload"));
        File.Copy(Path.Combine(source, "a.txt"), Path.Combine(saveDir, "payload", "a.txt"));

        await using var engine = await CreateEngineAsync();
        TorrentMetadata metadata = await engine.ReadTorrentFileAsync(torrentPath);
        int skipped = metadata.Files.Single(f => f.Path == "b.txt").Index;
        await engine.AddTorrentFileAsync(torrentPath, saveDir, new Dictionary<int, FilePriority> { [skipped] = FilePriority.Skip });
        await WaitUntilAsync(() => engine.GetSnapshots().Single().IsComplete);

        TorrentSnapshot snapshot = engine.GetSnapshots().Single();
        Assert.Equal(2 * pieceLength, snapshot.TotalSize);
        Assert.Equal(1, snapshot.Progress);
        Assert.Equal(snapshot.TotalSize, snapshot.DownloadedBytes);
    }

    [Fact]
    public async Task SetFilePriority_ChangesOneFile()
    {
        string torrentPath = await CreateTorrentFileAsync();
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddTorrentFileAsync(torrentPath, DownloadDir);
        int index = (await engine.GetDetailsAsync(id))!.Files.Single(f => f.Path == "a.txt").Index;

        await engine.SetFilePriorityAsync(id, [index], FilePriority.High);

        TorrentDetails details = (await engine.GetDetailsAsync(id))!;
        Assert.Equal(FilePriority.High, details.Files.Single(f => f.Path == "a.txt").Priority);
        Assert.Equal(FilePriority.Normal, details.Files.Single(f => f.Path == "b.txt").Priority);
    }

    [Fact]
    public async Task SetFilePriority_ChangesSeveralFilesAtOnce()
    {
        string torrentPath = await CreateTorrentFileAsync();
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddTorrentFileAsync(torrentPath, DownloadDir);

        await engine.SetFilePriorityAsync(id, [0, 1], FilePriority.Low);

        Assert.All((await engine.GetDetailsAsync(id))!.Files, f => Assert.Equal(FilePriority.Low, f.Priority));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => engine.SetFilePriorityAsync(id, [0, 2], FilePriority.High));
        Assert.All((await engine.GetDetailsAsync(id))!.Files, f => Assert.Equal(FilePriority.Low, f.Priority));
    }

    [Fact]
    public async Task Details_OfMagnet_HaveMagnetLinkAndNoFilesYet()
    {
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync(Magnet, DownloadDir);

        TorrentDetails details = (await engine.GetDetailsAsync(id))!;

        Assert.Equal(id, details.InfoHash);
        Assert.Contains("dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c", details.MagnetLink, StringComparison.OrdinalIgnoreCase);
        Assert.Null(await engine.GetDetailsAsync("0000000000000000000000000000000000000000"));
    }

    [Fact]
    public async Task SpeedLimits_ApplyToOneTorrentAndSurviveARestart()
    {
        int port = GetFreePort();
        string torrentPath = await CreateTorrentFileAsync();
        string limited, other;
        await using (var engine = await CreateEngineAsync(port))
        {
            limited = await engine.AddMagnetAsync(Magnet, DownloadDir);
            other = await engine.AddTorrentFileAsync(torrentPath, DownloadDir);

            await engine.SetSpeedLimitsAsync(limited, 512 * 1024, 64 * 1024);

            TorrentSnapshot snapshot = engine.GetSnapshots().Single(s => s.Id == limited);
            Assert.Equal(512 * 1024, snapshot.DownloadLimit);
            Assert.Equal(64 * 1024, snapshot.UploadLimit);
            Assert.False(engine.GetSnapshots().Single(s => s.Id == other).HasSpeedLimit);
        }

        await using var restarted = await CreateEngineAsync(port);
        TorrentSnapshot restored = restarted.GetSnapshots().Single(s => s.Id == limited);
        Assert.Equal(512 * 1024, restored.DownloadLimit);
        Assert.Equal(64 * 1024, restored.UploadLimit);

        await restarted.SetSpeedLimitsAsync(limited, 0, 0);
        Assert.False(restarted.GetSnapshots().Single(s => s.Id == limited).HasSpeedLimit);
    }

    [Fact]
    public async Task DeletedFiles_AreReportedAfterRestart_AndResumeRechecks()
    {
        int port = GetFreePort();
        string torrentPath = await CreateTorrentFileAsync();
        string seedDir = Path.Combine(_root, "source");
        string id;
        await using (var engine = await CreateEngineAsync(port))
        {
            // Saved where the files already are, so the hash check finds them all.
            id = await engine.AddTorrentFileAsync(torrentPath, seedDir);
            await WaitUntilAsync(() => engine.GetSnapshots().Single().IsComplete);
        }

        Directory.Delete(Path.Combine(seedDir, "payload"), recursive: true);
        await using var restarted = await CreateEngineAsync(port);

        TorrentSnapshot missing = restarted.GetSnapshots().Single();
        Assert.Equal(TorrentStatus.Error, missing.Status);
        Assert.Equal(TorrentProblem.FilesMissing, missing.Problem);

        await restarted.StartAsync(id);
        await WaitUntilAsync(() => restarted.GetSnapshots().Single().Status != TorrentStatus.Checking);

        TorrentSnapshot resumed = restarted.GetSnapshots().Single();
        Assert.Equal(TorrentProblem.None, resumed.Problem);
        Assert.Equal(0, resumed.Progress);
    }

    [Fact]
    public async Task DownloadOrder_KeepsTorrentRunning_AndSurvivesARestart()
    {
        int port = GetFreePort();
        string torrentPath = await CreateTorrentFileAsync();
        string id;
        await using (var engine = await CreateEngineAsync(port))
        {
            id = await engine.AddTorrentFileAsync(torrentPath, DownloadDir);

            await engine.SetDownloadOrderAsync(id, new DownloadOrder(Sequential: true, FirstAndLastPiecesFirst: true));

            TorrentSnapshot snapshot = engine.GetSnapshots().Single();
            Assert.Equal(new DownloadOrder(true, true), snapshot.Order);
            Assert.NotEqual(TorrentStatus.Stopped, snapshot.Status);
        }

        await using var restarted = await CreateEngineAsync(port);
        Assert.Equal(new DownloadOrder(true, true), restarted.GetSnapshots().Single().Order);

        await restarted.SetDownloadOrderAsync(id, DownloadOrder.Default);
        Assert.True(restarted.GetSnapshots().Single().Order.IsDefault);
    }

    [Fact]
    public async Task DownloadOrder_OfPausedTorrent_LeavesItPaused()
    {
        string torrentPath = await CreateTorrentFileAsync();
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddTorrentFileAsync(torrentPath, DownloadDir);
        await engine.PauseAsync(id);

        await engine.SetDownloadOrderAsync(id, new DownloadOrder(Sequential: true, FirstAndLastPiecesFirst: false));

        Assert.Contains(engine.GetSnapshots().Single().Status, new[] { TorrentStatus.Paused, TorrentStatus.Stopped });
    }

    [Fact]
    public async Task StreamFile_ServesTheFileWithRanges_AndOneFileAtATime()
    {
        string torrentPath = await CreateTorrentFileAsync();
        await using var engine = await CreateEngineAsync();
        // Saved where the files already are: complete, so the stream does not wait for peers.
        string id = await engine.AddTorrentFileAsync(torrentPath, Path.Combine(_root, "source"));
        await WaitUntilAsync(() => engine.GetSnapshots().Single().IsComplete);
        TorrentDetails details = (await engine.GetDetailsAsync(id))!;
        int a = details.Files.Single(f => f.Path == "a.txt").Index;
        int b = details.Files.Single(f => f.Path == "b.txt").Index;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };

        Uri link = await engine.StreamFileAsync(id, b);

        Assert.True(link.IsLoopback);
        Assert.Equal(70_000, (await http.GetByteArrayAsync(link)).Length);

        using var request = new HttpRequestMessage(HttpMethod.Get, link);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(100, 199);
        using HttpResponseMessage partial = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        Assert.Equal("bytes 100-199/70000", partial.Content.Headers.ContentRange?.ToString());
        Assert.Equal(new string('b', 100), await partial.Content.ReadAsStringAsync());

        Uri other = await engine.StreamFileAsync(id, a);
        Assert.Equal(new string('a', 40_000), await http.GetStringAsync(other));
        using HttpResponseMessage ended = await http.GetAsync(link);
        Assert.Equal(HttpStatusCode.NotFound, ended.StatusCode);
    }

    [Fact]
    public async Task Snapshot_PointsPlayAtTheLargestMediaFile()
    {
        string source = Path.Combine(_root, "source", "film");
        Directory.CreateDirectory(source);
        await File.WriteAllBytesAsync(Path.Combine(source, "sample.mkv"), new byte[20_000]);
        await File.WriteAllBytesAsync(Path.Combine(source, "film.mkv"), new byte[90_000]);
        await File.WriteAllBytesAsync(Path.Combine(source, "poster.jpg"), new byte[200_000]);
        var torrent = await new global::MonoTorrent.TorrentCreator().CreateAsync(new global::MonoTorrent.TorrentFileSource(source));
        string path = Path.Combine(_root, "film.torrent");
        await File.WriteAllBytesAsync(path, torrent.Encode());
        await using var engine = await CreateEngineAsync();

        string id = await engine.AddTorrentFileAsync(path, DownloadDir);

        int? index = engine.GetSnapshots().Single().MediaFileIndex;
        Assert.Equal("film.mkv", (await engine.GetDetailsAsync(id))!.Files.Single(f => f.Index == index).Path);
    }

    [Fact]
    public async Task ApplyOptions_WhileRunning_KeepsTorrents()
    {
        await using var engine = await CreateEngineAsync();
        await engine.AddMagnetAsync(Magnet, DownloadDir);

        await engine.ApplyOptionsAsync(new EngineOptions
        {
            DataDirectory = Path.Combine(_root, "data"),
            ListenPort = GetFreePort(),
            MaxDownloadRate = 100 * 1024,
            MaxUploadRate = 50 * 1024,
        });

        Assert.Single(engine.GetSnapshots());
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

    private async Task<MonoTorrentEngine> CreateEngineAsync(int? port = null)
    {
        var engine = new MonoTorrentEngine(new EngineOptions
        {
            DataDirectory = Path.Combine(_root, "data"),
            ListenPort = port ?? GetFreePort(),
        });
        await engine.InitializeAsync();
        return engine;
    }

    /// <summary>A two-file torrent made from our own temporary files, so no network or third-party content is needed.</summary>
    private async Task<string> CreateTorrentFileAsync(string? tracker = null)
    {
        string source = Path.Combine(_root, "source", "payload");
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "a.txt"), new string('a', 40_000));
        await File.WriteAllTextAsync(Path.Combine(source, "b.txt"), new string('b', 70_000));

        var creator = new global::MonoTorrent.TorrentCreator();
        if (tracker is not null)
        {
            creator.Announces.Add([tracker]);
        }

        var torrent = await creator.CreateAsync(new global::MonoTorrent.TorrentFileSource(source));
        string path = Path.Combine(_root, "payload.torrent");
        await File.WriteAllBytesAsync(path, torrent.Encode());
        return path;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(15));
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out waiting for the engine.");
            await Task.Delay(50);
        }
    }

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static int GetFreeUdpPort()
    {
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
    }
}
