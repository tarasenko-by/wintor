namespace Wintor.Core;

/// <summary>
/// HTTP for what is not a torrent but belongs to them, such as feeds and the .torrent files they link to. It goes
/// through the network chosen for torrents and never past it.
/// </summary>
public interface INetworkHttp
{
    /// <summary>
    /// A client for the network as it is now, or null while torrents have none. Ask again for every request: a client
    /// ends with the network it was made for. It follows no redirects and keeps no cookies. Do not dispose it.
    /// </summary>
    HttpClient? GetClient();

    /// <summary>There is a network again, or another one. Raised on any thread.</summary>
    event Action? Restored;
}
