using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>The proxy itself does not work, as opposed to a destination it could not reach.</summary>
internal sealed class ProxyException(NetworkWaitReason reason, SocketError error) : SocketException((int)error)
{
    public NetworkWaitReason Reason { get; } = reason;
}

/// <summary>
/// A SOCKS5 proxy (RFC 1928), with a name and password if it wants them (RFC 1929). Host names go to it as they are.
/// </summary>
internal sealed class Socks5Tunnel(ProxyOptions options) : ITcpTunnel
{
    private const byte Version = 5;
    private const byte NoLogin = 0;
    private const byte Password = 2;

    // Callers have limits of their own, mostly shorter. This one ends a proxy that accepts connections and says nothing.
    private static readonly TimeSpan TimeLimit = TimeSpan.FromSeconds(30);

    public EndPoint Server { get; } = IPAddress.TryParse(options.Host, out IPAddress? address)
        ? new IPEndPoint(address, options.Port)
        : new DnsEndPoint(options.Host, options.Port, AddressFamily.Unspecified);

    public Task CheckAsync(Socket server, CancellationToken cancellationToken) => LimitAsync(token => LogInAsync(server, token), cancellationToken);

    public Task OpenAsync(Socket server, EndPoint destination, CancellationToken cancellationToken) => LimitAsync(async token =>
    {
        await LogInAsync(server, token).ConfigureAwait(false);
        await SendAsync(server, [Version, 1, 0, .. Encode(destination)], token).ConfigureAwait(false);

        // Not a byte more than the answer: what follows already belongs to the connection.
        byte[] answer = await ReadAsync(server, 4, token).ConfigureAwait(false);
        if (answer[0] != Version)
        {
            throw NotSocks5();
        }

        if (answer[1] != 0)
        {
            throw new SocketException((int)Describe(answer[1]));
        }

        int addressLength = answer[3] switch
        {
            1 => 4,
            3 => (await ReadAsync(server, 1, token).ConfigureAwait(false))[0],
            4 => 16,
            _ => throw NotSocks5(),
        };
        await ReadAsync(server, addressLength + 2, token).ConfigureAwait(false);
    }, cancellationToken);

    private async Task LogInAsync(Socket server, CancellationToken token)
    {
        bool hasLogin = options.User.Length > 0;
        await SendAsync(server, hasLogin ? [Version, 2, NoLogin, Password] : [Version, 1, NoLogin], token).ConfigureAwait(false);
        byte[] choice = await ReadAsync(server, 2, token).ConfigureAwait(false);
        if (choice[0] != Version)
        {
            throw NotSocks5();
        }

        if (choice[1] == NoLogin)
        {
            return;
        }

        if (choice[1] != Password || !hasLogin)
        {
            throw LoginRefused();
        }

        byte[] user = Encoding.UTF8.GetBytes(options.User);
        byte[] password = Encoding.UTF8.GetBytes(options.Password);
        byte[] verdict;
        try
        {
            await SendAsync(server, [1, (byte)user.Length, .. user, (byte)password.Length, .. password], token).ConfigureAwait(false);
            verdict = await ReadAsync(server, 2, token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            // Some proxies just hang up on a wrong password.
            throw LoginRefused();
        }

        if (verdict[1] != 0)
        {
            throw LoginRefused();
        }
    }

    private static byte[] Encode(EndPoint destination)
    {
        (string? host, IPAddress? address, int port) = destination switch
        {
            IPEndPoint ip => (null, ip.Address, ip.Port),
            DnsEndPoint name => (name.Host, IPAddress.TryParse(name.Host, out IPAddress? literal) ? literal : null, name.Port),
            _ => throw new NotSupportedException(),
        };
        byte[] portBytes = [(byte)(port >> 8), (byte)port];
        if (address is not null)
        {
            address = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
            return [(byte)(address.AddressFamily == AddressFamily.InterNetwork ? 1 : 4), .. address.GetAddressBytes(), .. portBytes];
        }

        byte[] nameBytes = Encoding.ASCII.GetBytes(new IdnMapping().GetAscii(host!));
        return nameBytes.Length <= 255 ? [3, (byte)nameBytes.Length, .. nameBytes, .. portBytes] : throw new SocketException((int)SocketError.HostNotFound);
    }

    private static SocketError Describe(byte reply) => reply switch
    {
        2 => SocketError.AccessDenied,
        3 => SocketError.NetworkUnreachable,
        4 => SocketError.HostUnreachable,
        5 => SocketError.ConnectionRefused,
        6 => SocketError.TimedOut,
        7 => SocketError.OperationNotSupported,
        8 => SocketError.AddressFamilyNotSupported,
        _ => SocketError.ConnectionAborted,
    };

    private static ProxyException NotSocks5() => new(NetworkWaitReason.ProxyNotSocks5, SocketError.ProtocolNotSupported);

    private static ProxyException LoginRefused() => new(NetworkWaitReason.ProxyLoginRefused, SocketError.AccessDenied);

    private static async Task LimitAsync(Func<CancellationToken, Task> action, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeLimit);
        try
        {
            await action(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SocketException((int)SocketError.TimedOut);
        }
    }

    private static async Task SendAsync(Socket server, byte[] data, CancellationToken token)
    {
        for (int sent = 0; sent < data.Length;)
        {
            sent += await server.SendAsync(data.AsMemory(sent), SocketFlags.None, token).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ReadAsync(Socket server, int length, CancellationToken token)
    {
        var data = new byte[length];
        for (int read = 0; read < length;)
        {
            int count = await server.ReceiveAsync(data.AsMemory(read), SocketFlags.None, token).ConfigureAwait(false);
            read += count > 0 ? count : throw new ProxyException(NetworkWaitReason.ProxyUnreachable, SocketError.ConnectionReset);
        }

        return data;
    }
}
