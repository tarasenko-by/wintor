using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;

namespace Wintor.Core.Feeds;

/// <summary>A torrent as downloaded: the bytes of a .torrent file, or a magnet link the site redirected to.</summary>
public sealed record FeedTorrentFile(byte[]? File, string? MagnetLink, string? InfoHash)
{
    public override string ToString() => $"FeedTorrentFile {InfoHash}";
}

/// <summary>
/// Downloads feeds and the .torrent files they link to. Keeps no connections of its own: every request asks
/// <c>getClient</c> for an <see cref="HttpClient"/>, so that with a VPN adapter or a proxy chosen nothing goes past it.
/// <para>What the network layer has to give:</para>
/// <list type="bullet">
/// <item>A client bound to the network as it is <b>now</b>; it is asked for again on every request and never kept.
/// Null while the network is closed: then nothing is sent, and the feed is not blamed for it. The client is not
/// disposed here.</item>
/// <item>Names resolved through the same adapter or proxy, both IPv4 and IPv6 (one client, not one per family).</item>
/// <item><see cref="SocketsHttpHandler.AllowAutoRedirect"/> off, or the limits on redirects below do not work.</item>
/// <item><see cref="SocketsHttpHandler.UseCookies"/> off: feeds need no cookies, and they would link one to another.</item>
/// <item>Certificates checked as usual. The timeout may be anything over <see cref="Timeout"/>.</item>
/// </list>
/// </summary>
public sealed class FeedDownloader(Func<HttpClient?> getClient, TimeProvider? time = null)
{
    /// <summary>After decompression.</summary>
    public const int MaxFeedBytes = 8 * 1024 * 1024;

    public const int MaxTorrentBytes = 10 * 1024 * 1024;
    public const int MaxRedirects = 5;

    /// <summary>For a whole download, redirects included.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Downloads a feed. With the <paramref name="etag"/> and <paramref name="lastModified"/> of the last download the
    /// server may answer that nothing changed (<see cref="FeedContent.IsNotModified"/>).
    /// </summary>
    /// <exception cref="FeedException">Anything that went wrong, except cancellation.</exception>
    public async Task<FeedContent> GetFeedAsync(Uri address, string? etag = null, string? lastModified = null, CancellationToken cancellationToken = default)
    {
        Reply reply = await SendAsync(address, address, MaxFeedBytes, request =>
        {
            request.Headers.TryAddWithoutValidation("Accept", "application/rss+xml, application/atom+xml, application/xml;q=0.9, text/xml;q=0.9, */*;q=0.5");
            AddRaw(request, "If-None-Match", etag);
            AddRaw(request, "If-Modified-Since", lastModified);
        }, cancellationToken).ConfigureAwait(false);

        if (reply.Status == HttpStatusCode.NotModified)
        {
            return new FeedContent { IsNotModified = true, ETag = reply.ETag ?? etag, LastModified = reply.LastModified ?? lastModified };
        }

        if (reply.Body is null)
        {
            throw new FeedException(FeedFailure.BadRedirect, address);
        }

        // Parsing megabytes of XML would be felt if the caller is the UI thread.
        FeedContent content = await Task.Run(() => FeedParser.Parse(reply.Body, reply.Address, reply.Charset), cancellationToken).ConfigureAwait(false);
        return content with { ETag = reply.ETag, LastModified = reply.LastModified };
    }

    /// <param name="link">The link from the feed.</param>
    /// <param name="feedAddress">The feed's own address: decides whether the link may lead into the local network.</param>
    /// <exception cref="FeedException">Anything that went wrong, except cancellation.</exception>
    public async Task<FeedTorrentFile> GetTorrentAsync(Uri link, Uri feedAddress, CancellationToken cancellationToken = default)
    {
        if (!FeedAddress.MayLinkTo(feedAddress, link))
        {
            throw new FeedException(FeedFailure.BadRedirect, link);
        }

        Reply reply = await SendAsync(link, feedAddress, MaxTorrentBytes,
            request => request.Headers.TryAddWithoutValidation("Accept", "application/x-bittorrent, */*;q=0.5"), cancellationToken).ConfigureAwait(false);
        if (reply.Magnet is not null)
        {
            return new FeedTorrentFile(null, reply.Magnet, InfoHash.FromMagnet(reply.Magnet));
        }

        return reply.Body is not null && InfoHash.TryFromTorrentFile(reply.Body, out string? infoHash)
            ? new FeedTorrentFile(reply.Body, null, infoHash)
            : throw new FeedException(FeedFailure.NotATorrent, link);
    }

