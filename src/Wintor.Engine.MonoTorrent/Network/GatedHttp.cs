using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using MonoTorrent;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// HTTP for trackers and web seeds over the sockets of one <see cref="GateSession"/>. Connections are reused as
/// MonoTorrent does, but only within the session.
/// </summary>
internal sealed class GatedHttp(GateSession session) : IDisposable
{
    // What MonoTorrent's own client sends; it does not publish the value, and some trackers check it.
    private static readonly string UserAgent = GetEngineUserAgent();

    private static readonly HttpMessageHandler ClosedHandler = new RefusingHandler();

    private readonly Lock _lock = new();
    private readonly Dictionary<(AddressFamily, bool), SocketsHttpHandler> _handlers = [];
    private SocketsHttpHandler? _general;
    private bool _disposed;

    /// <summary>
    /// The client for <paramref name="gate"/> as it is now. With a closed gate it is one that fails every request:
    /// MonoTorrent expects errors from the request, not from getting a client.
    /// </summary>
    public static HttpClient CreateClient(NetworkGate gate, AddressFamily family, bool filtered) =>
        gate.Current?.CreateHttpClient(family, filtered) ?? CreateClient(ClosedHandler);

    public HttpClient CreateClient(AddressFamily family, bool filtered)
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return CreateClient(ClosedHandler);
            }

            if (!_handlers.TryGetValue((family, filtered), out SocketsHttpHandler? handler))
            {
                handler = CreateHandler(family, filtered);
                _handlers.Add((family, filtered), handler);
            }

            return CreateClient(handler);
        }
    }

    /// <summary>
    /// The client for feeds and other sites, or null when the session is closed. IPv4 and IPv6 in one; redirects are left
    /// to the caller, who has rules for them; no cookies, which would link one feed to another. The filter does not apply,
    /// as to trackers: it is a list of peers.
    /// </summary>
    public HttpClient? CreateGeneralClient()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return null;
            }

            if (_general is null)
            {
                _general = CreateHandler(AddressFamily.Unspecified, filtered: false);
                _general.AllowAutoRedirect = false;
                _general.UseCookies = false;
            }

            // Callers have time limits of their own, and name themselves: this is not the torrent engine talking.
            return new HttpClient(_general, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            _general?.Dispose();
            foreach (SocketsHttpHandler handler in _handlers.Values)
            {
                handler.Dispose();
            }

            _handlers.Clear();
        }
    }

    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        var client = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.Add("User-Agent", UserAgent);
        return client;
    }

    private static string GetEngineUserAgent()
    {
        using HttpClient client = Factories.Default.CreateHttpClient();
        return client.DefaultRequestHeaders.UserAgent.ToString();
    }

    private SocketsHttpHandler CreateHandler(AddressFamily family, bool filtered)
    {
        bool unrestricted = session.Route.IsUnrestricted;
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),

            // The Windows proxy may be anywhere, and finding it may take a download of its own.
            UseProxy = unrestricted,
            ConnectCallback = async (context, cancellationToken) =>
            {
                Uri? target = context.InitialRequestMessage.RequestUri;
                bool throughWindowsProxy = target is not null && !string.Equals(target.IdnHost, context.DnsEndPoint.Host, StringComparison.OrdinalIgnoreCase);

                // The filter is about who gets the traffic in the end, not about the user's own proxy. What the proxy
                // finds behind a name is its business, but an address in the link can be checked.
                if (filtered && throughWindowsProxy && IPAddress.TryParse(target!.IdnHost, out IPAddress? address) && session.IsBlocked(address))
                {
                    throw new SocketException((int)SocketError.AccessDenied);
                }

                var destination = new DnsEndPoint(context.DnsEndPoint.Host, context.DnsEndPoint.Port, family);
                Socket socket = await session.ConnectAsync(destination, filtered && !throughWindowsProxy, cancellationToken).ConfigureAwait(false);
                socket.NoDelay = true;
                return new NetworkStream(socket, ownsSocket: true);
            },
        };

        if (!unrestricted)
        {
            // Windows downloads missing intermediate certificates itself, through any adapter it likes.
            handler.SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy
                {
                    DisableCertificateDownloads = true,
                    RevocationMode = X509RevocationMode.NoCheck,
                },
            };
        }

        return handler;
    }

    private sealed class RefusingHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("The network is closed.", NetworkGate.Closed()));
    }
}
