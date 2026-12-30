namespace Wintor.Core;

public sealed class EngineOptions
{
    /// <summary>Where the engine keeps its state, resume data and metadata cache.</summary>
    public required string DataDirectory { get; init; }

    /// <summary>TCP/UDP port for incoming peer connections.</summary>
    public int ListenPort { get; init; } = 52413;

    /// <summary>Bytes per second; 0 means unlimited.</summary>
    public int MaxDownloadRate { get; init; }

    /// <summary>Bytes per second; 0 means unlimited.</summary>
    public int MaxUploadRate { get; init; }

    /// <summary>The only network adapter torrents may use; null lets Windows choose, as for any other app.</summary>
    public NetworkBinding? Binding { get; init; }

    /// <summary>
    /// The proxy all torrent traffic goes through; null for none. With one there is no DHT, no UDP tracker and no
    /// incoming connection, and never a direct connection instead.
    /// </summary>
    public ProxyOptions? Proxy { get; init; }

    /// <summary>Addresses torrents do not talk to. Trackers are not filtered.</summary>
    public IpFilter IpFilter { get; init; } = IpFilter.Empty;
}
