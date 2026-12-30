using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using MonoTorrent;
using MonoTorrent.Connections.Dht;
using MonoTorrent.Dht;
using Wintor.Engine.MonoTorrent.Network;
using static Wintor.Engine.MonoTorrent.Tests.Network.LocalSwarm;

namespace Wintor.Engine.MonoTorrent.Tests.Network;

/// <summary>What the gate takes for granted about Windows and about this very version of MonoTorrent.</summary>
[Collection(NetworkCollection.Name)]
public sealed class NetworkPlatformTests
{
    private readonly WindowsNetworkAdapters _windows = new();

    [Fact]
    public void Owns_AgreesWithDotNet()
    {
        // Reads the structures of netioapi.h by offset, so compare with everything .NET knows on this PC.
        IReadOnlyList<AdapterInfo> adapters = _windows.GetAll();
        List<(AdapterInfo Adapter, IPAddress Address)> up = adapters
            .Where(a => a.Adapter.IsUp)
            .SelectMany(a => a.Adapter.Addresses.Select(x => (a, x)))
            .ToList();

        Assert.Contains(up, u => u.Address.Equals(IPAddress.Loopback));
        foreach ((AdapterInfo adapter, IPAddress address) in up)
        {
            BoundAdapter bound = Bind(adapter, address);
            Assert.True(_windows.Owns(bound, address));
            Assert.False(_windows.Owns(bound with { Id = FakeAdapters.VpnId }, address));
            Assert.False(_windows.Owns(bound, address.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Parse("203.0.113.1") : IPAddress.Parse("2001:db8::1")));
            foreach (AdapterInfo other in adapters.Where(a => a != adapter))
            {
                Assert.False(_windows.Owns(Bind(other, address), address));
            }
        }

        static BoundAdapter Bind(AdapterInfo adapter, IPAddress address) =>
            new(adapter.Adapter.Id, adapter.IPv4Index, address, adapter.IPv6Index, address);
    }

    [Fact]
    public async Task AdapterDns_DoesNotTurnToAnotherAdapter()
    {
        // Loopback has no DNS server, so the only right answer is an error, whether or not the PC is online.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        await Assert.ThrowsAnyAsync<Exception>(() =>
            new AdapterDns().ResolveAsync("example.com", AddressFamily.InterNetwork, NetworkInterface.LoopbackInterfaceIndex, timeout.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            new AdapterDns().ResolveAsync("example.com", AddressFamily.InterNetwork, 0, timeout.Token));
    }

    [Fact]
    public void DhtBootstrap_IsStillWhereWeSuppressIt()
    {
        Assert.True(DhtBootstrap.CanSuppress);
        DhtBootstrap.Suppress();
        Assert.True(DhtBootstrap.IsSuppressed);
        DhtBootstrap.Allow();
        Assert.False(DhtBootstrap.IsSuppressed);
    }

    [Fact]
    public async Task DhtNodes_SavedByMonoTorrent_AreReadBack()
    {
        // Feeds one node to MonoTorrent, lets it answer, and saves: the file must give the same address again.
        await using LocalSwarm swarm = await StartAsync();
        swarm.SaveDhtCache("a");
        byte[] saved = await File.ReadAllBytesAsync(Path.Combine(swarm.Root, "a", "dht_nodes.cache"));

        byte[] nodes = GatedDhtEngine.AddNodes(saved, [IPAddress.Parse("1.2.3.4")]).ToArray();

        Assert.Equal(52, nodes.Length);
        Assert.Equal([127, 0, 0, 1, (byte)(swarm.DhtPort >> 8), (byte)swarm.DhtPort], nodes[20..26]);
        Assert.Equal([1, 2, 3, 4, 6881 >> 8, 6881 & 0xFF], nodes[46..52]);
        Assert.Equal(0, GatedDhtEngine.AddNodes(new byte[] { 1, 2, 3 }, []).Length);
        // An engine without nodes saves an empty list.
        using var dht = new DhtEngine();
        Assert.Equal("le"u8.ToArray(), (await dht.SaveNodesAsync()).ToArray());
    }

