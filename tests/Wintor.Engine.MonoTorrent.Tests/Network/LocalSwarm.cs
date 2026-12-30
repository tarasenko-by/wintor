using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using MonoTorrent;
using MonoTorrent.Client;
using Wintor.Core;
using Wintor.Engine.MonoTorrent.Network;

[assembly: SupportedOSPlatform("windows")]

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>
/// The tests listen to every socket and DNS event of the process and change a static property of MonoTorrent, so they
/// run alone.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NetworkCollection
{
    public const string Name = "Network";
}

/// <summary>
/// Everything a torrent talks to, on 127.0.0.1: a seeder, an HTTP and a UDP tracker, a web seed and a DHT node. Each
/// notes who came. 127.0.0.2 and the like play the VPN: Windows accepts any 127.x address as our own.
/// </summary>
internal sealed class LocalSwarm : IAsyncDisposable
{
    public const string TrackerHost = "tracker.wintor.test";

    private readonly CancellationTokenSource _stopping = new();
    private readonly List<IDisposable> _sockets = [];
    private readonly List<ClientEngine> _engines = [];
    private byte[] _data = [];
    private ClientEngine? _seeder;

    public string Root { get; } = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    public ConcurrentQueue<(string Service, IPAddress From, string Request)> Visits { get; } = new();

    public int HttpTrackerPort { get; private set; }

    public int UdpTrackerPort { get; private set; }

    public int WebSeedPort { get; private set; }

    public int DhtPort { get; private set; }

    public Uri SeederUri { get; private set; } = null!;

    public string TorrentPath => Path.Combine(Root, "sample.torrent");

    public static async Task<LocalSwarm> StartAsync(int size = 2 << 20, bool hostNames = false, int seederRate = 0, bool trackerKnowsSeeder = false)
    {
        var swarm = new LocalSwarm();
        Directory.CreateDirectory(Path.Combine(swarm.Root, "seed"));
        swarm._data = new byte[size];
        new Random(1).NextBytes(swarm._data);
        string file = Path.Combine(swarm.Root, "seed", "sample.bin");
        await File.WriteAllBytesAsync(file, swarm._data);

        byte[] noPeers = Encoding.ASCII.GetBytes("d8:intervali1800e5:peers0:e");
        swarm.HttpTrackerPort = swarm.ServeHttp("http-tracker", _ => !trackerKnowsSeeder ? noPeers :
            [.. "d8:intervali1800e5:peers6:"u8, 127, 0, 0, 1, (byte)(swarm.SeederUri.Port >> 8), (byte)swarm.SeederUri.Port, (byte)'e']);
        swarm.WebSeedPort = swarm.ServeHttp("web-seed", _ => null);
        swarm.UdpTrackerPort = swarm.ServeUdp("udp-tracker", AnswerAnnounce);
        swarm.DhtPort = swarm.ServeUdp("dht", _ => null);

        string host = hostNames ? TrackerHost : "127.0.0.1";
        var creator = new TorrentCreator(TorrentType.V1Only);
        creator.Announces.Add([$"http://{host}:{swarm.HttpTrackerPort}/announce"]);
        creator.Announces.Add([$"udp://{host}:{swarm.UdpTrackerPort}/announce"]);
        creator.GetrightHttpSeeds.Add($"http://127.0.0.1:{swarm.WebSeedPort}/sample.bin");
        await creator.CreateAsync(new TorrentFileSource(file), swarm.TorrentPath);

        // The seeder knows the files but no trackers, so whatever the servers see comes from the engine under test.
        var plain = new TorrentCreator(TorrentType.V1Only);
        string plainPath = Path.Combine(swarm.Root, "plain.torrent");
        await plain.CreateAsync(new TorrentFileSource(file), plainPath);
        int port = FreePort();
        swarm._seeder = new ClientEngine(swarm.Settings("seeder", port, rate: 0, seederRate).ToSettings());
        TorrentManager seeding = await swarm._seeder.AddAsync(await Torrent.LoadAsync(plainPath), Path.Combine(swarm.Root, "seed"));
        seeding.PeerConnected += (_, e) => swarm.Visits.Enqueue(("peer", IPAddress.Parse(e.Peer.Uri.Host), ""));
        await seeding.StartAsync();
        await WaitAsync(() => seeding.State == TorrentState.Seeding);
        if (seederRate > 0)
        {
            // MonoTorrent applies a speed limit once a second; until then the whole file could be gone.
            await Task.Delay(1500);
        }

        swarm.SeederUri = new Uri($"ipv4://127.0.0.1:{port}");
        return swarm;
    }

