using MonoTorrent;
using MonoTorrent.Client;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Tests.Network;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>Seeding until a ratio or a time is reached, with made-up files and a peer on this PC.</summary>
public sealed class SeedingLimitTests : IDisposable
{
    private const int Size = 256 * 1024;

    private static readonly SeedingLimit Second = new(null, TimeSpan.FromSeconds(1));
    private static readonly SeedingLimit Hour = new(null, TimeSpan.FromHours(1));

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));
    private readonly int _port = LocalSwarm.FreePort();

    [Fact]
    public async Task Time_StopsAndSaysWhy_AlsoAfterARestart_AndTheFilesStay()
    {
        string id;
        TimeSpan seeded;
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            id = await SeedAsync(engine, "a");
            string other = await SeedAsync(engine, "b");
            await engine.SetSeedingLimitAsync([id], Second);
            await ReachedAsync(engine, id);

            Assert.Equal(SeedingStop.Time, Of(engine, id).Seeding.Stop);
            Assert.Equal(TorrentStatus.Seeding, Of(engine, other).Status);
            Assert.True(File.Exists(Path.Combine(_root, "files", "a.bin")));
            seeded = Of(engine, id).Seeding.Time;
        }

        await using MonoTorrentEngine restarted = await CreateEngineAsync();
        await Task.Delay(1500);
        TorrentSnapshot t = Of(restarted, id);
        Assert.True(t.IsSeedingLimitReached);
        Assert.Equal((SeedingStop.Time, Second), (t.Seeding.Stop, t.Seeding.OwnLimit));
        Assert.True(t.Seeding.Time >= seeded);
    }

    [Fact]
    public async Task StartedAgain_SeedsUpToTheLimitOnceMore()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a");
        await engine.SetSeedingLimitAsync([id], new SeedingLimit(null, TimeSpan.FromSeconds(2)));
        await ReachedAsync(engine, id);
        TimeSpan first = Of(engine, id).Seeding.Time;

        await engine.StartAsync(id);
        await WaitAsync(() => Of(engine, id).Status == TorrentStatus.Seeding);
        await ReachedAsync(engine, id);

        Assert.InRange(Of(engine, id).Seeding.Time - first, TimeSpan.FromSeconds(1.9), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task HigherLimit_GoesOn_ButNotWhatTheUserPaused()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "a");
        string paused = await SeedAsync(engine, "b");
        await engine.PauseAsync(paused);
        await engine.SetSeedingLimitAsync([id, paused], Second);
        await ReachedAsync(engine, id);

        await engine.SetSeedingLimitAsync([id, paused], Hour);
        await WaitAsync(() => Of(engine, id).Status == TorrentStatus.Seeding);
        Assert.Equal(TorrentStatus.Paused, Of(engine, paused).Status);

        // It has seeded longer than that already.
        await engine.SetSeedingLimitAsync([id], Second);
        await ReachedAsync(engine, id);
    }

    [Fact]
    public async Task GeneralLimit_IsForThoseWithoutTheirOwn()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string general = await SeedAsync(engine, "a");
        string endless = await SeedAsync(engine, "b");
        await engine.SetSeedingLimitAsync([endless], SeedingLimit.None);
        await engine.SetGeneralSeedingLimitAsync(Second);
        await ReachedAsync(engine, general);
        Assert.Equal((null, Second), (Of(engine, general).Seeding.OwnLimit, Of(engine, general).Seeding.Limit));
        Assert.Equal(TorrentStatus.Seeding, Of(engine, endless).Status);

        await engine.SetGeneralSeedingLimitAsync(SeedingLimit.None);
        await WaitAsync(() => Of(engine, general).Status == TorrentStatus.Seeding);
    }

    [Fact]
    public async Task GeneralLimit_SetBeforeTheStart_AppliesToWhatWasSeededBefore_AndForgetsNothing()
    {
        string general, own;
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            general = await SeedAsync(engine, "a");
            own = await SeedAsync(engine, "b");
            await engine.SetSeedingLimitAsync([own], Hour);
            await engine.SetGeneralSeedingLimitAsync(Second);
            await ReachedAsync(engine, general);
        }

        // As the app does it: the limit first, then the start. What the general limit stopped stays so.
        await using MonoTorrentEngine restarted = await CreateEngineAsync(Second);
        await WaitAsync(() => Of(restarted, own).Status == TorrentStatus.Seeding);
        await Task.Delay(1500);
        Assert.True(Of(restarted, general).IsSeedingLimitReached);
        Assert.Equal((null, Second), (Of(restarted, general).Seeding.OwnLimit, Of(restarted, general).Seeding.Limit));
        Assert.Equal((TorrentStatus.Seeding, Hour), (Of(restarted, own).Status, Of(restarted, own).Seeding.OwnLimit));

        // Back to "as in Settings": the general limit has been passed long ago.
        await restarted.SetSeedingLimitAsync([own], null);
        await ReachedAsync(restarted, own);
        // "No limit" outranks it.
        await restarted.SetSeedingLimitAsync([own], SeedingLimit.None);
        await WaitAsync(() => Of(restarted, own).Status == TorrentStatus.Seeding);
    }

    [Fact]
    public async Task Ratio_CountsWhatOthersGot_OverSessions()
    {
        string id;
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            id = await SeedAsync(engine, "a");
            await engine.SetSeedingLimitAsync([id], new SeedingLimit(1.5, null));
            await DownloadAsync("a", 1);
            await WaitAsync(() => Of(engine, id).Seeding.Uploaded >= Size);
            Assert.Equal(TorrentStatus.Seeding, Of(engine, id).Status);
        }

        await using MonoTorrentEngine restarted = await CreateEngineAsync();
        await WaitAsync(() => Of(restarted, id).Status == TorrentStatus.Seeding);
        Assert.InRange(Of(restarted, id).ShareRatio, 1, 1.4);
        await DownloadAsync("a", 2);
        await ReachedAsync(restarted, id);
        Assert.Equal(SeedingStop.Ratio, Of(restarted, id).Seeding.Stop);
        Assert.Equal(Of(restarted, id).Seeding.Uploaded, (await restarted.GetDetailsAsync(id))!.Transfer.Uploaded);
    }

    [Fact]
    public async Task Removed_IsForgotten_AndABrokenFileDoesNoHarm()
    {
        string path = Path.Combine(_root, "data", "seeding.json");
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            string id = await SeedAsync(engine, "a");
            await engine.SetSeedingLimitAsync([id], Hour);
            Assert.Contains(id, await File.ReadAllTextAsync(path));
            await engine.RemoveAsync(id, deleteFiles: false);
            Assert.DoesNotContain(id, await File.ReadAllTextAsync(path));
            await SeedAsync(engine, "b");
        }

        await File.WriteAllTextAsync(path, "{ broken");
        await using MonoTorrentEngine restarted = await CreateEngineAsync();
        await WaitAsync(() => restarted.GetSnapshots().Single().Status == TorrentStatus.Seeding);
    }

    private static Task ReachedAsync(MonoTorrentEngine engine, string id) => WaitAsync(() => Of(engine, id).IsSeedingLimitReached);

    private static TorrentSnapshot Of(MonoTorrentEngine engine, string id) => engine.GetSnapshots().Single(t => t.Id == id);

    private static Task WaitAsync(Func<bool> condition) => LocalSwarm.WaitAsync(condition);

    private async Task<string> SeedAsync(MonoTorrentEngine engine, string name)
    {
        string files = Path.Combine(_root, "files");
        Directory.CreateDirectory(files);
        var data = new byte[Size];
        Random.Shared.NextBytes(data);
        await File.WriteAllBytesAsync(Path.Combine(files, name + ".bin"), data);
        string torrent = Path.Combine(_root, name + ".torrent");
        await new TorrentCreator(TorrentType.V1Only).CreateAsync(new TorrentFileSource(Path.Combine(files, name + ".bin")), torrent);
        string id = await engine.AddTorrentFileAsync(torrent, files);
        await WaitAsync(() => Of(engine, id).Status == TorrentStatus.Seeding);
        return id;
    }

    /// <summary>Somebody downloads all of it.</summary>
    private async Task DownloadAsync(string name, int number)
    {
        using var other = new ClientEngine(new EngineSettingsBuilder
        {
            CacheDirectory = Path.Combine(_root, $"cache{number}"),
            AllowLocalPeerDiscovery = false,
            AllowPortForwarding = false,
            DhtEndPoint = null,
            ListenEndPoints = [],
        }.ToSettings());
        TorrentManager manager = await other.AddAsync(await Torrent.LoadAsync(Path.Combine(_root, name + ".torrent")), Path.Combine(_root, $"leech{number}"));
        await manager.StartAsync();
        await WaitAsync(() => manager.State == TorrentState.Downloading);
        await manager.AddPeerAsync(new PeerInfo(new Uri($"ipv4://127.0.0.1:{_port}")));
        await WaitAsync(() => manager.Complete);
        await other.StopAllAsync(TimeSpan.FromSeconds(1));
    }

    private async Task<MonoTorrentEngine> CreateEngineAsync(SeedingLimit? general = null)
    {
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = Path.Combine(_root, "data"), ListenPort = _port });
        await engine.SetGeneralSeedingLimitAsync(general ?? SeedingLimit.None);
        await engine.InitializeAsync();
        return engine;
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
