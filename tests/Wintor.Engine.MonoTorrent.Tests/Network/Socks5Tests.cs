using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Network;
using static Wintor.Engine.MonoTorrent.Tests.Network.LocalSwarm;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>Torrents through a SOCKS5 proxy, or not at all. The proxy goes out from an address of its own.</summary>
[Collection(NetworkCollection.Name)]
public sealed class Socks5Tests : IDisposable
{
    private const string Magnet = "magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c";

    private readonly FakeAdapters _adapters = new();
    private readonly FakeDns _dns = new();
    private readonly int _port = FreePort();

    public void Dispose() => DhtBootstrap.Allow();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Download_GoesOnlyThroughTheProxy(bool login)
    {
        await using LocalSwarm swarm = await StartAsync(hostNames: true, trackerKnowsSeeder: true);
        using var proxy = new SocksServer(login ? "me" : "", login ? "pass wörd" : "");
        using var events = new NetworkEvents();
        await using MonoTorrentEngine engine = Create(swarm, proxy.Options);
        await engine.InitializeAsync();
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        await WaitAsync(() => swarm.HasFile("a") && StatusOf(engine, id) == TorrentStatus.Seeding, 40);

        Assert.All(swarm.Visits, v => Assert.Equal(SocksServer.Exit, v.From));
        Assert.Empty(swarm.Visitors("udp-tracker"));
        Assert.Empty(swarm.Visitors("dht"));

        // Names travel to the proxy; nobody here asks for them.
        Assert.Contains(proxy.Requests, r => r == $"{TrackerHost}:{swarm.HttpTrackerPort}");
        Assert.DoesNotContain(events.Lookups, l => l.Contains("wintor.test"));
        Assert.Empty(_dns.Questions);

        // One "started" with a port that could be real, not one for each address family.
        (string _, IPAddress _, string request) = Assert.Single(swarm.Visits, v => v.Request.Contains("event=started"));
        Assert.Matches(@"[?&]port=[1-9]\d*(&| )", request);

        using var peer = new TcpClient();
        await Assert.ThrowsAnyAsync<SocketException>(() => peer.ConnectAsync(IPAddress.Loopback, _port));
    }

