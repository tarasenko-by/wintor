using System.Net;
using System.Net.Sockets;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>Everything made through one opening of the <see cref="NetworkGate"/>. Once closed it never works again.</summary>
internal sealed class GateSession
{
    // The options that tie a socket to an adapter (IP_UNICAST_IF, IPV6_UNICAST_IF); .NET has no names for them.
    private const int UnicastInterface = 31;
    private const int IPProtocolIPv4 = 0;
    private const int IPProtocolIPv6 = 41;

    // SIO_UDP_CONNRESET: without it an ICMP "port unreachable" from one DHT node fails the next receive from any.
    private const int UdpConnectionReset = unchecked((int)0x9800000C);

    // Windows itself gives up after 21 seconds, and a broken IPv6 must not use up the time IPv4 would have needed.
    private static readonly TimeSpan TimePerAddress = TimeSpan.FromSeconds(8);

    private readonly NetworkGate _gate;
    private readonly Lock _lock = new();
    private readonly HashSet<GatedSocket> _sockets = [];
    private readonly CancellationTokenSource _closing = new();
    private readonly GatedHttp _http;
    private bool _closed;

    public GateSession(NetworkGate gate, NetworkRoute route)
    {
        _gate = gate;
        Route = route;
        Closing = _closing.Token;
        _http = new GatedHttp(this);
    }

    public NetworkRoute Route { get; }

    /// <summary>Cancelled when the session closes.</summary>
    public CancellationToken Closing { get; }

    /// <summary>Sockets that are open now.</summary>
    public int SocketCount
    {
        get
        {
            lock (_lock)
            {
                return _sockets.Count;
            }
        }
    }

    /// <summary>An HTTP client for trackers (one family) or, with <paramref name="filtered"/>, for web seeds.</summary>
    public HttpClient CreateHttpClient(AddressFamily family, bool filtered) => _http.CreateClient(family, filtered);

    /// <summary>
    /// An HTTP client for everything else (<see cref="Wintor.Core.INetworkHttp"/>), or null when the session just closed.
    /// </summary>
    public HttpClient? CreateGeneralHttpClient() => _http.CreateGeneralClient();

    /// <summary>
    /// Connects to a peer, tracker or web seed; a host name is resolved first, and its addresses are tried in turn.
    /// </summary>
    /// <param name="destination">An address, or a name with the family to look for.</param>
    /// <param name="filtered">Whether the IP filter applies. It does not to trackers.</param>
    /// <param name="cancellationToken">Gives up; so does closing the session.</param>
    public async Task<Socket> ConnectAsync(EndPoint destination, bool filtered, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Closing);
        if (Route.Tunnel is not { } tunnel)
        {
            return await ConnectDirectAsync(destination, filtered, linked.Token).ConfigureAwait(false);
        }

        RefuseOtherFamily(destination);
        GatedSocket socket;
        try
        {
            socket = await ConnectDirectAsync(tunnel.Server, filtered: false, linked.Token).ConfigureAwait(false);
        }
        catch
        {
            // Also when the caller lost patience: a proxy that is gone often just does not answer.
            _gate.ReportTunnelTrouble();
            throw;
        }

