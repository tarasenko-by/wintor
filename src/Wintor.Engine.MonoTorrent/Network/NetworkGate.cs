using System.Net;
using System.Net.Sockets;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// The only place where the torrent engine gets sockets and DNS answers. It starts closed; while it is closed nothing
/// can be created, and closing it destroys everything it gave out.
/// </summary>
/// <remarks>
/// An open gate has a <see cref="GateSession"/>, which fixes the adapter for everything made through it. Whoever
/// starts an operation keeps the session it started with, so a tracker request that began before a switch fails
/// instead of going on through the new adapter.
/// </remarks>
internal sealed class NetworkGate(INetworkAdapters adapters, IAdapterDns dns) : IDisposable
{
    private readonly Lock _lock = new();
    private GateSession? _session;
    private volatile IpFilter _filter = IpFilter.Empty;

    /// <summary>
    /// A socket or a DNS query found that the bound address left its adapter. The gate is already closed. Comes on
    /// any thread.
    /// </summary>
    public event Action? AdapterLost;

    /// <summary>
    /// A connection to the proxy failed. That may be the proxy or only bad luck; the gate stays open. Comes on any thread.
    /// </summary>
    public event Action? TunnelTrouble;

    internal INetworkAdapters Adapters { get; } = adapters;

    internal IAdapterDns Dns { get; } = dns;

    /// <summary>The open session, or null when the gate is closed.</summary>
    public GateSession? Current => Volatile.Read(ref _session);

    /// <exception cref="SocketException">The gate is closed.</exception>
    public GateSession Session => Current ?? throw Closed();

    /// <summary>
    /// Whether torrents may use the network as any other app does. UPnP and Local Peer Discovery talk to every adapter
    /// through sockets that are not ours, so they work only then.
    /// </summary>
    public bool IsUnrestricted => Current?.Route.IsUnrestricted == true;

    /// <summary>
    /// Addresses torrents must not talk to: peers, web seeds and DHT nodes, but not trackers. A new filter also ends
    /// the connections it forbids.
    /// </summary>
    public IpFilter Filter
    {
        get => _filter;
        set
        {
            // A socket notes its remote address before it reads the filter, so it either sees the new filter or is
            // found by this sweep.
            _filter = value;
            Current?.CloseBlocked();
        }
    }

    /// <summary>Closes whatever was open and starts a new session.</summary>
    public GateSession Open(NetworkRoute route)
    {
        var session = new GateSession(this, route);
        Replace(session);
        return session;
    }

    /// <summary>Destroys every socket and stops every DNS query at once. Returns how many sockets there were.</summary>
    public int Close() => Replace(null);

    public void Dispose() => Close();

    internal static SocketException Closed() => new((int)SocketError.NetworkDown);

    /// <summary>Closes the gate because <paramref name="session"/> can no longer trust its address.</summary>
    internal void Lose(GateSession session)
    {
        lock (_lock)
        {
            if (_session != session)
            {
                return;
            }

            _session = null;
        }

        session.Close();
        AdapterLost?.Invoke();
    }

    internal void ReportTunnelTrouble() => TunnelTrouble?.Invoke();

    private int Replace(GateSession? next)
    {
        GateSession? previous;
        lock (_lock)
        {
            previous = _session;
            _session = next;
        }

        return previous?.Close() ?? 0;
    }
}

/// <summary>Where the traffic of a session goes.</summary>
/// <param name="Adapter">The only adapter it may use; null lets Windows choose.</param>
/// <param name="Tunnel">A proxy that carries all of it; null connects directly.</param>
internal sealed record NetworkRoute(BoundAdapter? Adapter = null, ITcpTunnel? Tunnel = null)
{
    public static NetworkRoute Unrestricted { get; } = new();

    public bool IsUnrestricted => Adapter is null && Tunnel is null;
}

/// <summary>
/// A proxy (<see cref="Socks5Tunnel"/>). With a tunnel every TCP connection goes to <see cref="Server"/>, host names travel to it
/// unresolved, and everything it cannot carry (UDP trackers, DHT, incoming connections, our own DNS) is refused. There
/// is no fallback to a direct connection.
/// </summary>
internal interface ITcpTunnel
{
    EndPoint Server { get; }

    /// <summary>Whether the server, over a socket already connected to it, would take our connections.</summary>
    /// <exception cref="ProxyException">It would not.</exception>
    Task CheckAsync(Socket server, CancellationToken cancellationToken);

    /// <summary>Asks the server, over a socket already connected to it, for a connection to <paramref name="destination"/>.</summary>
    Task OpenAsync(Socket server, EndPoint destination, CancellationToken cancellationToken);
}
