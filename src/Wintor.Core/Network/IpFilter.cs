using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;

namespace Wintor.Core;

/// <summary>An inclusive range of addresses of one family.</summary>
public readonly record struct IpRange(IPAddress First, IPAddress Last);

/// <summary>
/// An immutable set of blocked addresses. Lists have hundreds of thousands of ranges and every connection asks, so
/// ranges are merged, sorted and searched in O(log n); IPv4 and IPv6 are separate.
/// </summary>
public sealed class IpFilter
{
    private readonly uint[] _first4;
    private readonly uint[] _last4;
    private readonly UInt128[] _first6;
    private readonly UInt128[] _last6;

    /// <exception cref="ArgumentException">A range mixes families or ends before it starts.</exception>
    public IpFilter(IEnumerable<IpRange> ranges)
    {
        var v4 = new List<(uint First, uint Last)>();
        var v6 = new List<(UInt128 First, UInt128 Last)>();
        foreach (IpRange range in ranges)
        {
            IPAddress first = Normalize(range.First);
            IPAddress last = Normalize(range.Last);
            if (first.AddressFamily != last.AddressFamily)
            {
                throw new ArgumentException("A range must not mix IPv4 and IPv6.", nameof(ranges));
            }

            if (first.AddressFamily == AddressFamily.InterNetwork)
            {
                v4.Add((ToUInt32(first), ToUInt32(last)));
            }
            else
            {
                v6.Add((ToUInt128(first), ToUInt128(last)));
            }
        }

        (_first4, _last4) = Merge(v4, uint.MaxValue, static x => x + 1);
        (_first6, _last6) = Merge(v6, UInt128.MaxValue, static x => x + 1);
    }

    public static IpFilter Empty { get; } = new([]);

    /// <summary>Blocks every address. Stands in for a chosen list until it is read, so that nobody slips through before.</summary>
    public static IpFilter Everything { get; } = new(
    [
        new IpRange(IPAddress.Any, IPAddress.Broadcast),
        new IpRange(IPAddress.IPv6Any, IPAddress.Parse("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")),
    ]);

    /// <summary>How many separate ranges are left after merging the ones that overlap or touch.</summary>
    public int RangeCount => _first4.Length + _first6.Length;

    public bool IsBlocked(IPAddress address)
    {
        address = Normalize(address);
        return address.AddressFamily switch
        {
            AddressFamily.InterNetwork => _first4.Length > 0 && Contains(_first4, _last4, ToUInt32(address)),
            AddressFamily.InterNetworkV6 => _first6.Length > 0 && Contains(_first6, _last6, ToUInt128(address)),
            _ => false,
        };
    }

    /// <summary><c>::ffff:1.2.3.4</c> is 1.2.3.4 written as IPv6: without this, a block would be easy to miss.</summary>
    internal static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    internal static uint ToUInt32(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[4];
        address.TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt32BigEndian(bytes);
    }

    internal static UInt128 ToUInt128(IPAddress address)
    {
        Span<byte> bytes = stackalloc byte[16];
        address.TryWriteBytes(bytes, out _);
        return BinaryPrimitives.ReadUInt128BigEndian(bytes);
    }

    private static bool Contains<T>(T[] first, T[] last, T value) where T : IComparable<T>
    {
        int index = Array.BinarySearch(first, value);
        if (index >= 0)
        {
            return true;
        }

        index = ~index - 1;
        return index >= 0 && value.CompareTo(last[index]) <= 0;
    }

    private static (T[] First, T[] Last) Merge<T>(List<(T First, T Last)> ranges, T max, Func<T, T> next)
        where T : struct, IComparable<T>
    {
        ranges.Sort(static (a, b) => a.First.CompareTo(b.First));
        var first = new List<T>(ranges.Count);
        var last = new List<T>(ranges.Count);
        foreach ((T start, T end) in ranges)
        {
            if (end.CompareTo(start) < 0)
            {
                throw new ArgumentException("A range must not end before it starts.", nameof(ranges));
            }

            // next(max) would wrap around to zero.
            if (last.Count > 0 && (last[^1].CompareTo(max) == 0 || start.CompareTo(next(last[^1])) <= 0))
            {
                if (end.CompareTo(last[^1]) > 0)
                {
                    last[^1] = end;
                }
            }
            else
            {
                first.Add(start);
                last.Add(end);
            }
        }

        return (first.ToArray(), last.ToArray());
    }
}