    public EngineSettingsBuilder Settings(string name, int port, int rate = 0, int uploadRate = 0, bool dht = false)
    {
        string cache = Path.Combine(Root, name);
        Directory.CreateDirectory(cache);
        return new EngineSettingsBuilder
        {
            CacheDirectory = cache,
            AllowLocalPeerDiscovery = false,
            AllowPortForwarding = false,
            AutoSaveLoadDhtCache = true,
            WebSeedDelay = TimeSpan.Zero,
            WebSeedSpeedTrigger = 0,
            MaximumDownloadRate = rate,
            MaximumUploadRate = uploadRate,
            ListenEndPoints = new() { ["ipv4"] = new(IPAddress.Any, port), ["ipv6"] = new(IPAddress.IPv6Any, port) },
            DhtEndPoint = dht ? new IPEndPoint(IPAddress.Any, port) : null,
        };
    }

    /// <summary>A node in MonoTorrent's cache format, so that DHT has somebody to ask.</summary>
    public void SaveDhtCache(string name)
    {
        byte[] node = [.. new byte[20], 127, 0, 0, 1, (byte)(DhtPort >> 8), (byte)DhtPort];
        Random.Shared.NextBytes(node.AsSpan(0, 20));
        Directory.CreateDirectory(Path.Combine(Root, name));
        File.WriteAllBytes(Path.Combine(Root, name, "dht_nodes.cache"), new global::MonoTorrent.BEncoding.BEncodedList
        {
            new global::MonoTorrent.BEncoding.BEncodedString(node),
        }.Encode());
    }

    public async Task<(ClientEngine Engine, TorrentManager Torrent)> AddEngineAsync(string name, Factories factories, EngineSettingsBuilder settings)
    {
        var engine = new ClientEngine(settings.ToSettings(), factories);
        _engines.Add(engine);
        TorrentManager torrent = await engine.AddAsync(await Torrent.LoadAsync(TorrentPath), Path.Combine(Root, name, "download"));
        return (engine, torrent);
    }

    public Task AddSeederAsync(TorrentManager torrent) => torrent.AddPeerAsync(new PeerInfo(SeederUri));

    public IPAddress[] Visitors(string service) =>
        Visits.Where(v => v.Service == service).Select(v => v.From).Distinct().ToArray();

    public bool HasFile(string name)
    {
        string path = Path.Combine(Root, name, "download", "sample.bin");
        if (!File.Exists(path))
        {
            return false;
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        return data.AsSpan().SequenceEqual(_data);
    }

    public static async Task WaitAsync(Func<bool> condition, int seconds = 20)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(25);
        }
    }

    public static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        await DrainAsync(_seeder!);
        foreach (ClientEngine engine in _engines.Append(_seeder!))
        {
            await engine.StopAllAsync(TimeSpan.FromSeconds(1));
            engine.Dispose();
        }

        _stopping.Cancel();
        _sockets.ForEach(s => s.Dispose());
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // Best effort; the OS cleans the temp folder eventually.
        }
    }

    /// <summary>
    /// All engines of a process share one queue for what a speed limit holds back, and it goes strictly in order. A
    /// limit is refilled only while its engine lives, so what a limited engine leaves there when it is disposed blocks
    /// every limited engine after it for good: the next test's seeder would not send a byte.
    /// </summary>
    private static async Task DrainAsync(ClientEngine engine)
    {
        if (engine.Settings.MaximumUploadRate == 0)
        {
            return;
        }

        var queue = (System.Collections.ICollection)typeof(ClientEngine).Assembly.GetType("MonoTorrent.Client.NetworkIO")!
            .GetField("sendQueue", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!.GetValue(null)!;
        await engine.UpdateSettingsAsync(new EngineSettingsBuilder(engine.Settings) { MaximumUploadRate = 0 }.ToSettings());
        await WaitAsync(() => queue.Count == 0);
    }

    public int ServeHttp(string service, Func<string, byte[]?> answer, IPAddress? address = null)
    {
        var listener = new TcpListener(address ?? IPAddress.Loopback, 0);
        listener.Start();
        _sockets.Add(listener);
        _ = Task.Run(async () =>
        {
            while (!_stopping.IsCancellationRequested)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(_stopping.Token);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        IPAddress from = ((IPEndPoint)client.Client.RemoteEndPoint!).Address;
                        NetworkStream stream = client.GetStream();
                        var request = new StringBuilder();
                        var buffer = new byte[4096];
                        while (!request.ToString().Contains("\r\n\r\n"))
                        {
                            int read = await stream.ReadAsync(buffer);
                            if (read == 0)
                            {
                                break;
                            }

                            request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                        }

                        Visits.Enqueue((service, from, request.ToString()));
                        byte[]? body = answer(request.ToString());
                        string head = $"HTTP/1.1 {(body is null ? "404 Not Found" : "200 OK")}\r\nContent-Length: {body?.Length ?? 0}\r\nConnection: close\r\n\r\n";
                        await stream.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes(head), .. body ?? []]);
                    }
                });
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private int ServeUdp(string service, Func<byte[], byte[]?> answer)
    {
        var client = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        client.Client.IOControl(unchecked((int)0x9800000C), new byte[4], null);
        _sockets.Add(client);
        _ = Task.Run(async () =>
        {
            while (!_stopping.IsCancellationRequested)
            {
                UdpReceiveResult received = await client.ReceiveAsync(_stopping.Token);
                Visits.Enqueue((service, received.RemoteEndPoint.Address, ""));
                if (answer(received.Buffer) is { } reply)
                {
                    await client.SendAsync(reply, received.RemoteEndPoint);
                }
            }
        });
        return ((IPEndPoint)client.Client.LocalEndPoint!).Port;
    }

    private static byte[] AnswerAnnounce(byte[] request)
    {
        // BEP 15: action and transaction id come after the 8 bytes of the connection id.
        int action = BinaryPrimitives.ReadInt32BigEndian(request.AsSpan(8));
        var reply = new byte[action == 0 ? 16 : 20];
        request.AsSpan(8, 8).CopyTo(reply);
        if (action == 0)
        {
            reply[15] = 7;
        }
        else
        {
            BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(8), 1800);
        }

        return reply;
    }
}

