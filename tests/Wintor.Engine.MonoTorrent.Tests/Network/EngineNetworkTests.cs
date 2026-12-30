using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using MonoTorrent.Client;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Network;
using static Wintor.Engine.MonoTorrent.Tests.Network.LocalSwarm;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>What happens when the chosen adapter comes, goes and changes its address.</summary>
[Collection(NetworkCollection.Name)]
public sealed class EngineNetworkTests : IAsyncLifetime
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);

    private readonly FakeAdapters _adapters = new();
    private readonly ConcurrentQueue<string> _calls = new();
    private readonly ConcurrentQueue<NetworkStatus> _statuses = new();
    private readonly EngineNetwork _network;
    private Func<Task> _suspend = () => Task.CompletedTask;
    private Func<Task> _resume = () => Task.CompletedTask;

    public EngineNetworkTests()
    {
        _network = new EngineNetwork(
            () => CallAsync("suspend", _suspend),
            () => CallAsync("resume", _resume),
            _adapters,
            new FakeDns(),
            settleTime: Settle,
            checkInterval: TimeSpan.FromMilliseconds(50));
        _network.StatusChanged += _statuses.Enqueue;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _network.DisposeAsync();
        DhtBootstrap.Allow();
    }

    [Fact]
    public async Task NoAdapterChosen_OpensAtOnceAndIgnoresAdapters()
    {
        await _network.ConfigureAsync(null, null);

        Assert.True(_network.Gate.IsUnrestricted);
        Assert.Equal(NetworkStatus.Unrestricted, _network.Status);
        Assert.False(DhtBootstrap.IsSuppressed);
        await Task.Delay(200);
        Assert.Equal(["resume"], _calls);
    }

    [Fact]
    public async Task BeforeTheVpn_WaitsClosed_ThenOpens()
    {
        await _network.ConfigureAsync(FakeAdapters.Vpn, null);

        Assert.Null(_network.Gate.Current);
        Assert.Equal(new NetworkStatus(NetworkState.WaitingForAdapter, FakeAdapters.Vpn, NetworkWaitReason.AdapterMissing), _network.Status);
        Assert.True(DhtBootstrap.IsSuppressed);
        Assert.Empty(_calls);

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => _calls.Contains("resume"), 5);

        Assert.Equal(IPAddress.Parse("127.0.0.2"), _network.Gate.Current!.Route.Adapter!.IPv4);
        Assert.Equal(new NetworkStatus(NetworkState.Bound, FakeAdapters.Vpn), _network.Status);
        Assert.Contains(_statuses, s => s.Reason == NetworkWaitReason.Settling);
    }

    [Fact]
    public async Task AdapterReadyAtLaunch_DoesNotWait()
    {
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        var time = Stopwatch.StartNew();

        await _network.ConfigureAsync(FakeAdapters.Vpn, null);

        Assert.True(time.Elapsed < Settle);
        Assert.Equal(NetworkState.Bound, _network.Status.State);
    }

    [Fact]
    public async Task AdapterGone_ClosesTheGateBeforeStoppingTorrents_AndNeverFallsBack()
    {
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"), FakeAdapters.Ethernet("127.0.0.3"));
        await _network.ConfigureAsync(FakeAdapters.Vpn, null);
        bool? openWhileStopping = null;
        _suspend = () =>
        {
            openWhileStopping = _network.Gate.Current is not null;
            return Task.CompletedTask;
        };

        _adapters.Set(FakeAdapters.Ethernet("127.0.0.3"));
        _network.Check();

        Assert.Null(_network.Gate.Current); // already, on this thread
        await WaitAsync(() => _network.Status.Reason == NetworkWaitReason.AdapterMissing && openWhileStopping is not null, 5);
        Assert.False(openWhileStopping);
        await Task.Delay(500);
        Assert.Null(_network.Gate.Current);
        Assert.Equal(["resume", "suspend"], _calls);
    }

    [Fact]
    public async Task FlappingAdapter_OpensOnlyAfterItSettles()
    {
        await _network.ConfigureAsync(FakeAdapters.Vpn, null);
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => _network.Status.Reason == NetworkWaitReason.Settling, 5);

        _adapters.Set(FakeAdapters.VpnAdapter(null));

        await WaitAsync(() => _network.Status.Reason == NetworkWaitReason.NoAddress, 5);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task VpnReturnsWhileTorrentsStop_TheyStopFirst()
    {
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await _network.ConfigureAsync(FakeAdapters.Vpn, null);
        var stopped = new TaskCompletionSource();
        _suspend = () => stopped.Task;

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.3"));
        await WaitAsync(() => _calls.Contains("suspend"), 5);
        await Task.Delay(Settle * 2);
        Assert.Null(_network.Gate.Current);

        stopped.SetResult();
        await WaitAsync(() => _calls.Count == 3, 5);
        Assert.Equal(IPAddress.Parse("127.0.0.3"), _network.Gate.Current!.Route.Adapter!.IPv4);
    }

    [Fact]
    public async Task FailingCallback_DoesNotStopTheWatch()
    {
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        _suspend = _resume = () => throw new InvalidOperationException();
        _network.StatusChanged += _ => throw new InvalidOperationException();
        await _network.ConfigureAsync(FakeAdapters.Vpn, null);

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.3"));

        await WaitAsync(() => _network.Gate.Current?.Route.Adapter?.IPv4?.ToString() == "127.0.0.3", 5);
    }

    [Fact]
    public async Task ChoosingAnotherNetwork_ClosesTheOldOneAtOnce()
    {
        await _network.ConfigureAsync(null, null);
        GateSession old = _network.Gate.Session;

        Task switching = _network.ConfigureAsync(FakeAdapters.Vpn, null);

        Assert.True(old.Closing.IsCancellationRequested);
        Assert.True(DhtBootstrap.IsSuppressed);
        await switching;
        Assert.Null(_network.Gate.Current);
        Assert.Equal(["resume", "suspend"], _calls);
    }

    [Fact]
    public async Task NewAddress_TorrentsGoOnFromIt_AndPausedOnesStayPaused()
    {
        await using LocalSwarm swarm = await StartAsync(size: 8 << 20, seederRate: 1 << 20);
        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await _network.ConfigureAsync(FakeAdapters.Vpn, null);
        (ClientEngine engine, TorrentManager torrent) = await swarm.AddEngineAsync("a", _network.Factories, swarm.Settings("a", FreePort(), dht: true));
        TorrentManager paused = await engine.AddAsync(global::MonoTorrent.MagnetLink.Parse("magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c"), swarm.Root);
        _suspend = () => engine.StopAllAsync(TimeSpan.FromSeconds(2));
        _resume = () => torrent.StartAsync();
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Monitor.DataBytesReceived > 500_000);
        int before = swarm.Visits.Count;

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.3"));
        await WaitAsync(() => _calls.Count == 3, 10);
        Assert.True(torrent.Progress < 100);
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Progress == 100, 40);

        Assert.All(swarm.Visits.Skip(before), v => Assert.Equal(IPAddress.Parse("127.0.0.3"), v.From));
        Assert.Contains(swarm.Visits.Skip(before), v => v.Service == "peer");
        Assert.DoesNotContain(swarm.Visits, v => v.Request.Contains("event=stopped"));
        Assert.Equal(TorrentState.Stopped, paused.State);
        Assert.True(swarm.HasFile("a"));
    }

    [Fact]
    public void Choose_ExplainsWhyAnAdapterCannotBeUsed()
    {
        Assert.Equal(NetworkWaitReason.AdapterMissing, Reason(FakeAdapters.Ethernet("127.0.0.3")));
        Assert.Equal(NetworkWaitReason.AdapterDown, Reason(FakeAdapters.VpnAdapter("127.0.0.2", up: false)));
        Assert.Equal(NetworkWaitReason.NoAddress, Reason(FakeAdapters.VpnAdapter(null)));
        Assert.Equal(NetworkWaitReason.WeakHostSend, Reason(FakeAdapters.VpnAdapter("127.0.0.2", weakHostSend: true)));
        Assert.Equal(NetworkWaitReason.AddressNotUnique, Reason(FakeAdapters.VpnAdapter("127.0.0.2"), FakeAdapters.Ethernet("127.0.0.2")));
        Assert.Equal(NetworkWaitReason.None, Reason(FakeAdapters.VpnAdapter("127.0.0.2"), FakeAdapters.Ethernet("127.0.0.3")));

        static NetworkWaitReason Reason(params AdapterInfo[] adapters) => BoundAdapter.Choose(FakeAdapters.Vpn, adapters).Reason;
    }

    private Task CallAsync(string name, Func<Task> action)
    {
        _calls.Enqueue(name);
        return action();
    }
}
