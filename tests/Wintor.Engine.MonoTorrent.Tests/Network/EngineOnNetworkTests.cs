using System.Net;
using System.Net.Sockets;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Network;
using static Wintor.Engine.MonoTorrent.Tests.Network.LocalSwarm;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>Wintor's engine as the app uses it, with an adapter that comes and goes.</summary>
[Collection(NetworkCollection.Name)]
public sealed class EngineOnNetworkTests : IDisposable
{
    private const string OtherMagnet = "magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c";

    private readonly FakeAdapters _adapters = new();
    private readonly FakeDns _dns = new();
    private readonly int _port = FreePort();

    public void Dispose() => DhtBootstrap.Allow();

    [Fact]
    public async Task LaunchedBeforeTheVpn_TorrentsWait_ThenRunThroughIt()
    {
        await using LocalSwarm swarm = await StartAsync(trackerKnowsSeeder: true);
        using var events = new NetworkEvents();
        await using MonoTorrentEngine engine = Create(swarm, FakeAdapters.Vpn);
        var statuses = new List<NetworkState>();
        engine.NetworkStatusChanged += s => statuses.Add(s.State);
        await engine.InitializeAsync();
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        string paused = await engine.AddMagnetAsync(OtherMagnet, swarm.Root);
        await engine.PauseAsync(paused);
        await Task.Delay(1000);

        Assert.Equal(TorrentStatus.WaitingForNetwork, StatusOf(engine, id));
        Assert.Equal(TorrentStatus.Paused, StatusOf(engine, paused));
        Assert.Equal(NetworkWaitReason.AdapterMissing, engine.NetworkStatus.Reason);
        Assert.Empty(events.Connects);
        Assert.Empty(events.Lookups);
        Assert.Empty(_dns.Questions);
        Assert.Empty(swarm.Visits);

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => swarm.HasFile("a") && StatusOf(engine, id) == TorrentStatus.Seeding);