/// <summary>Adapters the test plugs in and out. The interface index is the real loopback's, so real sockets work.</summary>
internal sealed class FakeAdapters : INetworkAdapters
{
    public const string VpnId = "{22222222-2222-2222-2222-222222222222}";

    public static NetworkBinding Vpn { get; } = new(VpnId, "VPN", NetworkInterfaceType.Ppp);

    private volatile IReadOnlyList<AdapterInfo> _adapters = [];

    public static FakeAdapters WithVpn(string address)
    {
        var adapters = new FakeAdapters();
        adapters.Set(VpnAdapter(address));
        return adapters;
    }

    public static AdapterInfo VpnAdapter(string? address, bool up = true, bool weakHostSend = false) =>
        new(new NetworkAdapter(VpnId, "VPN", "Test", NetworkInterfaceType.Ppp, up, address is null ? [] : [IPAddress.Parse(address)]), 1, 0, weakHostSend);

    public static AdapterInfo Ethernet(string address) =>
        new(new NetworkAdapter("{33333333-3333-3333-3333-333333333333}", "Ethernet", "Test", NetworkInterfaceType.Ethernet, true, [IPAddress.Parse(address)]), 1, 0);

    public void Set(params AdapterInfo[] adapters) => _adapters = adapters;

    public IReadOnlyList<AdapterInfo> GetAll() => _adapters;

    public bool Owns(BoundAdapter adapter, IPAddress address) =>
        _adapters.Any(a => a.Adapter.Id == adapter.Id && a.Adapter.IsUp && a.Adapter.Addresses.Contains(address));

    public static NetworkRoute Route(string address) => new(new BoundAdapter(VpnId, 1, IPAddress.Parse(address), 0, null));
}

internal sealed class FakeDns : IAdapterDns
{
    public ConcurrentQueue<string> Questions { get; } = new();

    public Dictionary<string, IPAddress> Answers { get; } = [];

    public Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, int interfaceIndex, CancellationToken cancellationToken)
    {
        Questions.Enqueue(host);
        return Task.FromResult<IPAddress[]>(Answers.TryGetValue(host, out IPAddress? address) && address.AddressFamily == family ? [address] : []);
    }
}

/// <summary>Every connection attempt and every question to the system's DNS in this process, whoever makes them.</summary>
internal sealed class NetworkEvents : EventListener
{
    private readonly ConcurrentQueue<string> _connects = new();
    private readonly ConcurrentQueue<string> _lookups = new();

    public string[] Connects => [.. _connects];

    public string[] Lookups => [.. _lookups];

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        if (eventSource.Name is "System.Net.Sockets" or "System.Net.NameResolution")
        {
            EnableEvents(eventSource, EventLevel.Informational, EventKeywords.All);
        }
    }

    protected override void OnEventWritten(EventWrittenEventArgs eventData)
    {
        // The base constructor may deliver events before the fields above exist.
        (eventData.EventName switch
        {
            "ConnectStart" => _connects,
            "ResolutionStart" => _lookups,
            _ => null,
        })?.Enqueue(eventData.Payload?[0]?.ToString() ?? "");
    }
}
