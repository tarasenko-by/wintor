using System.Net;
using System.Net.Sockets;
using System.Reflection;
using MonoTorrent;
using MonoTorrent.BEncoding;
using MonoTorrent.Connections.Dht;
using MonoTorrent.Dht;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>The UDP socket DHT talks through. Blocked nodes are neither heard nor asked.</summary>
internal sealed class GatedDhtListener(NetworkGate gate, IPEndPoint preferred) : GatedListener(gate, preferred), IDhtListener
{
    private readonly NetworkGate _gate = gate;
    private readonly byte[] _buffer = new byte[ushort.MaxValue];

    public event Action<ReadOnlyMemory<byte>, IPEndPoint>? MessageReceived;

    public async Task SendAsync(ReadOnlyMemory<byte> buffer, IPEndPoint endpoint)
    {
        Socket socket = Socket ?? throw NetworkGate.Closed();
        if (_gate.Filter.IsBlocked(endpoint.Address))
        {
            // DHT takes an error for a lost packet and moves on to the next node.
            throw new SocketException((int)SocketError.AccessDenied);
        }

        await socket.SendToAsync(buffer, SocketFlags.None, endpoint).ConfigureAwait(false);
    }

    protected override Socket Open(GateSession session, IPEndPoint preferred) => session.CreateUdp(preferred.AddressFamily, preferred);

    protected override async Task ReceiveAsync(GateSession session, Socket socket)
    {
        var any = new IPEndPoint(socket.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Any : IPAddress.IPv6Any, 0);
        SocketReceiveFromResult received = await socket.ReceiveFromAsync(_buffer, SocketFlags.None, any, session.Closing).ConfigureAwait(false);
        var sender = (IPEndPoint)received.RemoteEndPoint;
        if (!_gate.Filter.IsBlocked(sender.Address))
        {
            // MonoTorrent reads the packet later, on its own thread.
            MessageReceived?.Invoke(_buffer.AsSpan(0, received.ReceivedBytes).ToArray(), sender);
        }
    }
}

/// <summary>
/// Stops MonoTorrent from looking up its first DHT node, <c>router.bittorrent.com</c>, by itself. It does so through
/// the system's DNS, past everything we control, and has no setting for it. It does keep the answer in a private
/// static property, so an empty answer put there in advance means no question.
/// </summary>
internal static class DhtBootstrap
{
    public const string Host = "router.bittorrent.com";
    public const int Port = 6881;

    private static readonly PropertyInfo? Nodes = FindProperty();
    private static readonly Array? NoNodes = Nodes is null ? null : Array.CreateInstance(Nodes.PropertyType.GetElementType()!, 0);

    /// <summary>
    /// False when MonoTorrent has no such property any more. DHT then must not run on a restricted network.
    /// </summary>
    public static bool CanSuppress => Nodes is not null;

    public static bool IsSuppressed => Nodes is not null && ReferenceEquals(Nodes.GetValue(null), NoNodes);

    public static void Suppress() => Nodes?.SetValue(null, NoNodes);

    /// <summary>Back to MonoTorrent's own lookup.</summary>
    public static void Allow()
    {
        if (IsSuppressed)
        {
            Nodes!.SetValue(null, null);
        }
    }

    private static PropertyInfo? FindProperty()
    {
        PropertyInfo? property = typeof(DhtEngine).Assembly.GetType("MonoTorrent.Dht.Tasks.InitialiseTask")
            ?.GetProperty("BootstrapNodes", BindingFlags.NonPublic | BindingFlags.Static);
        return property is { CanRead: true, CanWrite: true, PropertyType.IsArray: true } ? property : null;
    }
}

/// <summary>
/// MonoTorrent's DHT, except for how it finds its first node on a restricted network: the lookup goes through the
/// gate, and with a proxy, or if <see cref="DhtBootstrap"/> does not work, DHT stays off.
/// </summary>
internal sealed class GatedDhtEngine(NetworkGate gate) : IDhtEngine
{
    private static readonly TimeSpan LookupTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly DhtEngine _dht = new();
    private readonly Lock _lock = new();
    private CancellationTokenSource? _starting;

    public event EventHandler<PeersFoundEventArgs>? PeersFound
    {
        add => _dht.PeersFound += value;
        remove => _dht.PeersFound -= value;
    }

    public event EventHandler? StateChanged
    {
        add => _dht.StateChanged += value;
        remove => _dht.StateChanged -= value;
    }

    public TimeSpan AnnounceInterval => _dht.AnnounceInterval;

