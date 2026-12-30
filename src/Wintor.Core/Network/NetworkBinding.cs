using System.Net;
using System.Net.NetworkInformation;

namespace Wintor.Core;

/// <summary>One network adapter of this PC, as the settings list shows it and <see cref="NetworkBinding"/> finds it.</summary>
/// <param name="Id">The adapter's GUID, as <see cref="NetworkInterface.Id"/> spells it.</param>
/// <param name="Name">The name Windows shows, e.g. "Ethernet" or the name of a WireGuard tunnel.</param>
/// <param name="Description">The driver's name for it.</param>
/// <param name="Type">What kind of adapter it is.</param>
/// <param name="IsUp">Whether it is connected right now.</param>
/// <param name="Addresses">Its addresses, IPv4 and IPv6.</param>
public sealed record NetworkAdapter(
    string Id,
    string Name,
    string Description,
    NetworkInterfaceType Type,
    bool IsUp,
    IReadOnlyList<IPAddress> Addresses);

/// <summary>
/// The adapter the user tied torrents to, usually a VPN. Neither the interface index nor the address is kept:
/// both change every time a VPN connects.
/// </summary>
public sealed record NetworkBinding(string AdapterId, string AdapterName, NetworkInterfaceType AdapterType)
{
    public static NetworkBinding To(NetworkAdapter adapter) => new(adapter.Id, adapter.Name, adapter.Type);

    /// <summary>
    /// The adapter this binding means, or null. Some VPN apps make a new adapter for each connection, so without the
    /// GUID the only adapter of the same name and type is taken. Two of them are a guess, and a wrong guess sends
    /// traffic outside the VPN: then there is no adapter.
    /// </summary>
    public NetworkAdapter? Find(IReadOnlyList<NetworkAdapter> adapters)
    {
        NetworkAdapter? same = adapters.FirstOrDefault(a => string.Equals(a.Id, AdapterId, StringComparison.OrdinalIgnoreCase));
        if (same is not null)
        {
            return same;
        }

        List<NetworkAdapter> alike = adapters
            .Where(a => a.Type == AdapterType && string.Equals(a.Name, AdapterName, StringComparison.Ordinal))
            .Take(2)
            .ToList();
        return alike.Count == 1 ? alike[0] : null;
    }
}
