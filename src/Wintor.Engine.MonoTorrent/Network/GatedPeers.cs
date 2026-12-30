using System.Net;
using System.Net.Sockets;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using ReusableTasks;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>Outgoing connections to peers.</summary>
internal sealed class GatedConnector(NetworkGate gate) : ISocketConnector
{
    /// <summary>
    /// The connection to a peer, or null for a blocked one: MonoTorrent then goes straight to the next peer. Its own
    /// <c>BanPeer</c> event instead makes it wait half a second after every blocked peer.
    /// </summary>
    public IPeerConnection? CreatePeer(Uri uri) =>
        gate.Filter.IsBlocked(IPAddress.Parse(uri.Host)) ? null : new SocketPeerConnection(uri, this);

    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token) =>
        await gate.Session.ConnectAsync(new IPEndPoint(IPAddress.Parse(uri.Host), uri.Port), filtered: true, token);
}

/// <summary>What the TCP and the DHT listener share: a socket that is there between Start and Stop, or until the gate closes.</summary>
internal abstract class GatedListener(NetworkGate gate, IPEndPoint preferred) : ISocketListener
{
    private readonly Lock _lock = new();
    private Socket? _socket;

    public event EventHandler<EventArgs>? StatusChanged;

    /// <summary>
    /// Stays set after the gate closes, until <see cref="Stop"/>: MonoTorrent needs it to take back the UPnP mapping.
    /// </summary>
    public IPEndPoint? LocalEndPoint { get; private set; }

    public IPEndPoint PreferredLocalEndPoint { get; } = preferred;

    public ListenerStatus Status { get; private set; } = ListenerStatus.NotListening;

    protected Socket? Socket => Volatile.Read(ref _socket);

    public void Start()
    {
        lock (_lock)
        {
            if (Status == ListenerStatus.Listening)
            {
                return;
            }

            LocalEndPoint = null;
            try
            {
                GateSession session = gate.Session;
                Socket socket = Open(session, PreferredLocalEndPoint);
                LocalEndPoint = (IPEndPoint?)socket.LocalEndPoint;
                _socket = socket;
                Status = ListenerStatus.Listening;
                _ = Task.Run(() => RunAsync(session, socket));
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // MonoTorrent has one word for every reason. Torrents go on without incoming connections.
                Status = ListenerStatus.PortNotFree;
            }
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    public void Stop()
    {
        lock (_lock)
        {
            _socket?.Dispose();
            _socket = null;
            LocalEndPoint = null;
            Status = ListenerStatus.NotListening;
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    protected abstract Socket Open(GateSession session, IPEndPoint preferred);

    /// <summary>Handles one connection or packet.</summary>
    protected abstract Task ReceiveAsync(GateSession session, Socket socket);

    private async Task RunAsync(GateSession session, Socket socket)
    {
        while (Socket == socket && !session.Closing.IsCancellationRequested)
        {
            try
            {
                await ReceiveAsync(session, socket).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Someone hung up early, or the socket is gone, which the condition above notices. The pause keeps an
                // error that does not go away from taking a whole core.
                await Task.Delay(50).ConfigureAwait(false);
            }
        }

        lock (_lock)
        {
            if (_socket != socket)
            {
                return;
            }

            // Closed by the gate, not by Stop: the next Start must open a new one.
            _socket = null;
            Status = ListenerStatus.NotListening;
        }

        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>Incoming connections from peers.</summary>
internal sealed class GatedPeerListener(NetworkGate gate, IPEndPoint preferred) : GatedListener(gate, preferred), IPeerConnectionListener
{
    public event EventHandler<PeerConnectionEventArgs>? ConnectionReceived;

    protected override Socket Open(GateSession session, IPEndPoint preferred) => session.Listen(preferred);

    protected override async Task ReceiveAsync(GateSession session, Socket socket)
    {
        if (await session.AcceptAsync(socket).ConfigureAwait(false) is not { } accepted)
        {
            return;
        }

        try
        {
            ConnectionReceived?.Invoke(this, new PeerConnectionEventArgs(new SocketPeerConnection(accepted, true), null));
        }
        catch
        {
            accepted.Dispose();
            throw;
        }
    }
}