    [Fact]
    public void Factories_HaveNoCreatorWeDoNotKnow()
    {
        // A new one may be a new way to the network: route it through the gate, then add it here.
        Assert.Equal(
            [
                "WithBlockCacheCreator", "WithDhtCreator", "WithDhtListenerCreator", "WithHttpClientCreator",
                "WithLocalPeerDiscoveryCreator", "WithPeerConnectionCreator", "WithPeerConnectionListenerCreator",
                "WithPieceRequesterCreator", "WithPieceWriterCreator", "WithPortForwarderCreator",
                "WithSocketConnectorCreator", "WithStreamingPieceRequesterCreator", "WithTrackerCreator",
            ],
            typeof(Factories).GetMethods().Select(m => m.Name).Where(n => n.StartsWith("With")).Order());
        Assert.Equal(["http", "https", "udp"], Schemes("TrackerFuncs"));
        Assert.Equal(["ipv4", "ipv6"], Schemes("PeerConnectionFuncs"));

        static IEnumerable<string> Schemes(string property)
        {
            object creators = typeof(Factories).GetProperty(property, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(Factories.Default)!;
            return ((System.Collections.IDictionary)creators).Keys.Cast<string>().Order();
        }
    }

    [Fact]
    public void MonoTorrent_UsesTheNetworkOnlyWhereWeKnow()
    {
        // The factories do not show everything: the DHT lookup was not there. This looks at what the libraries call.
        string directory = Path.GetDirectoryName(typeof(Factories).Assembly.Location)!;
        IEnumerable<string> found = Directory.GetFiles(directory, "Mono*.dll").SelectMany(NetworkCalls).Order(StringComparer.Ordinal);

        Assert.True(KnownNetworkCalls.SequenceEqual(found), string.Join(Environment.NewLine, found));
    }

    private static readonly string[] KnownNetworkCalls =
    [
        "Mono.Nat: UdpClient", // UPnP and NAT-PMP: GatedPortForwarder
        "Mono.Nat: WebRequest.Create",
        "MonoTorrent.Client: HttpListener", // streaming to a player on this PC; Wintor does not use it
        "MonoTorrent.Connections: Socket", // peers in and out: GatedConnector, GatedPeerListener
        "MonoTorrent.Connections: UdpClient", // GatedDhtListener, GatedLocalPeerDiscovery
        "MonoTorrent.Dht: Dns.GetHostAddressesAsync", // DhtBootstrap
        "MonoTorrent.Factories: HttpClient", // GatedHttp
        "MonoTorrent.Factories: Socket",
        "MonoTorrent.Trackers: HttpListener", // the library's own tracker server; Wintor does not use it
        "MonoTorrent.Trackers: UdpClient", // GatedUdpTracker, and that server
    ];

    private static IEnumerable<string> NetworkCalls(string path)
    {
        using var file = new PEReader(File.OpenRead(path));
        MetadataReader reader = file.GetMetadataReader();
        var calls = new HashSet<string>();
        foreach (MemberReferenceHandle handle in reader.MemberReferences)
        {
            MemberReference member = reader.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference)
            {
                continue;
            }

            string type = reader.GetString(reader.GetTypeReference((TypeReferenceHandle)member.Parent).Name);
            string name = reader.GetString(member.Name);
            bool isMaker = type is "Socket" or "UdpClient" or "TcpClient" or "TcpListener" or "HttpClient" or "HttpListener" or "Ping" or "ClientWebSocket" or "QuicConnection";
            if ((isMaker && name == ".ctor") || type == "Dns" || (type is "WebRequest" or "HttpWebRequest" && name.StartsWith("Create")))
            {
                calls.Add($"{Path.GetFileNameWithoutExtension(path)}: {type}{(name == ".ctor" ? "" : "." + name)}");
            }
        }

        return calls;
    }
}
