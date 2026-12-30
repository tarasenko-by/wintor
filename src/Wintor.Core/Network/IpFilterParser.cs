using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Wintor.Core;

/// <param name="Filter">The addresses to block.</param>
/// <param name="Loaded">Lines understood, including the ones that allow their range.</param>
/// <param name="Skipped">Lines that make no sense; the user is told how many.</param>
public sealed record IpFilterResult(IpFilter Filter, int Loaded, int Skipped);

/// <summary>
/// Reads block lists in the formats torrent clients share, line by line, so one file may mix them:
/// <list type="bullet">
/// <item><c>.dat</c> (eMule): <c>001.002.003.000 - 001.002.003.255 , 000 , name</c>, blocked below level 128;</item>
/// <item><c>.p2p</c> (PeerGuardian): <c>name:1.2.3.0-1.2.3.255</c>;</item>
/// <item>CIDR and single addresses: <c>1.2.3.0/24</c>, <c>2001:db8::/32</c>, <c>1.2.3.4</c>.</item>
/// </list>
/// Empty lines and lines that start with <c>#</c>, <c>;</c> or <c>//</c> are comments; a CIDR line may end with one.
/// </summary>
public static class IpFilterParser
{
    // In .dat files the level says how much the range is trusted; eMule's own limit is 127.
    private const int FirstAllowedLevel = 128;

    public static IpFilterResult Parse(string text)
    {
        using var reader = new StringReader(text);
        return Parse(reader);
    }

    public static IpFilterResult Parse(TextReader reader)
    {
        var blocked = new List<IpRange>();
        int loaded = 0;
        int skipped = 0;
        while (reader.ReadLine() is { } raw)
        {
            ReadOnlySpan<char> line = raw.AsSpan().Trim();
            if (line.IsEmpty || line[0] is '#' or ';' || line.StartsWith("//"))
            {
                continue;
            }

            if (!TryParseLine(line, out IpRange range, out bool isBlocked))
            {
                skipped++;
                continue;
            }

            loaded++;
            if (isBlocked)
            {
                blocked.Add(range);
            }
        }

        return new IpFilterResult(new IpFilter(blocked), loaded, skipped);
    }

    private static bool TryParseLine(ReadOnlySpan<char> line, out IpRange range, out bool isBlocked)
    {
        isBlocked = true;
        if (TryParseAddresses(line, out range))
        {
            return true;
        }

        // .dat: the range, a comma, the level, and maybe a comma and a name, which may hold anything.
        int comma = line.IndexOf(',');
        if (comma > 0 && TryParseAddresses(line[..comma], out range))
        {
            ReadOnlySpan<char> level = line[(comma + 1)..];
            int end = level.IndexOf(',');
            if (!int.TryParse(end < 0 ? level : level[..end], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value))
            {
                return false;
            }

            isBlocked = value < FirstAllowedLevel;
            return true;
        }

        // CIDR lists such as Spamhaus DROP explain each line: "1.10.16.0/20 ; SBL256894".
        int comment = line.IndexOfAny('#', ';');
        if (comment > 0 && TryParseAddresses(line[..comment], out range))
        {
            return true;
        }

        // .p2p: the name may hold colons and even addresses, so the range is what follows the last possible colon.
        // An IPv6 range has colons too: try the longest tail first, or "x:2001:db8::1-…" would lose its beginning.
        for (int colon = line.IndexOf(':'); colon >= 0;)
        {
            if (TryParseRange(line[(colon + 1)..], out range))
            {
                return true;
            }

            int next = line[(colon + 1)..].IndexOf(':');
            colon = next < 0 ? -1 : colon + 1 + next;
        }

        return false;
    }

    private static bool TryParseAddresses(ReadOnlySpan<char> text, out IpRange range)
    {
        text = text.Trim();
        int slash = text.IndexOf('/');
        if (slash > 0)
        {
            return TryParseCidr(text[..slash], text[(slash + 1)..], out range);
        }

        if (TryParseRange(text, out range))
        {
            return true;
        }

        if (TryParseAddress(text, out IPAddress? single))
        {
            range = new IpRange(single, single);
            return true;
        }

        return false;
    }

    private static bool TryParseRange(ReadOnlySpan<char> text, out IpRange range)
    {
        range = default;
        int dash = text.IndexOf('-');
        if (dash <= 0
            || !TryParseAddress(text[..dash], out IPAddress? first)
            || !TryParseAddress(text[(dash + 1)..], out IPAddress? last)
            || first.AddressFamily != last.AddressFamily)
        {
            return false;
        }

        range = new IpRange(first, last);
        return first.AddressFamily == AddressFamily.InterNetwork
            ? IpFilter.ToUInt32(first) <= IpFilter.ToUInt32(last)
            : IpFilter.ToUInt128(first) <= IpFilter.ToUInt128(last);
    }

    private static bool TryParseCidr(ReadOnlySpan<char> text, ReadOnlySpan<char> prefixText, out IpRange range)
    {
        range = default;
        if (!TryParseUnmapped(text, out IPAddress? address)
            || !int.TryParse(prefixText, NumberStyles.AllowTrailingWhite, CultureInfo.InvariantCulture, out int prefix))
        {
            return false;
        }

        byte[] first = address.GetAddressBytes();
        if (prefix < 0 || prefix > first.Length * 8)
        {
            return false;
        }

        byte[] last = (byte[])first.Clone();
        for (int i = 0; i < first.Length; i++)
        {
            // How many leading bits of this byte belong to the network.
            int bits = Math.Clamp(prefix - (i * 8), 0, 8);
            byte host = (byte)(0xFF >> bits);
            first[i] &= (byte)~host;
            last[i] |= host;
        }

        var start = new IPAddress(first);
        var end = new IPAddress(last);
        if (start.IsIPv4MappedToIPv6 != end.IsIPv4MappedToIPv6)
        {
            // Wider than all of ::ffff:0:0/96: it holds IPv4 addresses as well as IPv6 ones, which no list means.
            return false;
        }

        range = new IpRange(IpFilter.Normalize(start), IpFilter.Normalize(end));
        return true;
    }

    private static bool TryParseAddress(ReadOnlySpan<char> text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address)
    {
        if (!TryParseUnmapped(text, out address))
        {
            return false;
        }

        address = IpFilter.Normalize(address);
        return true;
    }

    private static bool TryParseUnmapped(ReadOnlySpan<char> text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address)
    {
        text = text.Trim();
        if (text.Contains(':'))
        {
            // A zone ("%12") or brackets mean nothing in a list.
            address = null;
            return !text.ContainsAny('%', '[', ']') && IPAddress.TryParse(text, out address);
        }

        return TryParseIPv4(text, out address);
    }

    /// <summary>
    /// Four decimal numbers. <see cref="IPAddress.Parse(string)"/> reads the leading zeros of .dat files as octal
    /// ("010" is 8) and accepts "1.2" and "16909060", which in a list are mistakes.
    /// </summary>
    private static bool TryParseIPv4(ReadOnlySpan<char> text, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        Span<byte> bytes = stackalloc byte[4];
        for (int i = 0; i < 4; i++)
        {
            int dot = text.IndexOf('.');
            if (dot < 0 != (i == 3))
            {
                return false;
            }

            ReadOnlySpan<char> part = dot < 0 ? text : text[..dot];
            if (part.Length is 0 or > 3 || !byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i]))
            {
                return false;
            }

            text = dot < 0 ? default : text[(dot + 1)..];
        }

        address = new IPAddress(bytes);
        return true;
    }
}
