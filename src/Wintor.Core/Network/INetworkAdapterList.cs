namespace Wintor.Core;

/// <summary>The network adapters of this PC, for the user to choose from.</summary>
public interface INetworkAdapterList
{
    /// <summary>
    /// The adapters torrents could be tied to, connected ones first. May take tens of milliseconds, so not on the UI
    /// thread.
    /// </summary>
    IReadOnlyList<NetworkAdapter> GetAll();
}
