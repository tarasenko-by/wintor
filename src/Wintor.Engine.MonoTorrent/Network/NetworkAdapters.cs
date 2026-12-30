using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>An adapter as it is right now, with what sockets need and settings do not show.</summary>
/// <param name="Adapter">What Core knows about it. Its addresses here are only the usable ones, the best first.</param>
/// <param name="IPv4Index">Interface index for IPv4; 0 when the adapter has no IPv4.</param>
/// <param name="IPv6Index">Interface index for IPv6; 0 when the adapter has no IPv6.</param>
/// <param name="WeakHostSend">Windows may send packets with this adapter's address through other adapters.</param>
internal sealed record AdapterInfo(NetworkAdapter Adapter, int IPv4Index, int IPv6Index, bool WeakHostSend = false);

/// <summary>The adapter and the addresses that every socket of one gate session is tied to.</summary>
internal sealed record BoundAdapter(string Id, int IPv4Index, IPAddress? IPv4, int IPv6Index, IPAddress? IPv6)
{
    /// <summary>The interface index DNS queries are sent through.</summary>
    public int Index => IPv4Index > 0 ? IPv4Index : IPv6Index;

    public IPAddress? AddressFor(AddressFamily family) => family == AddressFamily.InterNetwork ? IPv4 : IPv6;

    public int IndexFor(AddressFamily family) => family == AddressFamily.InterNetwork ? IPv4Index : IPv6Index;

    /// <summary>What <paramref name="binding"/> can use right now, or why it cannot use anything.</summary>
    public static (BoundAdapter? Adapter, NetworkWaitReason Reason) Choose(NetworkBinding binding, IReadOnlyList<AdapterInfo> adapters)
    {
        NetworkAdapter? found = binding.Find(adapters.Select(a => a.Adapter).ToList());
        if (found is null)
        {
            return (null, NetworkWaitReason.AdapterMissing);
        }

        AdapterInfo info = adapters.First(a => ReferenceEquals(a.Adapter, found));
        if (!found.IsUp)
        {
            return (null, NetworkWaitReason.AdapterDown);
        }

        if (info.WeakHostSend)
        {
            return (null, NetworkWaitReason.WeakHostSend);
        }

        IPAddress? v4 = info.IPv4Index > 0 ? found.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) : null;
        IPAddress? v6 = info.IPv6Index > 0 ? found.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6) : null;
        if (v4 is null && v6 is null)
        {
            return (null, NetworkWaitReason.NoAddress);
        }

        // A socket is held to the adapter by its address. When both disagree Windows follows the address, not
        // IP_UNICAST_IF, so an address that two connected adapters have holds nothing.
        bool shared = adapters.Any(a => a != info && a.Adapter.IsUp
            && a.Adapter.Addresses.Any(x => x.Equals(v4) || x.Equals(v6)));
        return shared
            ? (null, NetworkWaitReason.AddressNotUnique)
            : (new BoundAdapter(found.Id, info.IPv4Index, v4, info.IPv6Index, v6), NetworkWaitReason.None);
    }
}

/// <summary>What Windows says about its adapters; replaced in tests, which cannot unplug one.</summary>
internal interface INetworkAdapters
{
    /// <summary>
    /// Every adapter, Windows' internal ones without an IP index included. Takes milliseconds to tens of them, so not
    /// for every socket.
    /// </summary>
    IReadOnlyList<AdapterInfo> GetAll();

    /// <summary>
    /// Whether the adapter is connected, <paramref name="address"/> still belongs to it and keeps traffic on it.
    /// Asked for every socket and DNS query, so it must be cheap.
    /// </summary>
    bool Owns(BoundAdapter adapter, IPAddress address);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsNetworkAdapters : INetworkAdapters
{
    private const int OperStatusUp = 1;
    private const int DadStateDeprecated = 3;
    private const int DadStatePreferred = 4;

    public IReadOnlyList<AdapterInfo> GetAll()
    {
        var adapters = new List<AdapterInfo>();
        foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            try
            {
                IPInterfaceProperties properties = nic.GetIPProperties();
                int v4 = nic.Supports(NetworkInterfaceComponent.IPv4) ? properties.GetIPv4Properties()?.Index ?? 0 : 0;
                int v6 = nic.Supports(NetworkInterfaceComponent.IPv6) ? properties.GetIPv6Properties()?.Index ?? 0 : 0;

                // Public IPv6 before the VPN's private ones, and the address that lives longest: temporary ones change daily.
                List<IPAddress> addresses = properties.UnicastAddresses
                    .Where(a => IsUsable(a.Address) && a.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Preferred)
                    .OrderBy(a => a.Address.IsIPv6UniqueLocal)
                    .ThenByDescending(a => a.AddressPreferredLifetime)
                    .Select(a => a.Address)
                    .ToList();
                adapters.Add(new AdapterInfo(
                    new NetworkAdapter(nic.Id, nic.Name, nic.Description, nic.NetworkInterfaceType,
                        nic.OperationalStatus == OperationalStatus.Up, addresses),
                    v4,
                    v6,
                    HasWeakHostSend(AddressFamily.InterNetwork, v4) || HasWeakHostSend(AddressFamily.InterNetworkV6, v6)));
            }
            catch (NetworkInformationException)
            {
                // The adapter went away while we were reading it.
            }
        }

        return adapters;
    }

