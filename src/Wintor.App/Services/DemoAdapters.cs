using System.Net;
using System.Net.NetworkInformation;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>The network adapters of "wintor --demo": made up, so screenshots show nobody's real network.</summary>
public sealed class DemoAdapters : INetworkAdapterList
{
    private static readonly IReadOnlyList<NetworkAdapter> Adapters =
    [
        new("{00000000-0000-0000-0000-000000000001}", "Ethernet", "Ethernet Controller", NetworkInterfaceType.Ethernet, true, [IPAddress.Loopback]),
        new("{00000000-0000-0000-0000-000000000002}", "Home VPN", "WireGuard Tunnel", NetworkInterfaceType.Ppp, true, [IPAddress.Loopback]),
        new("{00000000-0000-0000-0000-000000000003}", "Work VPN", "OpenVPN Data Channel Offload", NetworkInterfaceType.Ppp, false, []),
    ];

    public IReadOnlyList<NetworkAdapter> GetAll() => Adapters;

    /// <summary>What the engine would say about a choice: the demo has no engine that could.</summary>
    public NetworkStatus StatusOf(NetworkBinding? binding, ProxyOptions? proxy)
    {
        NetworkWaitReason reason = binding is not null && binding.Find(Adapters)?.IsUp != true ? NetworkWaitReason.AdapterDown
            : proxy is { IsComplete: false } ? NetworkWaitReason.ProxyIncomplete
            : proxy?.Host.EndsWith(".invalid", StringComparison.OrdinalIgnoreCase) == true ? NetworkWaitReason.ProxyUnreachable
            : NetworkWaitReason.None;
        return reason != NetworkWaitReason.None ? new NetworkStatus(NetworkState.WaitingForAdapter, binding, reason)
            : binding is null ? NetworkStatus.Unrestricted
            : new NetworkStatus(NetworkState.Bound, binding);
    }
}
