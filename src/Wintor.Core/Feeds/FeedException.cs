using System.Net;

namespace Wintor.Core.Feeds;

/// <summary>Why a feed or a torrent from it could not be downloaded. The app words each one for the user.</summary>
public enum FeedFailure
{
    None,

    /// <summary>Wintor may not use the network now (it waits for the chosen adapter). Says nothing about the feed.</summary>
    NetworkClosed,

    /// <summary>No connection, no such site, or the connection broke.</summary>
    Unreachable,

    /// <summary>The site's certificate is not valid.</summary>
    InsecureConnection,
    Timeout,

    /// <summary>401 or 403: often an expired key in the address.</summary>
    AccessDenied,

    /// <summary>404 or 410.</summary>
    NotFound,

    /// <summary>429, or 503 with a time to come back.</summary>
    TooManyRequests,
    ServerError,

    /// <summary>Too many redirects, or one that leads from HTTPS to HTTP or into the local network.</summary>
    BadRedirect,
    TooLarge,
    NotAFeed,
    NotATorrent,

    /// <summary>Downloaded, but the app could not add it.</summary>
    AddFailed,
}

/// <summary>
/// A failed download. The message names the site only, and the original exception is deliberately not attached: its
/// text may quote the address or the content, and those hold the user's personal key.
/// </summary>
public sealed class FeedException(FeedFailure failure, Uri? address, HttpStatusCode? status = null, TimeSpan? retryAfter = null)
    : Exception($"{FeedAddress.Describe(address)}: {failure}{(status is { } code ? $" (HTTP {(int)code})" : "")}")
{
    public FeedFailure Failure { get; } = failure;

    public HttpStatusCode? Status { get; } = status;

    /// <summary>How long the server asked to stay away.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;
}
