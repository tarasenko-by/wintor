namespace Wintor.Core;

/// <summary>Which network torrents may use right now.</summary>
public enum NetworkState
{
    /// <summary>No adapter is chosen: Windows decides, as for any other app.</summary>
    Unrestricted,

    /// <summary>Torrents use only the chosen adapter.</summary>
    Bound,

    /// <summary>The chosen adapter cannot be used, so torrents have no network at all.</summary>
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

    /// <summary>The adapter is ready; Wintor waits a moment for it to settle and for torrents to stop.</summary>
    Settling,
}

/// <param name="State">Which network torrents may use.</param>
/// <param name="Binding">The chosen adapter; null when <see cref="NetworkState.Unrestricted"/>.</param>
/// <param name="Reason">Why torrents wait, if they do.</param>
public sealed record NetworkStatus(NetworkState State, NetworkBinding? Binding = null, NetworkWaitReason Reason = NetworkWaitReason.None)
{
    public static NetworkStatus Unrestricted { get; } = new(NetworkState.Unrestricted);
}
