using System.Text;

namespace Wintor.Core;

/// <summary>
/// The SOCKS5 proxy that carries everything torrents send. An incomplete one is still a proxy: torrents then have no
/// network, rather than a direct one.
/// </summary>
/// <param name="Host">Its name or address.</param>
/// <param name="User">Empty when the proxy asks for no name and password.</param>
public sealed record ProxyOptions(string Host, int Port, string User = "", string Password = "")
{
    /// <summary>What the protocol can carry (RFC 1929), in bytes.</summary>
    public const int MaxLoginLength = 255;

    public bool IsComplete =>
        Uri.CheckHostName(Host) != UriHostNameType.Unknown
        && Port is >= 1 and <= 65535
        && Encoding.UTF8.GetByteCount(User) <= MaxLoginLength
        && Encoding.UTF8.GetByteCount(Password) <= MaxLoginLength;

    /// <summary>Without the name and the password: this ends up in logs and error messages.</summary>
    public override string ToString() => $"{Host}:{Port}";
}
