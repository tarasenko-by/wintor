using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Wintor.Core;
using Wintor.Core.Feeds;
using Wintor.Engine.MonoTorrent.Network;
using static Wintor.Engine.MonoTorrent.Tests.Network.LocalSwarm;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>HTTP for feeds: through the torrents' network or not at all.</summary>
[Collection(NetworkCollection.Name)]
public sealed class EngineHttpTests : IDisposable
{
    private const string Feed = "<rss version=\"2.0\"><channel><title>T</title><item><title>A</title><link>http://127.0.0.1/a.torrent</link></item></channel></rss>";

    private readonly FakeAdapters _adapters = new();
    private readonly FakeDns _dns = new();

    public void Dispose() => DhtBootstrap.Allow();

    [Fact]
    public async Task ClosedNetwork_GivesNoClient_AndSaysWhenThereIsOneAgain()
    {
        await using LocalSwarm swarm = await StartAsync();
        int port = swarm.ServeHttp("feed", _ => Encoding.UTF8.GetBytes(Feed));
        _dns.Answers["feed.wintor.test"] = IPAddress.Loopback;
        await using MonoTorrentEngine engine = Create(swarm, FakeAdapters.Vpn);
        var http = new EngineHttp(engine);
        int restored = 0;
        bool hadClient = false;
        http.Restored += () =>
        {
            hadClient = http.GetClient() is not null;
            Interlocked.Increment(ref restored);
        };
        Assert.Null(http.GetClient());

        await engine.InitializeAsync();
        Assert.Null(http.GetClient());
        Assert.Equal(0, restored);

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => restored == 1);
        Assert.True(hadClient);
        using var events = new NetworkEvents();
        FeedContent content = await new FeedDownloader(http.GetClient).GetFeedAsync(new Uri($"http://feed.wintor.test:{port}/rss"));

        Assert.Single(content.Items);
        Assert.Equal([IPAddress.Parse("127.0.0.2")], swarm.Visitors("feed"));
        Assert.Contains("feed.wintor.test", _dns.Questions);
        Assert.Empty(events.Lookups);

        HttpClient old = http.GetClient()!;
        _adapters.Set();
        await WaitAsync(() => http.GetClient() is null);
        await Assert.ThrowsAnyAsync<Exception>(() => old.GetAsync($"http://127.0.0.1:{port}/rss"));
        Assert.Single(swarm.Visits, v => v.Service == "feed");
    }

    [Fact]
    public async Task OneClient_ForBothFamilies_WithoutRedirectsCookiesAndFilter()
    {
        await using LocalSwarm swarm = await StartAsync();
        int v6 = swarm.ServeHttp("v6", _ => Encoding.ASCII.GetBytes("ok"), IPAddress.IPv6Loopback);
        int v4 = swarm.ServeHttp("v4", _ => Encoding.ASCII.GetBytes("ok"));
        using var redirect = new HttpListenerServer("HTTP/1.1 302 Found\r\nLocation: /next\r\nSet-Cookie: a=b\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
        await using MonoTorrentEngine engine = Create(swarm, null, IpFilter.Everything);
        await engine.InitializeAsync();
        HttpClient client = new EngineHttp(engine).GetClient()!;

        // "localhost" is ::1 and 127.0.0.1, and each server listens on only one of them.
        Assert.Equal("ok", await client.GetStringAsync($"http://localhost:{v6}/"));
        Assert.Equal("ok", await client.GetStringAsync($"http://localhost:{v4}/"));
        using HttpResponseMessage first = await client.GetAsync($"http://127.0.0.1:{redirect.Port}/");
        using HttpResponseMessage second = await client.GetAsync($"http://127.0.0.1:{redirect.Port}/");

        Assert.Equal(HttpStatusCode.Found, first.StatusCode);
        Assert.Equal(2, redirect.Requests.Count);
        Assert.DoesNotContain(redirect.Requests, r => r.Contains("Cookie", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AdapterList_LeavesOutWhatNobodyChooses_ConnectedFirst()
    {
        AdapterInfo Named(string name, string description, bool up, int index = 5, NetworkInterfaceType type = NetworkInterfaceType.Ethernet) =>
            new(new NetworkAdapter(Guid.NewGuid().ToString("B"), name, description, type, up, []), index, 0);
        _adapters.Set(
            Named("B off", "Card", up: false),
            Named("Z on", "Card", up: true),
            Named("A on", "Tunnel", up: true, type: (NetworkInterfaceType)53),
            Named("Loopback", "Loopback", up: true, type: NetworkInterfaceType.Loopback),
            Named("Local* 9", "Microsoft Wi-Fi Direct Virtual Adapter #2", up: false),
            Named("Internal", "WAN Miniport", up: true, index: 0));

        Assert.Equal(["A on", "Z on", "B off"], new NetworkAdapterList(_adapters).GetAll().Select(a => a.Name));
    }

    private MonoTorrentEngine Create(LocalSwarm swarm, NetworkBinding? binding, IpFilter? filter = null) => new(new EngineOptions
    {
        DataDirectory = Path.Combine(swarm.Root, "a", "data"),
        ListenPort = FreePort(),
        Binding = binding,
        IpFilter = filter ?? IpFilter.Empty,
    })
    {
        Adapters = _adapters,
        Dns = _dns,
        SettleTime = TimeSpan.FromMilliseconds(100),
        CheckInterval = TimeSpan.FromMilliseconds(50),
    };

    /// <summary>Gives every request the same raw answer.</summary>
    private sealed class HttpListenerServer : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);

        public HttpListenerServer(string answer)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    using System.Net.Sockets.TcpClient client = await _listener.AcceptTcpClientAsync();
                    var buffer = new byte[4096];
                    int length = await client.GetStream().ReadAsync(buffer);
                    Requests.Enqueue(Encoding.ASCII.GetString(buffer, 0, length));
                    await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(answer));
                }
            });
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

        public void Dispose() => _listener.Dispose();
    }
}
