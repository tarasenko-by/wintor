using System.Net;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Peer;
using MonoTorrent.PortForwarding;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// UPnP and NAT-PMP, but only on an unrestricted network. They look for a router on every adapter with sockets of
/// their own, and a port opened at home leads past the VPN.
/// </summary>
internal sealed class GatedPortForwarder(NetworkGate gate) : IPortForwarder
{
    private readonly MonoNatPortForwarder _nat = new();
    private bool _started;

    public event EventHandler? MappingsChanged
    {
        add => _nat.MappingsChanged += value;
        remove => _nat.MappingsChanged -= value;
    }

    public bool Active => _started && _nat.Active;

    public Mappings Mappings => _nat.Mappings;

    public Task RegisterMappingAsync(Mapping mapping) =>
        gate.IsUnrestricted ? _nat.RegisterMappingAsync(mapping) : Task.CompletedTask;

    // Taking back what was opened is always allowed: it talks only to the home router, and an adapter chosen while
    // torrents run must not leave the port open.
    public Task UnregisterMappingAsync(Mapping mapping, CancellationToken token) =>
        _nat.UnregisterMappingAsync(mapping, token);

    public Task StartAsync(CancellationToken token)
    {
        if (!gate.IsUnrestricted)
        {
            return Task.CompletedTask;
        }

        _started = true;
        return _nat.StartAsync(token);
    }

    public Task StopAsync(CancellationToken token) => StopAsync(true, token);

    public Task StopAsync(bool removeExistingMappings, CancellationToken token)
    {
        if (!_started)
        {
            return Task.CompletedTask;
        }

        _started = false;
        return _nat.StopAsync(removeExistingMappings, token);
    }
}

/// <summary>
/// Local Peer Discovery, but only on an unrestricted network: it announces every torrent to all networks the PC is on.
/// </summary>
internal sealed class GatedLocalPeerDiscovery(NetworkGate gate) : ILocalPeerDiscovery
{
    private readonly LocalPeerDiscovery _discovery = new();

    public event EventHandler<LocalPeerFoundEventArgs>? PeerFound
    {
        add => _discovery.PeerFound += value;
        remove => _discovery.PeerFound -= value;
    }

    public event EventHandler<EventArgs>? StatusChanged
    {
        add => _discovery.StatusChanged += value;
        remove => _discovery.StatusChanged -= value;
    }

    public TimeSpan MinimumAnnounceInternal => _discovery.MinimumAnnounceInternal;

    public TimeSpan AnnounceInternal => _discovery.AnnounceInternal;

    public ListenerStatus Status => _discovery.Status;

    public Task Announce(InfoHash infoHash, IPEndPoint listeningPort) =>
        gate.IsUnrestricted ? _discovery.Announce(infoHash, listeningPort) : Task.CompletedTask;

    public void Start()
    {
        if (gate.IsUnrestricted)
        {
            _discovery.Start();
        }
    }

    public void Stop() => _discovery.Stop();
}