        try
        {
            IPAddress? remote = (destination as IPEndPoint)?.Address;
            if (filtered && (remote is not null || IPAddress.TryParse((destination as DnsEndPoint)?.Host, out remote)))
            {
                Admit(socket, remote);
            }

            await tunnel.OpenAsync(socket, destination, linked.Token).ConfigureAwait(false);
            return socket;
        }
        catch (Exception ex)
        {
            socket.Dispose();
            if (ex is ProxyException)
            {
                _gate.ReportTunnelTrouble();
            }

            throw;
        }
    }

    /// <summary>Whether the tunnel's server answers and accepts us, over a connection of its own.</summary>
    /// <exception cref="ProxyException">It does not.</exception>
    public async Task CheckTunnelAsync(CancellationToken cancellationToken)
    {
        ITcpTunnel tunnel = Route.Tunnel ?? throw new InvalidOperationException();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Closing);
        using GatedSocket socket = await ConnectDirectAsync(tunnel.Server, filtered: false, linked.Token).ConfigureAwait(false);
        await tunnel.CheckAsync(socket, linked.Token).ConfigureAwait(false);
    }

    /// <summary>A socket that accepts peers. In a bound session only the port of <paramref name="local"/> counts.</summary>
    public Socket Listen(IPEndPoint local)
    {
        RefuseWithTunnel();
        GatedSocket socket = Create(local.AddressFamily, SocketType.Stream, local);
        try
        {
            socket.Listen(6);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>The next connection from <paramref name="listener"/>, or null when the filter turned it away.</summary>
    public async Task<Socket?> AcceptAsync(Socket listener)
    {
        // Windows accepts into a socket made beforehand, so an incoming connection is on our list from the start.
        GatedSocket socket = Add(new GatedSocket(this, listener.AddressFamily, SocketType.Stream));
        try
        {
            await listener.AcceptAsync(socket, Closing).ConfigureAwait(false);
            IPAddress remote = ((IPEndPoint)socket.RemoteEndPoint!).Address;
            if (IsBlocked(remote))
            {
                socket.Abort();
                return null;
            }

            Admit(socket, remote);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>A UDP socket: on <paramref name="local"/>'s port for DHT, or on any port for a tracker.</summary>
    public Socket CreateUdp(AddressFamily family, IPEndPoint? local = null)
    {
        RefuseWithTunnel();
        GatedSocket socket = Create(family, SocketType.Dgram, local);
        if (local is not null)
        {
            // Not for trackers: for the only host a socket talks to, "nobody is there" is the answer.
            socket.IOControl(UdpConnectionReset, new byte[4], null);
        }

        return socket;
    }

    /// <summary>
    /// Addresses of a host the session can reach. A bound session asks only through its adapter, and only for the
    /// families the adapter has.
    /// </summary>
    public async Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, CancellationToken cancellationToken)
    {
        // A tunnel resolves names itself; asking here would show them to the provider.
        RefuseWithTunnel();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, Closing);
        return await ResolveCoreAsync(host, family, linked.Token).ConfigureAwait(false);
    }

    public bool IsBlocked(IPAddress address) => _gate.Filter.IsBlocked(address);

    /// <summary>Ends the connections that the gate's filter forbids now.</summary>
    internal void CloseBlocked()
    {
        List<GatedSocket> blocked;
        lock (_lock)
        {
            blocked = _sockets.Where(s => s.FilteredRemote is { } remote && IsBlocked(remote)).ToList();
        }

        blocked.ForEach(s => s.Abort());
    }

    internal int Close()
    {
        GatedSocket[] sockets;
        lock (_lock)
        {
            if (_closed)
            {
                return 0;
            }

            _closed = true;
            sockets = [.. _sockets];
            _sockets.Clear();
        }

        // Sockets first: cancelling runs other people's code.
        foreach (GatedSocket socket in sockets)
        {
            socket.Abort();
        }

        _closing.Cancel();
        _http.Dispose();
        return sockets.Length;
    }

    internal void Remove(GatedSocket socket)
    {
        lock (_lock)
        {
            _sockets.Remove(socket);
        }
    }

    private async Task<GatedSocket> ConnectDirectAsync(EndPoint destination, bool filtered, CancellationToken cancellationToken)
    {
        (IPAddress[] addresses, int port) = destination switch
        {
            IPEndPoint ip => ([ip.Address], ip.Port),
            DnsEndPoint name => (await ResolveCoreAsync(name.Host, name.AddressFamily, cancellationToken).ConfigureAwait(false), name.Port),
            _ => throw new NotSupportedException(),
        };

        Exception? failure = null;
        for (int i = 0; i < addresses.Length; i++)
        {
            IPAddress address = addresses[i];
            GatedSocket? socket = null;
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            if (i < addresses.Length - 1)
            {
                attempt.CancelAfter(TimePerAddress);
            }

            try
            {
                socket = Create(address.AddressFamily, SocketType.Stream, null);
                if (filtered)
                {
                    Admit(socket, address);
                }

                await socket.ConnectAsync(new IPEndPoint(address, port), attempt.Token).ConfigureAwait(false);
                return socket;
            }
            catch (Exception ex)
            {
                socket?.Dispose();
                cancellationToken.ThrowIfCancellationRequested();
                failure = ex;
            }
        }

        throw failure ?? new SocketException((int)SocketError.HostNotFound);
    }

    private async Task<IPAddress[]> ResolveCoreAsync(string host, AddressFamily family, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out IPAddress? literal))
        {
            return family is AddressFamily.Unspecified || family == literal.AddressFamily ? [literal] : [];
        }

        if (Route.Adapter is not { } adapter)
        {
            return await System.Net.Dns.GetHostAddressesAsync(host, family, cancellationToken).ConfigureAwait(false);
        }

        Verify(adapter, adapter.IPv4 ?? adapter.IPv6!);
        var addresses = new List<IPAddress>();
        Exception? failure = null;
        foreach (AddressFamily wanted in new[] { AddressFamily.InterNetwork, AddressFamily.InterNetworkV6 })
        {
            if (family is AddressFamily.Unspecified || family == wanted)
            {
                if (adapter.AddressFor(wanted) is null)
                {
                    continue;
                }

                try
                {
                    addresses.AddRange(await _gate.Dns.ResolveAsync(host, wanted, adapter.Index, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One family may fail while the other answers.
                    failure = ex;
                }
            }
        }

        return addresses.Count > 0 || failure is null ? [.. addresses] : throw failure;
    }

    private GatedSocket Create(AddressFamily family, SocketType type, IPEndPoint? local)
    {
        GatedSocket socket = Add(new GatedSocket(this, family, type));
        try
        {
            if (Route.Adapter is { } adapter)
            {
                IPAddress address = adapter.AddressFor(family) ?? throw new SocketException((int)SocketError.NetworkUnreachable);
                Tie(socket, adapter.IndexFor(family));
                try
                {
                    socket.Bind(new IPEndPoint(address, local?.Port ?? 0));
                }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressNotAvailable)
                {
                    _gate.Lose(this);
                    throw;
                }

                // After the bind, and before anything can be sent: the address may have moved to another adapter, and
                // then the socket would work, but outside the VPN.
                Verify(adapter, address);
            }
            else if (local is not null)
            {
                socket.Bind(local);
            }

            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private void Verify(BoundAdapter adapter, IPAddress address)
    {
        if (!_gate.Adapters.Owns(adapter, address))
        {
            _gate.Lose(this);
            throw NetworkGate.Closed();
        }
    }

    private GatedSocket Add(GatedSocket socket)
    {
        lock (_lock)
        {
            if (!_closed)
            {
                _sockets.Add(socket);
                return socket;
            }
        }

        socket.Dispose();
        throw NetworkGate.Closed();
    }

    /// <summary>Lets the filter judge a socket, now and whenever the filter changes.</summary>
    private void Admit(GatedSocket socket, IPAddress remote)
    {
        // In this order: a filter set in between is either read here or its sweep sees the address.
        lock (_lock)
        {
            socket.FilteredRemote = remote;
        }

        if (IsBlocked(remote))
        {
            throw new SocketException((int)SocketError.AccessDenied);
        }
    }

    /// <summary>
    /// MonoTorrent asks every tracker twice, over IPv4 and IPv6, and leaves it to DNS which of them exist. The proxy picks
    /// the family itself, so a name goes to it once; otherwise trackers would count us twice.
    /// </summary>
    private static void RefuseOtherFamily(EndPoint destination)
    {
        if (destination is DnsEndPoint { AddressFamily: not AddressFamily.Unspecified } name
            && name.AddressFamily != (IPAddress.TryParse(name.Host, out IPAddress? literal) ? literal.AddressFamily : AddressFamily.InterNetwork))
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }
    }

    private void RefuseWithTunnel()
    {
        if (Route.Tunnel is not null)
        {
            throw new SocketException((int)SocketError.OperationNotSupported);
        }
    }

    private static void Tie(Socket socket, int index)
    {
        // The IPv4 option wants network byte order, the IPv6 one does not.
        if (socket.AddressFamily == AddressFamily.InterNetwork)
        {
            socket.SetRawSocketOption(IPProtocolIPv4, UnicastInterface, BitConverter.GetBytes(IPAddress.HostToNetworkOrder(index)));
        }
        else
        {
            socket.SetRawSocketOption(IPProtocolIPv6, UnicastInterface, BitConverter.GetBytes(index));
        }
    }
}

/// <summary>A socket that takes itself off its session's list when whoever got it disposes it.</summary>
internal sealed class GatedSocket(GateSession session, AddressFamily family, SocketType type)
    : Socket(family, type, type == SocketType.Stream ? ProtocolType.Tcp : ProtocolType.Udp)
{
    /// <summary>The other end, when the IP filter applies to it.</summary>
    public IPAddress? FilteredRemote { get; set; }

    /// <summary>Closes without sending what is still in the buffers.</summary>
    public void Abort() => Close(0);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            session.Remove(this);
        }

        base.Dispose(disposing);
    }
}
