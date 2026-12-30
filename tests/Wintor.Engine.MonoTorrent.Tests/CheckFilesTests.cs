using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>Checking files on request (<see cref="ITorrentEngine.RecheckAsync"/>), with made-up files and no peers.</summary>
public sealed class CheckFilesTests : IDisposable
{
    private const int Piece = 16 * 1024;

    // Long enough to do something while it is checked.
    private const int Big = 24_000 * Piece;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(TorrentStatus.Seeding, TorrentStatus.Downloading)]
    [InlineData(TorrentStatus.Paused, TorrentStatus.Paused)]
    [InlineData(TorrentStatus.Queued, TorrentStatus.Queued)]
    public async Task FindsDamage_AndGoesBackToWhatItWas(TorrentStatus before, TorrentStatus damaged)
    {
        await using var engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a", 40 * Piece);
        await (before switch
        {
            TorrentStatus.Paused => engine.PauseAsync(id),
            TorrentStatus.Queued => engine.QueueAsync(id),
            _ => Task.CompletedTask,
        });

        // Nothing is wrong.
        Task checking = engine.RecheckAsync([id]);
        TorrentSnapshot meanwhile = engine.GetSnapshots().Single();
        Assert.Equal(TorrentStatus.Checking, meanwhile.Status);
        Assert.True(meanwhile.IsComplete);
        Assert.Equal(before == TorrentStatus.Seeding, meanwhile.FileWork!.ThenRuns);
        await checking;
        await WaitUntilAsync(() => engine.GetSnapshots().Single() is { Progress: 1, FileWork: null } s && s.Status == before);

        // One byte is.
        await using (FileStream file = File.Open(PathOf("a"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            file.Position = 3 * Piece + 5;
            int was = file.ReadByte();
            file.Position--;
            file.WriteByte((byte)(was ^ 1));
        }

        await engine.RecheckAsync([id]);
        await WaitUntilAsync(() => engine.GetSnapshots().Single().Status == damaged);
        Assert.Equal(39 / 40.0, engine.GetSnapshots().Single().Progress, 3);
        await Task.Delay(500);
        Assert.Equal(damaged, engine.GetSnapshots().Single().Status);
    }

    [Fact]
    public async Task Several_AreCheckedOneAfterTheOther_AndKeepWhatTheyHadMeanwhile()
    {
        await using var engine = await CreateEngineAsync();
        string[] ids = [await SeedAsync(engine, "a", Big), await SeedAsync(engine, "b", Big / 2), await SeedAsync(engine, "c", Piece)];
        await engine.PauseAsync(ids[1]);

        Task checking = engine.RecheckAsync(ids);
        var progress = new List<double>();
        while (!checking.IsCompleted)
        {
            IReadOnlyList<TorrentSnapshot> snapshots = engine.GetSnapshots();
            Assert.All(snapshots, s => Assert.True(s.IsComplete));
            List<double> underway = snapshots.Where(s => s.FileWork?.Progress is not null).Select(s => s.FileWork!.Progress!.Value).ToList();
            Assert.True(underway.Count <= 1, "Several at once.");
            progress.AddRange(underway);
            await Task.Delay(10);
        }

        await checking;
        Assert.Contains(progress, p => p is > 0.05 and < 0.95);
        await WaitUntilAsync(() => StatusesOf(engine, ids).SequenceEqual([TorrentStatus.Seeding, TorrentStatus.Paused, TorrentStatus.Seeding]));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EndedOnTheWay_GoesOnWithWhatItHad(bool pause)
    {
        await using var engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a", Big);
        string waiting = await SeedAsync(engine, "b", Piece);
        Task checking = engine.RecheckAsync([id]);
        await WaitUntilAsync(() => Underway(engine, id));
        Task alsoChecking = engine.RecheckAsync([waiting]);

        // The one that only waits, first.
        await engine.CancelRecheckAsync([waiting]);
        await alsoChecking;
        await WaitUntilAsync(() => engine.GetSnapshots().Single(s => s.Id == waiting).Status == TorrentStatus.Seeding);
        Assert.True(Underway(engine, id), "The check was over too soon; the test proves nothing.");

        await (pause ? engine.PauseAsync(id) : engine.CancelRecheckAsync([id]));
        await checking;
        await WaitUntilAsync(() => engine.GetSnapshots().Single(s => s.Id == id) is { Progress: 1, FileWork: null } s
            && s.Status == (pause ? TorrentStatus.Paused : TorrentStatus.Seeding));
    }

    [Fact]
    public async Task ClosedInTheMiddle_IsCheckedAfterTheRestart()
    {
        string id;
        Task checking;
        await using (var engine = await CreateEngineAsync())
        {
            id = await SeedAsync(engine, "a", Big);
            await engine.PauseAsync(id);
            checking = engine.RecheckAsync([id]);
            await WaitUntilAsync(() => Underway(engine, id));
        }

        await checking;
        await using var restarted = await CreateEngineAsync();
        TorrentSnapshot snapshot = restarted.GetSnapshots().Single();
        Assert.Equal(TorrentStatus.Checking, snapshot.Status);
        Assert.True(snapshot.IsComplete);
        await WaitUntilAsync(() => restarted.GetSnapshots().Single() is { Status: TorrentStatus.Paused, IsComplete: true, FileWork: null });
    }

    [Fact]
    public async Task Removed_WhileItIsChecked()
    {
        await using var engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a", Big);
        Task checking = engine.RecheckAsync([id]);
        await WaitUntilAsync(() => Underway(engine, id));

        await engine.RemoveAsync(id, deleteFiles: true).WaitAsync(TimeSpan.FromSeconds(5));

        await checking;
        Assert.Empty(engine.GetSnapshots());
        Assert.False(File.Exists(PathOf("a")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FilesGoneAndPutBack_AreFoundByAsking(bool pause)
    {
        await using var engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a", 4 * Piece);
        if (pause)
        {
            await engine.PauseAsync(id);
        }

        File.Move(PathOf("a"), PathOf("a") + ".away");

        await engine.RecheckAsync([id]);
        TorrentSnapshot missing = engine.GetSnapshots().Single();
        Assert.Equal(TorrentProblem.FilesMissing, missing.Problem);
        Assert.True(missing.IsComplete, "It forgot what it had.");
        await Task.Delay(500);
        Assert.False(File.Exists(PathOf("a")), "It downloads everything again without being asked.");

        File.Move(PathOf("a") + ".away", PathOf("a"));
        await engine.RecheckAsync([id]);
        await WaitUntilAsync(() => engine.GetSnapshots().Single().Status == (pause ? TorrentStatus.Paused : TorrentStatus.Seeding));
        Assert.True(engine.GetSnapshots().Single().IsComplete);
    }

    [Fact]
    public async Task FileThatCannotBeRead_IsReported_AndNothingIsForgotten()
    {
        await using var engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a", 4 * Piece);
        await engine.PauseAsync(id);
        using (new FileStream(PathOf("a"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            var error = await Assert.ThrowsAsync<TorrentActionException>(() => engine.RecheckAsync([id]));
            Assert.Equal(id, error.Failures.Single().Id);
        }

        Assert.True(engine.GetSnapshots().Single() is { Status: TorrentStatus.Paused, IsComplete: true, FileWork: null });
    }

    [Fact]
    public async Task MagnetWithoutFiles_IsRefused_AndGoesOn()
    {
        await using var engine = await CreateEngineAsync();
        string id = await engine.AddMagnetAsync("magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c&dn=Big+Buck+Bunny", _root);
        Assert.False(engine.GetSnapshots().Single().HasMetadata);

        await Assert.ThrowsAsync<TorrentActionException>(() => engine.RecheckAsync([id]));

        await WaitUntilAsync(() => engine.GetSnapshots().Single().Status == TorrentStatus.FetchingMetadata);
    }

    private static bool Underway(MonoTorrentEngine engine, string id) =>
        engine.GetSnapshots().Single(s => s.Id == id).FileWork?.Progress > 0;

    private static IEnumerable<TorrentStatus> StatusesOf(MonoTorrentEngine engine, string[] ids) =>
        ids.Select(id => engine.GetSnapshots().Single(s => s.Id == id).Status);

    private string PathOf(string name) => Path.Combine(_root, "files", name + ".bin");

    /// <summary>A torrent of one file that is there, seeding.</summary>
    private async Task<string> SeedAsync(MonoTorrentEngine engine, string name, long size)
    {
        Directory.CreateDirectory(Path.Combine(_root, "files"));
        await using (FileStream file = File.Create(PathOf(name)))
        {
            var start = new byte[Piece];
            Random.Shared.NextBytes(start);
            await file.WriteAsync(start);
            file.SetLength(size);
        }

        string torrentPath = Path.Combine(_root, name + ".torrent");
        var torrent = await new TorrentCreator(TorrentType.V1Only) { PieceLength = Piece }.CreateAsync(new TorrentFileSource(PathOf(name)));
        await File.WriteAllBytesAsync(torrentPath, torrent.Encode());
        string id = await engine.AddTorrentFileAsync(torrentPath, Path.Combine(_root, "files"));
        await WaitUntilAsync(() => engine.GetSnapshots().Single(s => s.Id == id).Status == TorrentStatus.Seeding);
        return id;
    }

    private async Task<MonoTorrentEngine> CreateEngineAsync()
    {
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = Path.Combine(_root, "data"), ListenPort = FreePort() });
        await engine.InitializeAsync();
        return engine;
    }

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
}