        Assert.Equal(TorrentStatus.Paused, StatusOf(engine, paused));
        Assert.All(swarm.Visits, v => Assert.Equal(IPAddress.Parse("127.0.0.2"), v.From));
        Assert.Equal(NetworkState.Bound, statuses[^1]);
    }

    [Fact]
    public async Task VpnGoesAndReturnsWithANewAddress_WhatTheUserWantsStays()
    {
        await using LocalSwarm swarm = await StartAsync(size: 8 << 20, seederRate: 1 << 20, trackerKnowsSeeder: true);
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await using (MonoTorrentEngine engine = Create(swarm, FakeAdapters.Vpn))
        {
            await engine.InitializeAsync();
            string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
            string other = await engine.AddMagnetAsync(OtherMagnet, swarm.Root);
            await WaitAsync(() => engine.GetSnapshots().Single(s => s.Id == id).Progress > 0);
            Assert.True(engine.GetSnapshots().Single(s => s.Id == id).Progress < 1);

            _adapters.Set(FakeAdapters.Ethernet("127.0.0.4"));
            await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.WaitingForNetwork);
            await Task.Delay(500);
            int before = swarm.Visits.Count;
            using var events = new NetworkEvents();

            // Clicks while waiting count, but nothing moves.
            await engine.PauseAsync([id, other]);
            Assert.Equal(TorrentStatus.Paused, StatusOf(engine, id));
            await engine.StartAsync([id]);
            Assert.Equal(TorrentStatus.WaitingForNetwork, StatusOf(engine, id));
            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.StreamFileAsync(id, 0));
            await Task.Delay(1500);
            Assert.Empty(events.Connects);
            Assert.Equal(before, swarm.Visits.Count);

            _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.3"));
            await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.Seeding, 40);

            Assert.True(swarm.HasFile("a"));
            Assert.Equal(TorrentStatus.Paused, StatusOf(engine, other));
            Assert.All(swarm.Visits.Skip(before), v => Assert.Equal(IPAddress.Parse("127.0.0.3"), v.From));
            Assert.DoesNotContain(swarm.Visits, v => v.Request.Contains("event=stopped"));
            using var peer = new TcpClient();
            await peer.ConnectAsync(IPAddress.Parse("127.0.0.3"), _port);
        }

        // Quitting says goodbye, through the VPN.
        Assert.Equal(IPAddress.Parse("127.0.0.3"), Assert.Single(swarm.Visits, v => v.Request.Contains("event=stopped")).From);
    }

    [Fact]
    public async Task VpnGoesWhileFilesAreChecked_TheCheckGoesOn_AndTorrentsUseTheNewAddress()
    {
        await using LocalSwarm swarm = await StartAsync(size: 256 << 20, trackerKnowsSeeder: true);
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await using MonoTorrentEngine engine = Create(swarm, FakeAdapters.Vpn);
        await engine.InitializeAsync();
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "seed"));
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.Seeding);
        string other = await engine.AddMagnetAsync(OtherMagnet, swarm.Root);

        Task checking = engine.RecheckAsync([id]);
        await WaitAsync(() => engine.GetSnapshots().Single(s => s.Id == id).FileWork?.Progress > 0);
        _adapters.Set();
        await WaitAsync(() => StatusOf(engine, other) == TorrentStatus.WaitingForNetwork);
        Assert.Equal(TorrentStatus.Checking, StatusOf(engine, id));
        await checking;
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.WaitingForNetwork);
        Assert.True(engine.GetSnapshots().Single(s => s.Id == id).IsComplete);

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.3"));
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.Seeding);
        using var peer = new TcpClient();
        await peer.ConnectAsync(IPAddress.Parse("127.0.0.3"), _port);
    }

    [Fact]
    public async Task ChoosingAnAdapterWhileRunning_EverythingMovesToIt_AlsoAPendingGoodbye()
    {
        await using LocalSwarm swarm = await StartAsync();
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await using MonoTorrentEngine engine = Create(swarm, null);
        await engine.InitializeAsync();
        Assert.Equal(NetworkStatus.Unrestricted, engine.NetworkStatus);
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        await WaitAsync(() => swarm.Visitors("http-tracker").Length > 0);
        Assert.Equal([IPAddress.Loopback], swarm.Visitors("http-tracker"));

        _ = engine.PauseAsync(id);
        await engine.ApplyOptionsAsync(Options(swarm, FakeAdapters.Vpn));
        await Task.Delay(300); // what the servers were still reading
        int before = swarm.Visits.Count;
        await engine.StartAsync(id);
        await WaitAsync(() => swarm.Visits.Skip(before).Any(v => v.Service == "http-tracker"));

        Assert.All(swarm.Visits.Skip(before), v => Assert.Equal(IPAddress.Parse("127.0.0.2"), v.From));

        // And a missing one stops everything instead of falling back.
        await engine.ApplyOptionsAsync(Options(swarm, FakeAdapters.Vpn with { AdapterId = Guid.NewGuid().ToString("B"), AdapterName = "Other" }));
        Assert.Equal(TorrentStatus.WaitingForNetwork, StatusOf(engine, id));
        Assert.Null(engine.Gate!.Current);
    }

    [Fact]
    public async Task ChoosingAnAdapterDuringLaunch_IsNotLost()
    {
        await using LocalSwarm swarm = await StartAsync();
        string id;
        await using (MonoTorrentEngine first = Create(swarm, null))
        {
            await first.InitializeAsync();
            id = await first.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        }

        await using MonoTorrentEngine engine = Create(swarm, null);
        Task launching = engine.InitializeAsync();
        await engine.ApplyOptionsAsync(Options(swarm, FakeAdapters.Vpn));
        await launching;

        Assert.Null(engine.Gate!.Current);
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.WaitingForNetwork);
    }

    [Fact]
    public async Task FilesGoneWhileWaiting_StartOnlyWhenAsked()
    {
        await using LocalSwarm swarm = await StartAsync(trackerKnowsSeeder: true);
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await using MonoTorrentEngine engine = Create(swarm, FakeAdapters.Vpn);
        await engine.InitializeAsync();
        string folder = Path.Combine(swarm.Root, "a", "download");
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, folder);
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.Seeding);

        _adapters.Set();
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.WaitingForNetwork);
        await Task.Delay(500);
        File.Delete(Path.Combine(folder, "sample.bin"));
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.Error);
        Assert.Equal(TorrentProblem.FilesMissing, engine.GetSnapshots().Single().Problem);

        _adapters.Set();
        await WaitAsync(() => engine.NetworkStatus.State == NetworkState.WaitingForAdapter);
        await Task.Delay(500);
        Assert.Equal(TorrentStatus.Error, StatusOf(engine, id));
        await engine.StartAsync(id);
        Assert.Equal(TorrentStatus.WaitingForNetwork, StatusOf(engine, id));
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => swarm.HasFile("a") && StatusOf(engine, id) == TorrentStatus.Seeding);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterQuitting_NothingGoesOnInTheBackground(bool bound)
    {
        // A tracker that never answers: goodbyes to it used to be repeated long after the engine was gone.
        await using LocalSwarm swarm = await StartAsync();
        using var silent = new TcpListener(IPAddress.Loopback, 0);
        silent.Start();
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        MonoTorrentEngine engine = Create(swarm, bound ? FakeAdapters.Vpn : null);
        await engine.InitializeAsync();
        string id = await engine.AddMagnetAsync(OtherMagnet + "&tr=" + Uri.EscapeDataString($"http://127.0.0.1:{((IPEndPoint)silent.LocalEndpoint).Port}/announce"), swarm.Root);
        await engine.PauseAsync(id);
        await engine.DisposeAsync();
        silent.Stop();

        using var events = new NetworkEvents();
        await Task.Delay(2000);

        Assert.Empty(events.Connects);
        Assert.Empty(events.Lookups);
    }

    private MonoTorrentEngine Create(LocalSwarm swarm, NetworkBinding? binding) => new(Options(swarm, binding))
    {
        Adapters = _adapters,
        Dns = _dns,
        SettleTime = TimeSpan.FromMilliseconds(300),
        CheckInterval = TimeSpan.FromMilliseconds(50),
    };

    private EngineOptions Options(LocalSwarm swarm, NetworkBinding? binding) => new()
    {
        DataDirectory = Path.Combine(swarm.Root, "a", "data"),
        ListenPort = _port,
        Binding = binding,
    };

    private static TorrentStatus StatusOf(MonoTorrentEngine engine, string id) => engine.GetSnapshots().Single(s => s.Id == id).Status;
}