    private async Task<Reply> SendAsync(Uri address, Uri feedAddress, int maxBytes, Action<HttpRequestMessage> prepare, CancellationToken cancellationToken)
    {
        using var timeout = new CancellationTokenSource(Timeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        Uri current = address;
        try
        {
            for (int redirects = 0; ; redirects++)
            {
                HttpClient client = getClient() ?? throw new FeedException(FeedFailure.NetworkClosed, address);
                using HttpRequestMessage request = CreateRequest(current, address);
                prepare(request);
                using HttpResponseMessage response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);

                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    string? location = GetRaw(response.Headers, "Location");
                    if (TorrentInput.IsMagnetLink(location)) // Prowlarr and Jackett do this
                    {
                        return new Reply(response.StatusCode, current) { Magnet = location };
                    }

                    if (redirects >= MaxRedirects
                        || !Uri.TryCreate(current, location, out Uri? next)
                        || !FeedAddress.MayLinkTo(feedAddress, next)
                        || (current.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)) // would show the key to everyone on the way
                    {
                        throw new FeedException(FeedFailure.BadRedirect, address);
                    }

                    current = next;
                    continue;
                }

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    return CreateReply(response, current, null);
                }

                if (!response.IsSuccessStatusCode)
                {
                    TimeSpan? retryAfter = GetRetryAfter(response);
                    throw new FeedException(Classify(response.StatusCode, retryAfter), address, response.StatusCode, retryAfter);
                }

                byte[] body = await ReadAsync(response, maxBytes, address, linked.Token).ConfigureAwait(false);
                return CreateReply(response, current, body);
            }
        }
        catch (OperationCanceledException)
        {
            // A new one: whatever text the original has, it does not go further.
            cancellationToken.ThrowIfCancellationRequested();
            throw new FeedException(FeedFailure.Timeout, address);
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.SecureConnectionError)
        {
            throw new FeedException(FeedFailure.InsecureConnection, address);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidDataException or InvalidOperationException
            or NotSupportedException or FormatException or ArgumentException)
        {
            // The last four are a client closed under our feet (ObjectDisposedException) and headers HttpClient rejects.
            throw new FeedException(FeedFailure.Unreachable, address);
        }
    }

    private static HttpRequestMessage CreateRequest(Uri address, Uri original)
    {
        // "https://user:password@site/": HttpClient ignores the first part, so it goes where it belongs.
        string userInfo = address.UserInfo;
        if (userInfo.Length > 0)
        {
            address = new UriBuilder(address) { UserName = "", Password = "" }.Uri;
        }
        else if (Uri.Compare(address, original, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0)
        {
            userInfo = original.UserInfo;
        }

        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.TryAddWithoutValidation("User-Agent", "Wintor");
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate, br");
        if (userInfo.Length > 0)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(userInfo))));
        }

        return request;
    }

    private static async Task<byte[]> ReadAsync(HttpResponseMessage response, int maxBytes, Uri address, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength > maxBytes)
        {
            throw new FeedException(FeedFailure.TooLarge, address);
        }

        // Decompressed here and not by the handler, which may or may not do it; counted after, so a few kilobytes that
        // unpack to gigabytes stop at the limit too.
        Stream raw = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        Stream body = response.Content.Headers.ContentEncoding.LastOrDefault()?.ToLowerInvariant() switch
        {
            "gzip" or "x-gzip" => new GZipStream(raw, CompressionMode.Decompress),
            "deflate" => new ZLibStream(raw, CompressionMode.Decompress),
            "br" => new BrotliStream(raw, CompressionMode.Decompress),
            _ => raw,
        };
        await using (body.ConfigureAwait(false))
        {
            var result = new MemoryStream();
            byte[] buffer = new byte[64 * 1024];
            while (true)
            {
                int read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    return result.ToArray();
                }

                if (result.Length + read > maxBytes)
                {
                    throw new FeedException(FeedFailure.TooLarge, address);
                }

                result.Write(buffer, 0, read);
            }
        }
    }

    private static FeedFailure Classify(HttpStatusCode status, TimeSpan? retryAfter) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => FeedFailure.AccessDenied,
        HttpStatusCode.NotFound or HttpStatusCode.Gone => FeedFailure.NotFound,
        HttpStatusCode.TooManyRequests => FeedFailure.TooManyRequests,
        HttpStatusCode.ServiceUnavailable when retryAfter is not null => FeedFailure.TooManyRequests,
        _ => FeedFailure.ServerError,
    };

    private TimeSpan? GetRetryAfter(HttpResponseMessage response)
    {
        string? value = GetRaw(response.Headers, "Retry-After")?.Trim();
        TimeSpan? delay = long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long seconds)
            ? TimeSpan.FromSeconds(Math.Min(seconds, 365L * 24 * 3600))
            : FeedDate.Parse(value) - _time.GetUtcNow();
        return delay > TimeSpan.Zero ? delay : null;
    }

    private static Reply CreateReply(HttpResponseMessage response, Uri address, byte[]? body) => new(response.StatusCode, address)
    {
        Body = body,
        ETag = GetRaw(response.Headers, "ETag"),
        LastModified = GetRaw(response.Content.Headers, "Last-Modified"),
        Charset = response.Content.Headers.ContentType?.CharSet,
    };

    // As sent, not as parsed: servers compare these letter by letter, and some send what HttpClient calls invalid.
    private static string? GetRaw(HttpHeaders headers, string name) =>
        headers.NonValidated.TryGetValues(name, out HeaderStringValues values) ? values.FirstOrDefault() : null;

    private static void AddRaw(HttpRequestMessage request, string name, string? value)
    {
        if (!string.IsNullOrEmpty(value))
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }

    private sealed class Reply(HttpStatusCode status, Uri address)
    {
        public HttpStatusCode Status { get; } = status;

        /// <summary>After redirects.</summary>
        public Uri Address { get; } = address;

        public byte[]? Body { get; init; }

        public string? Magnet { get; init; }

        public string? ETag { get; init; }

        public string? LastModified { get; init; }

        public string? Charset { get; init; }
    }
}