    public bool Disposed => _dht.Disposed;

    public ITransferMonitor Monitor => _dht.Monitor;

    public TimeSpan MinimumAnnounceInterval => _dht.MinimumAnnounceInterval;

    public int NodeCount => _dht.NodeCount;

    public DhtState State => _dht.State;

    public void Add(IEnumerable<ReadOnlyMemory<byte>> nodes) => _dht.Add(nodes);

    public void Announce(InfoHash infoHash, int port) => _dht.Announce(infoHash, port);

    public void GetPeers(InfoHash infoHash) => _dht.GetPeers(infoHash);

    public Task<ReadOnlyMemory<byte>> SaveNodesAsync() => _dht.SaveNodesAsync();

    public Task SetListenerAsync(IDhtListener listener) => _dht.SetListenerAsync(listener);

    public Task StartAsync() => StartAsync(ReadOnlyMemory<byte>.Empty);

    public Task StartAsync(ReadOnlyMemory<byte> initialNodes)
    {
        CancelStart();
        if (gate.IsUnrestricted)
        {
            return _dht.StartAsync(initialNodes);
        }

        if (!DhtBootstrap.CanSuppress || gate.Current?.Route.Tunnel is not null)
        {
            return Task.CompletedTask;
        }

        // Normally done long before, when the adapter was chosen.
        DhtBootstrap.Suppress();
        var starting = new CancellationTokenSource();
        lock (_lock)
        {
            _starting = starting;
        }

        // Not awaited: the engine starts listening for peers only after this returns, and DNS may take seconds.
        _ = StartRestrictedAsync(initialNodes, starting.Token);
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        CancelStart();
        return _dht.StopAsync();
    }

    public void Dispose()
    {
        CancelStart();
        _dht.Dispose();
    }

    /// <summary>
    /// The nodes from the last run together with the first node: when the old ones are gone, MonoTorrent would turn to
    /// the lookup that we suppressed.
    /// </summary>
    private async Task StartRestrictedAsync(ReadOnlyMemory<byte> savedNodes, CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            while (true)
            {
                ReadOnlyMemory<byte> nodes = AddNodes(savedNodes, await FindFirstNodesAsync(cancellationToken).ConfigureAwait(false));
                if (nodes.Length > 0)
                {
                    lock (_lock)
                    {
                        // Under the lock, so that a stop that comes now is queued after the start and wins.
                        cancellationToken.ThrowIfCancellationRequested();
                        _ = _dht.StartAsync(nodes);
                    }

                    return;
                }

                // Without a single node DHT would give up until the engine restarts. A VPN's DNS may need a moment.
                await Task.Delay(RetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            // Stopped before it started.
        }
    }

    private async Task<IPAddress[]> FindFirstNodesAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(LookupTime);
        try
        {
            return await gate.Session.ResolveAsync(DhtBootstrap.Host, AddressFamily.InterNetwork, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>
    /// The nodes in the form <see cref="DhtEngine.StartAsync(ReadOnlyMemory{byte})"/> reads: 20 bytes of id, 4 of
    /// address and 2 of port each, one after another. <see cref="SaveNodesAsync"/> writes them as a bencoded list
    /// instead, and MonoTorrent 3.0.2 reads its own file as if it were not one, which turns every node into a random
    /// address.
    /// </summary>
    internal static ReadOnlyMemory<byte> AddNodes(ReadOnlyMemory<byte> savedNodes, IPAddress[] addresses)
    {
        const int NodeSize = 26;
        using var nodes = new MemoryStream();
        try
        {
            if (savedNodes.Length > 0)
            {
                foreach (BEncodedString node in BEncodedValue.Decode<BEncodedList>(savedNodes.Span).OfType<BEncodedString>())
                {
                    if (node.Span.Length == NodeSize)
                    {
                        nodes.Write(node.Span);
                    }
                }
            }
        }
        catch (Exception)
        {
            // A damaged cache is no reason to have no DHT.
        }

        foreach (IPAddress address in addresses)
        {
            var node = new byte[NodeSize];
            Random.Shared.NextBytes(node.AsSpan(0, 20)); // the real id comes with the answer
            address.TryWriteBytes(node.AsSpan(20, 4), out _);
            node[24] = DhtBootstrap.Port >> 8;
            node[25] = DhtBootstrap.Port & 0xFF;
            nodes.Write(node);
        }

        return nodes.ToArray();
    }

    private void CancelStart()
    {
        lock (_lock)
        {
            _starting?.Cancel();
            _starting = null;
        }
    }
}
