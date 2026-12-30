using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>The adapters Windows has, without the ones nobody means by "network".</summary>
[SupportedOSPlatform("windows")]
public sealed class NetworkAdapterList : INetworkAdapterList
{
    private readonly INetworkAdapters _adapters;

    public NetworkAdapterList()
        : this(new WindowsNetworkAdapters())
    {
    }

    internal NetworkAdapterList(INetworkAdapters adapters) => _adapters = adapters;

    public IReadOnlyList<NetworkAdapter> GetAll() => _adapters.GetAll()
        .Where(IsForPeople)
        .Select(a => a.Adapter)
        .OrderByDescending(a => a.IsUp)
        .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
        .ToList();

    private static bool IsForPeople(AdapterInfo info) =>
        (info.IPv4Index > 0 || info.IPv6Index > 0)
        && info.Adapter.Type != NetworkInterfaceType.Loopback

        // Windows makes a pair of these for every Wi-Fi card ("Local Area Connection* 9"); they never carry internet.
        && !info.Adapter.Description.StartsWith("Microsoft Wi-Fi Direct Virtual Adapter", StringComparison.OrdinalIgnoreCase);
}
