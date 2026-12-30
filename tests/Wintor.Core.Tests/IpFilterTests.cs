using System.Net;
using Wintor.Core;

namespace Wintor.Core.Tests;

public class IpFilterTests
{
    private static bool Blocks(string list, string address) => IpFilterParser.Parse(list).Filter.IsBlocked(IPAddress.Parse(address));

    [Theory]
    // eMule .dat, with leading zeros that are not octal
    [InlineData("001.002.003.000 - 001.002.003.255 , 000 , Some org", "1.2.3.77", true)]
    [InlineData("010.000.000.000 - 010.000.000.255 , 000 , ten", "10.0.0.1", true)]
    [InlineData("010.000.000.000 - 010.000.000.255 , 000 , ten", "8.0.0.1", false)]
    [InlineData("1.2.3.0 - 1.2.3.255 , 127 , last blocked level", "1.2.3.4", true)]
    [InlineData("1.2.3.0 - 1.2.3.255 , 128 , first allowed level", "1.2.3.4", false)]
    [InlineData("1.2.3.0 - 1.2.3.255 , 100", "1.2.3.4", true)]
    // PeerGuardian .p2p, with names that look like something else
    [InlineData("Some org:1.2.3.0-1.2.3.255", "1.2.3.255", true)]
    [InlineData("Org 9.9.9.9 Ltd:1.2.3.0-1.2.3.255", "1.2.3.4", true)]
    [InlineData("Org 9.9.9.9 Ltd:1.2.3.0-1.2.3.255", "9.9.9.9", false)]
    [InlineData("http://a-b.example:80, x:1.2.3.0-1.2.3.255", "1.2.3.4", true)]
    [InlineData("v6:2001:db8::1-2001:db8::ff", "2001:db8::80", true)]
    [InlineData("v6:2001:db8::1-2001:db8::ff", "2001:db8::100", false)]
    // CIDR and single addresses
    [InlineData("1.2.3.0/24", "1.2.3.255", true)]
    [InlineData("1.2.3.0/24", "1.2.4.0", false)]
    [InlineData("1.2.3.77/24", "1.2.3.0", true)]
    [InlineData("1.2.3.4", "1.2.3.4", true)]
    [InlineData("1.2.3.4/32", "1.2.3.5", false)]
    [InlineData("0.0.0.0/0", "255.255.255.255", true)]
    [InlineData("0.0.0.0/0", "2001:db8::1", false)]
    [InlineData("1.10.16.0/20 ; SBL256894", "1.10.31.255", true)]
    [InlineData("2001:db8::/33", "2001:db8:7fff::1", true)]
    [InlineData("2001:db8::/33", "2001:db8:8000::", false)]
    [InlineData("::/0", "2001:db8::1", true)]
    // Ranges across the sign bit, and IPv6 that starts with the bytes of a blocked IPv4: MonoTorrent's BanList fails both
    [InlineData("x:127.0.0.0-128.255.255.255", "128.1.1.1", true)]
    [InlineData("32.1.13.184", "2001:db8::1", false)]
    // IPv4 written as IPv6, on either side
    [InlineData("1.2.3.0/24", "::ffff:1.2.3.4", true)]
    [InlineData("::ffff:1.2.3.0/120", "1.2.3.4", true)]
    [InlineData("::ffff:1.2.3.0/120", "1.2.4.4", false)]
    public void Formats(string list, string address, bool blocked)
    {
        Assert.Equal(blocked, Blocks(list, address));
        Assert.Equal(0, IpFilterParser.Parse(list).Skipped);
    }

    [Theory]
    [InlineData("nonsense")]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.256")]
    [InlineData("1.2.3.0/33")]
    [InlineData("1.2.3.0/-1")]
    [InlineData("2001:db8::/129")]
    [InlineData("::ffff:0:0/90")]
    [InlineData("1.2.3.9-1.2.3.1")]
    [InlineData("1.2.3.4-2001:db8::1")]
    [InlineData("1.2.3.0 - 1.2.3.255 , high , x")]
    public void BadLines_AreCountedAndDoNotStopTheRest(string line)
    {
        IpFilterResult result = IpFilterParser.Parse($"# comment\n\n{line}\r\n5.5.5.5\n");

        Assert.Equal((1, 1), (result.Loaded, result.Skipped));
        Assert.True(result.Filter.IsBlocked(IPAddress.Parse("5.5.5.5")));
        Assert.False(result.Filter.IsBlocked(IPAddress.Parse("1.2.3.4")));
    }

    [Fact]
    public void Ranges_MergeWhenTheyOverlapOrTouch()
    {
        IpFilter filter = IpFilterParser.Parse("""
            1.0.0.0-1.0.0.10
            1.0.0.5-1.0.0.7
            1.0.0.11-1.0.0.20
            1.0.0.22
            255.255.255.0-255.255.255.255
            255.255.255.255
            ffff::-ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff
            ffff::1
            """).Filter;

        Assert.Equal(4, filter.RangeCount);
        Assert.True(filter.IsBlocked(IPAddress.Parse("1.0.0.20")));
        Assert.False(filter.IsBlocked(IPAddress.Parse("1.0.0.21")));
        Assert.False(filter.IsBlocked(IPAddress.Parse("0.255.255.255")));
    }

    [Fact]
    public void ManyRanges_AgreeWithAPlainSearch()
    {
        var random = new Random(1);
        List<(uint First, uint Last)> ranges = Enumerable.Range(0, 2000)
            .Select(_ => (uint)random.NextInt64(1L << 32))
            .Select(first => (first, (uint)Math.Min(uint.MaxValue, first + (long)random.Next(1 << 20))))
            .ToList();
        var filter = new IpFilter(ranges.Select(r => new IpRange(ToAddress(r.First), ToAddress(r.Last))));

        for (int i = 0; i < 5000; i++)
        {
            uint value = i % 2 == 0 ? (uint)random.NextInt64(1L << 32) : ranges[random.Next(ranges.Count)].Last + (uint)random.Next(2);
            Assert.Equal(ranges.Any(r => value >= r.First && value <= r.Last), filter.IsBlocked(ToAddress(value)));
        }
    }

    [Fact]
    public void EmptyFilter_BlocksNothing()
    {
        Assert.False(IpFilter.Empty.IsBlocked(IPAddress.Any));
        Assert.False(IpFilter.Empty.IsBlocked(IPAddress.IPv6Any));
    }

    private static IPAddress ToAddress(uint value) => new([(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value]);
}
