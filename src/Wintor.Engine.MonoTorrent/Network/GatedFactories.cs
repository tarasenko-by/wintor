using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Trackers;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// Everything MonoTorrent makes that touches the network, replaced with what goes through a <see cref="NetworkGate"/>.
/// Used without a chosen adapter too: a path taken only by VPN users would break unnoticed.
/// </summary>
internal static class GatedFactories
{
    public static Factories Create(NetworkGate gate)
    {
        var connector = new GatedConnector(gate);
        Factories factories = Factories.Default
            .WithPeerConnectionCreator("ipv4", uri => connector.CreatePeer(uri)!)
            .WithPeerConnectionCreator("ipv6", uri => connector.CreatePeer(uri)!)
            .WithSocketConnectorCreator(() => connector)
            .WithPeerConnectionListenerCreator(endPoint => new GatedPeerListener(gate, endPoint))
            .WithDhtCreator(() => new GatedDhtEngine(gate))
            .WithDhtListenerCreator(endPoint => new GatedDhtListener(gate, endPoint))
            .WithLocalPeerDiscoveryCreator(() => new GatedLocalPeerDiscovery(gate))
            .WithPortForwarderCreator(() => new GatedPortForwarder(gate))

            // Web seeds only. MonoTorrent's HTTP trackers never ask for this client, hence their own creators below.
            .WithHttpClientCreator(family => GatedHttp.CreateClient(gate, family, filtered: true));

        foreach (string scheme in new[] { "http", "https" })
        {
            factories = factories.WithTrackerCreator(scheme, uri => new Tracker(
                CreateHttpTracker(gate, uri, AddressFamily.InterNetwork),
                CreateHttpTracker(gate, uri, AddressFamily.InterNetworkV6)));
        }

        return factories.WithTrackerCreator("udp", uri => new Tracker(
            new GatedUdpTracker(gate, uri, AddressFamily.InterNetwork),
            new GatedUdpTracker(gate, uri, AddressFamily.InterNetworkV6)));
    }

    private static HttpTrackerConnection CreateHttpTracker(NetworkGate gate, Uri uri, AddressFamily family) =>
        new(uri, f => GatedHttp.CreateClient(gate, f, filtered: false), family);
}