    public bool Owns(BoundAdapter adapter, IPAddress address)
    {
        int index = adapter.IndexFor(address.AddressFamily);

        // Windows gives a free index to the next new adapter, so the index alone does not say it is still the same one.
        var link = new byte[IfRow.Size];
        BitConverter.TryWriteBytes(link.AsSpan(IfRow.Index), index);
        if (GetIfEntry2(link) != 0
            || BitConverter.ToInt32(link, IfRow.OperStatus) != OperStatusUp
            || !Guid.TryParse(adapter.Id, out Guid id)
            || new Guid(link.AsSpan(IfRow.InterfaceGuid, 16)) != id)
        {
            return false;
        }

        if (HasWeakHostSend(address.AddressFamily, index))
        {
            return false;
        }

        var row = new byte[UnicastRow.Size];
        bool v4 = address.AddressFamily == AddressFamily.InterNetwork;
        BitConverter.TryWriteBytes(row, (short)(v4 ? 2 : 23));
        address.TryWriteBytes(row.AsSpan(v4 ? UnicastRow.IPv4Address : UnicastRow.IPv6Address), out _);
        BitConverter.TryWriteBytes(row.AsSpan(UnicastRow.InterfaceIndex), index);
        return GetUnicastIpAddressEntry(row) == 0
            && BitConverter.ToInt32(row, UnicastRow.DadState) is DadStatePreferred or DadStateDeprecated;
    }

    /// <summary>Whether an address can carry torrents: a self-assigned one means the adapter waits for a real one.</summary>
    private static bool IsUsable(IPAddress address) =>
        address.AddressFamily == AddressFamily.InterNetworkV6
            ? !address.IsIPv6LinkLocal && !address.IsIPv6Multicast
            : address.GetAddressBytes() is not [169, 254, ..];

    internal static bool HasWeakHostSend(AddressFamily family, int index)
    {
        if (index <= 0)
        {
            return false;
        }

        var row = new byte[IpInterfaceRow.Size];
        InitializeIpInterfaceEntry(row);
        BitConverter.TryWriteBytes(row, (short)(family == AddressFamily.InterNetwork ? 2 : 23));
        BitConverter.TryWriteBytes(row.AsSpan(IpInterfaceRow.InterfaceIndex), index);

        // An error means the adapter has no such family any more; its address check will fail too.
        return GetIpInterfaceEntry(row) == 0 && row[IpInterfaceRow.WeakHostSend] != 0;
    }

    // Offsets in the structures of netioapi.h, the same on x64 and ARM64. Only these few fields are needed, and the
    // structures are large and full of nested unions. The tests compare them with what .NET reports.
    private static class IfRow
    {
        public const int Size = 1352;
        public const int Index = 8;
        public const int InterfaceGuid = 12;
        public const int OperStatus = 1156;
    }

    private static class UnicastRow
    {
        public const int Size = 80;
        public const int IPv4Address = 4;
        public const int IPv6Address = 8;
        public const int InterfaceIndex = 40;
        public const int DadState = 64;
    }

    private static class IpInterfaceRow
    {
        public const int Size = 168;
        public const int InterfaceIndex = 16;
        public const int WeakHostSend = 42;
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetIfEntry2([In, Out] byte[] row);

    [DllImport("iphlpapi.dll")]
    private static extern int GetUnicastIpAddressEntry([In, Out] byte[] row);

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpInterfaceEntry([In, Out] byte[] row);

    [DllImport("iphlpapi.dll")]
    private static extern int GetIpInterfaceEntry([In, Out] byte[] row);
}
