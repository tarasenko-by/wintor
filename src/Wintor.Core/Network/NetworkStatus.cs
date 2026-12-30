namespace Wintor.Core;

/// <summary>Which network torrents may use right now.</summary>
public enum NetworkState
{
    /// <summary>No adapter is chosen: Windows decides, as for any other app.</summary>
    Unrestricted,

    /// <summary>Torrents use only the chosen adapter.</summary>
    Bound,

    /// <summary>The chosen adapter or proxy cannot be used, so torrents have no network at all.</summary>
    WaitingForAdapter,
}

/// <summary>Why <see cref="NetworkState.WaitingForAdapter"/>.</summary>
public enum NetworkWaitReason
{
    None,

    /// <summary>Windows has no such adapter: the VPN is off, or its app replaced the adapter.</summary>
    AdapterMissing,

    /// <summary>The adapter exists but is not connected.</summary>
    AdapterDown,

    /// <summary>The adapter is connected but has no usable address yet.</summary>
    NoAddress,

    /// <summary>Another connected adapter has the same address, so the address does not tell them apart.</summary>
    AddressNotUnique,

    /// <summary>
    /// Windows is set to let this adapter's address leave through other adapters ("weak host send", which internet
    /// sharing also turns on), so the address does not keep the traffic inside.
    /// </summary>
    WeakHostSend,

    /// <summary>The adapter is ready; Wintor waits a moment for it to settle, for torrents to stop or for the proxy's answer.</summary>
    Settling,

    /// <summary>A proxy is turned on without a usable address or login.</summary>
    ProxyIncomplete,

    /// <summary>The proxy does not answer.</summary>
    ProxyUnreachable,

    /// <summary>The proxy does not accept the user name and password, or wants some and there are none.</summary>
    ProxyLoginRefused,

    /// <summary>Something answers at the proxy's address, but not as a SOCKS5 proxy.</summary>
    ProxyNotSocks5,
}

/// <param name="State">Which network torrents may use.</param>
/// <param name="Binding">The chosen adapter, if there is one.</param>
/// <param name="Reason">Why torrents wait, if they do.</param>
public sealed record NetworkStatus(NetworkState State, NetworkBinding? Binding = null, NetworkWaitReason Reason = NetworkWaitReason.None)
{
    public static NetworkStatus Unrestricted { get; } = new(NetworkState.Unrestricted);
}
