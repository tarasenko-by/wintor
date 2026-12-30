using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Client;
using MonoTorrent.Connections;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Network;
using static Wintor.Engine.MonoTorrent.Tests.Network.LocalSwarm;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>The gate under a real <see cref="ClientEngine"/>: who the other side sees, and what a closed gate lets out.</summary>
[Collection(NetworkCollection.Name)]
public sealed class NetworkGateTests : IDisposable
{
    private static readonly IPAddress VpnAddress = IPAddress.Parse("127.0.0.2");

    private readonly FakeAdapters _adapters = FakeAdapters.WithVpn("127.0.0.2");
    private readonly FakeDns _dns = new() { Answers = { [TrackerHost] = IPAddress.Loopback } };
    private readonly NetworkGate _gate;
    private readonly Factories _factories;

    public NetworkGateTests()
    {
        _gate = new NetworkGate(_adapters, _dns);
        _factories = GatedFactories.Create(_gate);
        DhtBootstrap.Suppress();
    }

    public void Dispose()
    {
        _gate.Dispose();
        DhtBootstrap.Allow();
    }

    [Fact]
    public async Task Bound_EveryoneSeesOnlyTheChosenAddress()
    {
        await using LocalSwarm swarm = await StartAsync(hostNames: true);
        swarm.SaveDhtCache("a");
        using var events = new NetworkEvents();
        _gate.Open(FakeAdapters.Route("127.0.0.2"));

        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort(), dht: true));
        await torrent.StartAsync();
        // The web seed answers 404, so MonoTorrent asks it before the peer finishes the job.
        await WaitAsync(() => swarm.Visitors("web-seed").Length > 0);
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Progress == 100);
        await WaitAsync(() => new[] { "http-tracker", "udp-tracker", "dht" }.All(s => swarm.Visitors(s).Length > 0));

        Assert.All(new[] { "peer", "http-tracker", "udp-tracker", "web-seed", "dht" }, s => Assert.Equal([VpnAddress], swarm.Visitors(s)));
        Assert.Contains(TrackerHost, _dns.Questions);
        Assert.Contains(DhtBootstrap.Host, _dns.Questions);
        Assert.Empty(events.Lookups);
        Assert.True(swarm.HasFile("a"));
    }

    [Fact]
    public async Task Bound_ListensOnlyOnTheChosenAddress()
    {
        await using LocalSwarm swarm = await StartAsync();
        int port = FreePort();
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", port));
        await torrent.StartAsync();

        using var client = new TcpClient();
        await client.ConnectAsync(VpnAddress, port);
        using var other = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => other.ConnectAsync(IPAddress.Loopback, port));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ClosedFromTheStart_NothingLeaves(bool dhtCache)
    {
        await using LocalSwarm swarm = await StartAsync(hostNames: true);
        if (dhtCache)
        {
            swarm.SaveDhtCache("a");
        }

        using var events = new NetworkEvents();
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort(), dht: true));
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await Task.Delay(3000);

        Assert.Empty(events.Connects);
        Assert.Empty(events.Lookups);
        Assert.Empty(_dns.Questions);
        Assert.Empty(swarm.Visits);
    }

    [Fact]
    public async Task ClosedMidDownload_StopsAtOnceAndSaysNoGoodbye()
    {
        await using LocalSwarm swarm = await StartAsync(size: 16 << 20, seederRate: 1 << 20);
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort(), dht: true));
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Monitor.DataBytesReceived > 500_000 && swarm.Visitors("http-tracker").Length > 0);

        Assert.True(_gate.Close() > 0);
        await Task.Delay(300); // what had already arrived gets written
        int visits = swarm.Visits.Count;
        long received = torrent.Monitor.DataBytesReceived;
        Assert.True(received < 16 << 20);
        using var events = new NetworkEvents();
        await Task.Delay(2000);
        Assert.Equal(received, torrent.Monitor.DataBytesReceived);
        await torrent.StopAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(TorrentState.Stopped, torrent.State);
        Assert.Equal(visits, swarm.Visits.Count);
        Assert.Empty(events.Connects);
        Assert.DoesNotContain(swarm.Visits, v => v.Request.Contains("event=stopped"));
    }

    [Fact]
    public async Task AddressMovedToAnotherAdapter_ClosesTheGateBeforeAnyTraffic()
    {
        await using LocalSwarm swarm = await StartAsync();
        int lost = 0;
        _gate.AdapterLost += () => lost++;
        GateSession session = _gate.Open(FakeAdapters.Route("127.0.0.2"));
        _adapters.Set(FakeAdapters.Ethernet("127.0.0.2"));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            session.ConnectAsync(new IPEndPoint(IPAddress.Loopback, swarm.HttpTrackerPort), filtered: false, CancellationToken.None));

        Assert.Null(_gate.Current);
        Assert.Equal(1, lost);
        Assert.Empty(swarm.Visits);
        await Assert.ThrowsAnyAsync<Exception>(() => session.ResolveAsync(TrackerHost, AddressFamily.InterNetwork, CancellationToken.None));
        Assert.Empty(_dns.Questions);
    }

    [Fact]
    public async Task OldSession_DoesNotWorkThroughTheNextOne()
    {
        await using LocalSwarm swarm = await StartAsync();
        GateSession old = _gate.Open(NetworkRoute.Unrestricted);
        HttpClient client = old.CreateHttpClient(AddressFamily.InterNetwork, filtered: false);
        _gate.Open(FakeAdapters.Route("127.0.0.2"));

        await Assert.ThrowsAnyAsync<Exception>(() => client.GetAsync($"http://127.0.0.1:{swarm.HttpTrackerPort}/"));

        Assert.Empty(swarm.Visits);
    }

    [Fact]
    public void AdapterWithoutIPv6_RefusesIPv6()
    {
        GateSession session = _gate.Open(FakeAdapters.Route("127.0.0.2"));

        var error = Assert.Throws<SocketException>(() => session.CreateUdp(AddressFamily.InterNetworkV6));

        Assert.Equal(SocketError.NetworkUnreachable, error.SocketErrorCode);
        Assert.NotNull(_gate.Current);
    }

    [Fact]
    public async Task DisposedSockets_LeaveTheList()
    {
        await using LocalSwarm swarm = await StartAsync();
        GateSession session = _gate.Open(FakeAdapters.Route("127.0.0.2"));
        Socket socket = await session.ConnectAsync(new IPEndPoint(IPAddress.Loopback, swarm.HttpTrackerPort), filtered: false, CancellationToken.None);
        Assert.Equal(1, session.SocketCount);

        socket.Dispose();

        Assert.Equal(0, session.SocketCount);
    }

    [Fact]
    public async Task Bound_KeepsLocalDiscoveryAndPortForwardingOff()
    {
        await using LocalSwarm swarm = await StartAsync();
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        // Even when the engine's settings ask for them.
        EngineSettingsBuilder settings = swarm.Settings("a", FreePort());
        settings.AllowLocalPeerDiscovery = true;
        settings.AllowPortForwarding = true;
        GatedLocalPeerDiscovery? discovery = null;
        GatedPortForwarder? forwarder = null;
        Factories factories = _factories
            .WithLocalPeerDiscoveryCreator(() => discovery = new GatedLocalPeerDiscovery(_gate))
            .WithPortForwarderCreator(() => forwarder = new GatedPortForwarder(_gate));

        (ClientEngine engine, TorrentManager torrent) = await swarm.AddEngineAsync("a", factories, settings);
        await torrent.StartAsync();

        Assert.Equal(ListenerStatus.NotListening, discovery!.Status);
        Assert.False(forwarder!.Active);
        Assert.Empty(engine.PortMappings.Pending);
    }

    [Fact]
    public async Task Tunnel_CarriesTcpAndRefusesTheRest()
    {
        await using LocalSwarm swarm = await StartAsync(hostNames: true);
        swarm.SaveDhtCache("a");
        // Nobody listens at the proxy's address: the engine must not go around it.
        var tunnel = new FakeTunnel(new IPEndPoint(IPAddress.Loopback, FreePort()));
        using var events = new NetworkEvents();
        _gate.Open(new NetworkRoute(null, tunnel));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort(), dht: true));
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => events.Connects.Length > 2);
        await Task.Delay(1000);

        Assert.Empty(swarm.Visits);
        Assert.Empty(events.Lookups);
        Assert.Empty(_dns.Questions);
        Assert.Throws<SocketException>(() => _gate.Session.CreateUdp(AddressFamily.InterNetwork));
        Assert.Throws<SocketException>(() => _gate.Session.Listen(new IPEndPoint(IPAddress.Any, 0)));
    }

    [Fact]
    public async Task Tunnel_GetsHostNamesUnresolved()
    {
        await using LocalSwarm swarm = await StartAsync();
        var tunnel = new FakeTunnel(new IPEndPoint(IPAddress.Loopback, swarm.HttpTrackerPort));
        _gate.Open(new NetworkRoute(FakeAdapters.Route("127.0.0.2").Adapter, tunnel));

        using HttpClient client = GatedHttp.CreateClient(_gate, AddressFamily.InterNetwork, filtered: false);
        using HttpResponseMessage response = await client.GetAsync($"http://{TrackerHost}:80/announce");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new DnsEndPoint(TrackerHost, 80, AddressFamily.InterNetwork), Assert.Single(tunnel.Destinations));
        Assert.Equal([VpnAddress], swarm.Visitors("http-tracker"));
        Assert.Empty(_dns.Questions);
    }

    [Fact]
    public async Task Filter_SkipsBlockedPeersWithoutWaiting()
    {
        await using LocalSwarm swarm = await StartAsync();
        _gate.Filter = IpFilterParser.Parse("127.0.1.0/24").Filter;
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort()));
        await torrent.StartAsync();
        await WaitAsync(() => torrent.State == TorrentState.Downloading);
        using var events = new NetworkEvents();

        await torrent.AddPeersAsync(Enumerable.Range(1, 40).Select(i => new PeerInfo(new Uri($"ipv4://127.0.1.{i}:9"))));
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Progress == 100);

        Assert.Equal(0, torrent.Peers.Available);
        Assert.DoesNotContain(events.Connects, c => c.Contains("127,0,1,"));
    }

    [Fact]
    public async Task Filter_CoversWebSeedsAndDhtButNotTrackers()
    {
        await using LocalSwarm swarm = await StartAsync();
        swarm.SaveDhtCache("a");
        _gate.Filter = IpFilterParser.Parse("127.0.0.1").Filter;
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort(), dht: true));
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => swarm.Visitors("http-tracker").Length > 0 && swarm.Visitors("udp-tracker").Length > 0);
        await Task.Delay(1500);

        Assert.Empty(swarm.Visitors("web-seed"));
        Assert.Empty(swarm.Visitors("dht"));
        Assert.Empty(swarm.Visitors("peer"));
    }

    [Fact]
    public async Task Filter_TurnsIncomingPeersAway()
    {
        await using LocalSwarm swarm = await StartAsync();
        int port = FreePort();
        _gate.Filter = IpFilterParser.Parse("127.0.0.9").Filter;
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", port));
        await torrent.StartAsync();

        Assert.True(await IsHungUpAsync("127.0.0.9"));
        Assert.False(await IsHungUpAsync("127.0.0.8"));

        async Task<bool> IsHungUpAsync(string from)
        {
            using var client = new TcpClient(new IPEndPoint(IPAddress.Parse(from), 0));
            await client.ConnectAsync(VpnAddress, port);
            using var timeout = new CancellationTokenSource(1000);
            try
            {
                return await client.GetStream().ReadAsync(new byte[1], timeout.Token) == 0;
            }
            catch (IOException)
            {
                return true;
            }
            catch (OperationCanceledException)
            {
                return false; // still waiting for our handshake
            }
        }
    }

    [Fact]
    public async Task NewFilter_EndsConnectionsItForbids()
    {
        await using LocalSwarm swarm = await StartAsync(size: 16 << 20, seederRate: 1 << 20);
        _gate.Open(FakeAdapters.Route("127.0.0.2"));
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", FreePort()));
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Monitor.DataBytesReceived > 100_000);

        _gate.Filter = IpFilterParser.Parse("127.0.0.1").Filter;

        await WaitAsync(() => torrent.OpenConnections == 0, seconds: 5);
        Assert.NotNull(_gate.Current);
    }

    [Fact]
    public async Task Unrestricted_WorksOverBothFamiliesAndSystemDns()
    {
        await using LocalSwarm swarm = await StartAsync();
        DhtBootstrap.Allow();
        _gate.Open(NetworkRoute.Unrestricted);
        int port = FreePort();
        int trackerV6 = swarm.ServeHttp("tracker-v6", _ => null, IPAddress.IPv6Loopback);
        (_, TorrentManager torrent) = await swarm.AddEngineAsync("a", _factories, swarm.Settings("a", port));
        await torrent.StartAsync();
        await swarm.AddSeederAsync(torrent);
        await WaitAsync(() => torrent.Progress == 100);

        using var v4 = new TcpClient();
        await v4.ConnectAsync(IPAddress.Loopback, port);
        using var v6 = new TcpClient(AddressFamily.InterNetworkV6);
        await v6.ConnectAsync(IPAddress.IPv6Loopback, port);
        using HttpClient client = GatedHttp.CreateClient(_gate, AddressFamily.InterNetworkV6, filtered: false);
        using HttpResponseMessage response = await client.GetAsync($"http://localhost:{trackerV6}/");

        Assert.Equal([IPAddress.Loopback], swarm.Visitors("peer"));
        Assert.Equal([IPAddress.IPv6Loopback], swarm.Visitors("tracker-v6"));
        Assert.Empty(_dns.Questions);
        // Trackers tell clients apart by it.
        Assert.Contains("User-Agent: MO3002", swarm.Visits.First(v => v.Service == "http-tracker").Request);
    }

    private sealed class FakeTunnel(EndPoint server) : ITcpTunnel
    {
        public List<EndPoint> Destinations { get; } = [];

        public EndPoint Server => server;

        public Task CheckAsync(Socket socket, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task OpenAsync(Socket socket, EndPoint destination, CancellationToken cancellationToken)
        {
            Destinations.Add(destination);
            return Task.CompletedTask;
        }
    }
}