    [Theory]
    [InlineData("me", "wrong", NetworkWaitReason.ProxyLoginRefused)]
    [InlineData("", "", NetworkWaitReason.ProxyLoginRefused)]
    [InlineData(null, "", NetworkWaitReason.ProxyIncomplete)]
    public async Task WrongLoginOrNoAddress_TorrentsWait_NothingGoesDirectly(string? user, string password, NetworkWaitReason reason)
    {
        await using LocalSwarm swarm = await StartAsync(trackerKnowsSeeder: true);
        using var proxy = new SocksServer("me", "right");
        using var events = new NetworkEvents();
        ProxyOptions options = user is null ? new ProxyOptions("", 1080) : proxy.Options with { User = user, Password = password };
        await using MonoTorrentEngine engine = Create(swarm, options);
        await engine.InitializeAsync();
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        await WaitAsync(() => engine.NetworkStatus.Reason == reason);
        await Task.Delay(1000);

        Assert.Equal(TorrentStatus.WaitingForNetwork, StatusOf(engine, id));
        Assert.Null(new EngineHttp(engine).GetClient());
        Assert.Empty(swarm.Visits);

        // Asked once: more often looks like guessing the password.
        Assert.Equal(user is null ? 0 : 1, events.Connects.Length);

        await engine.ApplyOptionsAsync(Options(swarm, proxy.Options));
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.Seeding, 40);
        Assert.All(swarm.Visits, v => Assert.Equal(SocksServer.Exit, v.From));
    }

    [Fact]
    public async Task ProxyGoesAndReturns_TorrentsStopAndGoOnByThemselves()
    {
        await using LocalSwarm swarm = await StartAsync(size: 8 << 20, seederRate: 1 << 20, trackerKnowsSeeder: true);
        var proxy = new SocksServer();
        await using MonoTorrentEngine engine = Create(swarm, proxy.Options);
        await engine.InitializeAsync();
        string id = await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        await WaitAsync(() => engine.GetSnapshots().Single(s => s.Id == id).Progress > 0);

        proxy.Dispose();
        await WaitAsync(() => StatusOf(engine, id) == TorrentStatus.WaitingForNetwork, 40);
        await WaitAsync(() => engine.NetworkStatus.Reason == NetworkWaitReason.ProxyUnreachable);
        using var events = new NetworkEvents();
        await Task.Delay(1000);
        Assert.All(events.Connects, c => Assert.Contains(PortText(proxy.Options.Port), c));

        using var again = new SocksServer(port: proxy.Options.Port);
        await WaitAsync(() => swarm.HasFile("a") && StatusOf(engine, id) == TorrentStatus.Seeding, 60);
        Assert.All(swarm.Visits, v => Assert.Equal(SocksServer.Exit, v.From));
    }

    [Fact]
    public async Task NotASocks5Proxy_IsNamed()
    {
        await using LocalSwarm swarm = await StartAsync();
        int port = swarm.ServeHttp("web", _ => null);
        using var talker = new SocksServer(greeting: "HTTP/1.1 400 Bad Request\r\n\r\n");
        await using MonoTorrentEngine engine = Create(swarm, talker.Options);
        await engine.InitializeAsync();

        await WaitAsync(() => engine.NetworkStatus.Reason == NetworkWaitReason.ProxyNotSocks5);

        Assert.Null(engine.Gate!.Current);
        Assert.NotEqual(port, talker.Options.Port);
    }

    [Fact]
    public async Task ProxyBehindTheVpn_IsAskedThroughIt()
    {
        await using LocalSwarm swarm = await StartAsync(trackerKnowsSeeder: true);
        using var proxy = new SocksServer();
        _dns.Answers["proxy.wintor.test"] = IPAddress.Loopback;
        using var events = new NetworkEvents();
        await using MonoTorrentEngine engine = Create(swarm, proxy.Options with { Host = "proxy.wintor.test" }, FakeAdapters.Vpn);
        await engine.InitializeAsync();
        await engine.AddTorrentFileAsync(swarm.TorrentPath, Path.Combine(swarm.Root, "a", "download"));
        Assert.Equal(NetworkWaitReason.AdapterMissing, engine.NetworkStatus.Reason);
        Assert.Empty(events.Connects);

        _adapters.Set(FakeAdapters.VpnAdapter("127.0.0.2"));
        await WaitAsync(() => swarm.HasFile("a"), 40);

        Assert.Equal(NetworkState.Bound, engine.NetworkStatus.State);
        Assert.All(proxy.Clients, c => Assert.Equal(IPAddress.Parse("127.0.0.2"), c));
        Assert.All(swarm.Visits, v => Assert.Equal(SocksServer.Exit, v.From));
        Assert.Empty(events.Lookups);

        _adapters.Set();
        await WaitAsync(() => engine.NetworkStatus.Reason == NetworkWaitReason.AdapterMissing);
        Assert.Null(engine.Gate!.Current);
    }

    [Fact]
    public async Task Feeds_GoThroughTheProxyToo()
    {
        await using LocalSwarm swarm = await StartAsync();
        int port = swarm.ServeHttp("feed", _ => "ok"u8.ToArray());
        using var proxy = new SocksServer();
        await using MonoTorrentEngine engine = Create(swarm, proxy.Options);
        var http = new EngineHttp(engine);
        var restored = new TaskCompletionSource();
        http.Restored += () => restored.TrySetResult();
        await engine.InitializeAsync();
        await restored.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal("ok", await http.GetClient()!.GetStringAsync($"http://feed.wintor.test:{port}/"));
        Assert.Equal([SocksServer.Exit], swarm.Visitors("feed"));
        Assert.Contains($"feed.wintor.test:{port}", proxy.Requests);
    }

    [Fact]
    public async Task Destinations_AreWrittenAsTheProtocolWants()
    {
        using var proxy = new SocksServer(connects: false);
        using var gate = new NetworkGate(_adapters, _dns);
        GateSession session = gate.Open(new NetworkRoute(Tunnel: new Socks5Tunnel(proxy.Options)));
        foreach (EndPoint destination in new EndPoint[]
        {
            new IPEndPoint(IPAddress.Parse("10.1.2.3"), 80),
            new IPEndPoint(IPAddress.Parse("2001:db8::1"), 65535),
            new DnsEndPoint("bücher.example", 443),
            new DnsEndPoint("10.1.2.4", 81),
        })
        {
            // "Refused" by the destination is no trouble with the proxy.
            var error = await Assert.ThrowsAsync<SocketException>(() => session.ConnectAsync(destination, filtered: false, default));
            Assert.Equal(SocketError.ConnectionRefused, error.SocketErrorCode);
        }

        Assert.Equal(["10.1.2.3:80", "[2001:db8::1]:65535", "xn--bcher-kva.example:443", "10.1.2.4:81"], proxy.Requests);

        // The filter still knows peers by address.
        gate.Filter = IpFilter.Everything;
        await Assert.ThrowsAsync<SocketException>(() => session.ConnectAsync(new IPEndPoint(IPAddress.Parse("10.1.2.5"), 80), filtered: true, default));
        Assert.Equal(4, proxy.Requests.Count);
    }

    [Fact]
    public void Options_KeepTheLoginToThemselves()
    {
        var options = new ProxyOptions("proxy.example", 1080, "me", "secret");

        Assert.Equal("proxy.example:1080", options.ToString());
        Assert.Equal("proxy.example:1080", $"{options}");
        Assert.DoesNotContain("secret", new { options }.ToString());
        Assert.True(options.IsComplete);
        Assert.False((options with { Host = "http://proxy" }).IsComplete);
        Assert.False((options with { Port = 0 }).IsComplete);
        Assert.False((options with { Password = new string('ö', 200) }).IsComplete);
    }

    private static string PortText(int port) => $"{port >> 8},{port & 0xFF}";

    private MonoTorrentEngine Create(LocalSwarm swarm, ProxyOptions proxy, NetworkBinding? binding = null) => new(Options(swarm, proxy, binding))
    {
        Adapters = _adapters,
        Dns = _dns,
        SettleTime = TimeSpan.FromMilliseconds(300),
        CheckInterval = TimeSpan.FromMilliseconds(50),
        ProxyRetryDelay = TimeSpan.FromMilliseconds(400),
    };

    private EngineOptions Options(LocalSwarm swarm, ProxyOptions proxy, NetworkBinding? binding = null) => new()
    {
        DataDirectory = Path.Combine(swarm.Root, "a", "data"),
        ListenPort = _port,
        Binding = binding,
        Proxy = proxy,
    };

    private static TorrentStatus StatusOf(MonoTorrentEngine engine, string id) => engine.GetSnapshots().Single(s => s.Id == id).Status;

    /// <summary>A small proxy. Every name is 127.0.0.1 to it, and it goes out from <see cref="Exit"/>.</summary>
    private sealed class SocksServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly ConcurrentBag<Socket> _sockets = [];
        private readonly string _user;
        private readonly string _password;
        private readonly string? _greeting;
        private readonly bool _connects;
        private volatile bool _disposed;

        public SocksServer(string user = "", string password = "", int port = 0, string? greeting = null, bool connects = true)
        {
            (_user, _password, _greeting, _connects) = (user, password, greeting, connects);
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Options = new ProxyOptions("127.0.0.1", ((IPEndPoint)_listener.LocalEndpoint).Port, user, password);
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    Socket client = await _listener.AcceptSocketAsync();
                    _ = Task.Run(() => ServeAsync(client));
                }
            });
        }

        public static IPAddress Exit { get; } = IPAddress.Parse("127.0.0.9");

        public ProxyOptions Options { get; }

        public ConcurrentQueue<string> Requests { get; } = new();

        public ConcurrentQueue<IPAddress> Clients { get; } = new();

        public void Dispose()
        {
            _disposed = true;
            _listener.Stop();
            foreach (Socket socket in _sockets)
            {
                socket.Close(0);
            }
        }

        private Socket Keep(Socket socket)
        {
            _sockets.Add(socket);
            if (_disposed)
            {
                socket.Close(0);
            }

            return socket;
        }

        private async Task ServeAsync(Socket socket)
        {
            using Socket client = Keep(socket);
            Clients.Enqueue(((IPEndPoint)client.RemoteEndPoint!).Address);
            using var stream = new NetworkStream(client);
            if (_greeting is not null)
            {
                await stream.WriteAsync(Encoding.ASCII.GetBytes(_greeting));
                return;
            }

            byte[] methods = await ReadAsync(stream, (await ReadAsync(stream, 2))[1]);
            byte method = _user.Length == 0 ? (byte)0 : methods.Contains((byte)2) ? (byte)2 : (byte)0xFF;
            await stream.WriteAsync(new byte[] { 5, method });
            if (method == 0xFF)
            {
                return;
            }

            if (method == 2)
            {
                string user = Encoding.UTF8.GetString(await ReadAsync(stream, (await ReadAsync(stream, 2))[1]));
                string password = Encoding.UTF8.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1))[0]));
                bool right = user == _user && password == _password;
                await stream.WriteAsync(new byte[] { 1, right ? (byte)0 : (byte)1 });
                if (!right)
                {
                    return;
                }
            }

            byte type = (await ReadAsync(stream, 4))[3];
            string host = type switch
            {
                1 => new IPAddress(await ReadAsync(stream, 4)).ToString(),
                4 => $"[{new IPAddress(await ReadAsync(stream, 16))}]",
                _ => Encoding.ASCII.GetString(await ReadAsync(stream, (await ReadAsync(stream, 1))[0])),
            };
            byte[] portBytes = await ReadAsync(stream, 2);
            int port = (portBytes[0] << 8) | portBytes[1];
            Requests.Enqueue($"{host}:{port}");
            using Socket target = Keep(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp));
            try
            {
                if (!_connects)
                {
                    throw new SocketException();
                }

                target.Bind(new IPEndPoint(Exit, 0));
                await target.ConnectAsync(IPAddress.Loopback, port);
            }
            catch (SocketException)
            {
                await stream.WriteAsync(new byte[] { 5, 5, 0, 1, 0, 0, 0, 0, 0, 0 });
                return;
            }

            // With a name for an answer, which is rare, and at once with the first data, which is not.
            await stream.WriteAsync((byte[])[5, 0, 0, 3, 4, .. "exit"u8, 0, 0]);
            using var targetStream = new NetworkStream(target);
            await Task.WhenAny(stream.CopyToAsync(targetStream), targetStream.CopyToAsync(stream));
        }

        private static async Task<byte[]> ReadAsync(NetworkStream stream, int length)
        {
            var data = new byte[length];
            await stream.ReadExactlyAsync(data);
            return data;
        }
    }
}
