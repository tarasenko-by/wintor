using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;

namespace Wintor.Core.Feeds;

/// <summary>
/// Checks of web addresses that come from a user or a feed. Such an address often holds the user's personal key
/// (passkey, API key) in its query, path or user name, so it must never reach a log, an exception or a message:
/// use <see cref="Describe"/> there.
/// </summary>
public static class FeedAddress
{
    /// <summary>What a person types or pastes: with or without a scheme, also the old "feed:" one.</summary>
    public static bool TryParse(string? text, [NotNullWhen(true)] out Uri? address)
    {
        address = null;
        string value = text?.Trim() ?? "";
        if (value.StartsWith("feed:", StringComparison.OrdinalIgnoreCase))
        {
            value = value["feed:".Length..].TrimStart('/');
        }

        // Pasted into the wrong box: with "https://" in front it would pass for a site named "magnet".
        if (value.Length == 0 || value.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!value.Contains("://", StringComparison.Ordinal))
        {
            value = "https://" + value;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? parsed) || !IsWeb(parsed))
        {
            return false;
        }

        address = parsed;
        return true;
    }

    public static bool IsWeb([NotNullWhen(true)] Uri? address) =>
        address is { IsAbsoluteUri: true, Host.Length: > 0 }
        && (address.Scheme == Uri.UriSchemeHttp || address.Scheme == Uri.UriSchemeHttps);

    /// <summary>The site only ("example.org:8080"): the one part of an address that is safe to show or log.</summary>
    public static string Describe(Uri? address) => IsWeb(address) ? address.Authority : "unknown address";

    /// <summary>
    /// The address is on this PC or the local network. Judged by the address as written, without asking DNS.
    /// </summary>
    public static bool IsLocal(Uri address)
    {
        if (address.IsLoopback)
        {
            return true;
        }

        string host = address.IdnHost.TrimEnd('.');
        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            return IsLocal(ip);
        }

        return !host.Contains('.', StringComparison.Ordinal)
            || new[] { ".localhost", ".local", ".lan", ".internal", ".home.arpa" }
                .Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A feed on the internet must not make Wintor send requests to the user's router or other devices at home. A
    /// feed that is itself local (Prowlarr, Jackett) may.
    /// </summary>
    public static bool MayLinkTo(Uri from, Uri to) => IsWeb(to) && (!IsLocal(to) || IsLocal(from));

    private static bool IsLocal(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
        {
            ip = ip.MapToIPv4();
        }

        if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any))
        {
            return true;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal;
        }

        byte[] b = ip.GetAddressBytes();
        return b[0] is 0 or 10
            || (b[0] == 172 && b[1] is >= 16 and <= 31)
            || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254)
            || (b[0] == 100 && b[1] is >= 64 and <= 127); // carrier NAT, Tailscale
    }
}
