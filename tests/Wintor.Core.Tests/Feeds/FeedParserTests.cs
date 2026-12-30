using System.Text;
using Wintor.Core.Feeds;

namespace Wintor.Core.Tests.Feeds;

public class FeedParserTests
{
    private static readonly Uri Address = new("https://feeds.example.org/open/rss.xml?passkey=SECRET");

    private const string Hash = "DD8255ECDC7CA55FB0BBF81323D87062DB1F6D1C";

    private static FeedContent Parse(string xml) => FeedParser.Parse(Encoding.UTF8.GetBytes(xml), Address);

    private static FeedItem ParseItem(string inner, string attributes = "") =>
        Assert.Single(Parse($"<rss version=\"2.0\" {attributes}><channel><title>t</title><item>{inner}</item></channel></rss>").Items);

    [Fact]
    public void Rss_ReadsTheUsualFields()
    {
        FeedContent feed = Parse("""
            <?xml version="1.0"?>
            <rss version="2.0" xmlns:atom="http://www.w3.org/2005/Atom"><channel>
              <atom:link href="https://feeds.example.org/self" rel="self"/>
              <title>Open &amp; free movies</title><ttl>60</ttl>
              <item>
                <title>Big Buck Bunny 1080p</title><guid isPermaLink="false">42</guid>
                <link>https://example.org/bunny</link>
                <description>&lt;p&gt;A &lt;b&gt;rabbit&lt;/b&gt; &amp;amp; friends&lt;/p&gt;</description>
                <pubDate>Tue, 29 Dec 2026 10:15:00 +0300</pubDate>
                <enclosure url="https://example.org/dl/bunny.torrent" length="725106140" type="application/x-bittorrent"/>
              </item>
            </channel></rss>
            """);

        Assert.Equal("Open & free movies", feed.Title);
        Assert.Equal(TimeSpan.FromHours(1), feed.TimeToLive);
        FeedItem item = Assert.Single(feed.Items);
        Assert.Equal("Big Buck Bunny 1080p", item.Title);
        Assert.Equal("A rabbit & friends", item.Description);
        Assert.Equal("https://example.org/bunny", item.Page?.AbsoluteUri);
        Assert.Equal("https://example.org/dl/bunny.torrent", item.TorrentLink?.AbsoluteUri);
        Assert.False(item.IsLinkGuessed);
        Assert.Equal(725106140, item.Size);
        Assert.Equal(new DateTimeOffset(2026, 12, 29, 7, 15, 0, TimeSpan.Zero), item.Published);
    }

    [Fact]
    public void Atom_ReadsLinksByRelation()
    {
        FeedItem item = Assert.Single(Parse("""
            <feed xmlns="http://www.w3.org/2005/Atom" xml:base="https://media.example.org/files/">
              <title>Releases</title>
              <entry>
                <title type="html">Sintel &amp;amp; extras</title><id>urn:uuid:1</id><updated>2026-12-30T08:00:00Z</updated>
                <link rel="self" href="https://example.org/api/1"/>
                <link href="https://example.org/sintel"/>
                <link rel="enclosure" type="application/x-bittorrent" href="sintel.torrent"/>
              </entry>
            </feed>
            """).Items);

        Assert.Equal("Sintel & extras", item.Title);
        Assert.Equal("https://media.example.org/files/sintel.torrent", item.TorrentLink?.AbsoluteUri);
        Assert.Equal("https://example.org/sintel", item.Page?.AbsoluteUri);
        Assert.Equal(new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero), item.Published);
    }

    [Theory]
    [InlineData("<torrent:infoHash>dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c</torrent:infoHash><torrent:contentLength>1000000</torrent:contentLength>")]
    [InlineData("<torrent xmlns=\"http://xmlns.ezrss.it/0.1/\"><infoHash>DD8255ECDC7CA55FB0BBF81323D87062DB1F6D1C</infoHash><contentLength>1000000</contentLength></torrent>")]
    [InlineData("<torrent:attr name=\"infohash\" value=\"DD8255ECDC7CA55FB0BBF81323D87062DB1F6D1C\"/><torrent:attr name=\"size\" value=\"1000000\"/>")]
    public void TorrentExtensions_GiveHashAndSize_AndAMagnetWhenThereIsNoLink(string extension)
    {
        FeedItem item = ParseItem("<title>Sintel</title>" + extension, "xmlns:torrent=\"http://xmlns.ezrss.it/0.1/\"");
        Assert.Equal(Hash, item.InfoHash);
        Assert.Equal(1000000, item.Size);
        Assert.Equal($"magnet:?xt=urn:btih:{Hash}&dn=Sintel", item.MagnetLink);
        Assert.True(item.CanDownload);
    }

    [Fact]
    public void Magnet_IsFoundInEveryUsualPlace()
    {
        string magnet = $"magnet:?xt=urn:btih:{Hash}&amp;dn=Sintel";
        string[] places =
        [
            $"<link>{magnet}</link>",
            $"<guid>{magnet}</guid>",
            $"<enclosure url=\"{magnet}\" type=\"application/x-bittorrent\"/>",
            $"<t:magnetURI><![CDATA[magnet:?xt=urn:btih:{Hash}&dn=Sintel]]></t:magnetURI>",
            $"<description><![CDATA[<a href=\"{magnet}\">Magnet</a>]]></description>",
        ];
        foreach (string place in places)
        {
            FeedItem item = ParseItem(place, "xmlns:t=\"http://xmlns.ezrss.it/0.1/\"");
            Assert.Equal($"magnet:?xt=urn:btih:{Hash}&dn=Sintel", item.MagnetLink);
            Assert.Equal(Hash, item.InfoHash);
            Assert.Null(item.TorrentLink);
        }

        Assert.Equal("Sintel", ParseItem(places[0]).Title);
    }

    [Fact]
    public void RelativeLinks_AreResolvedAgainstTheFeed()
    {
        Assert.Equal("https://feeds.example.org/dl/1.torrent", ParseItem("<title>a</title><link>/dl/1.torrent</link>").TorrentLink?.AbsoluteUri);
        Assert.Equal("https://feeds.example.org/open/1.torrent", ParseItem("<title>a</title><link>1.torrent</link>").TorrentLink?.AbsoluteUri);
    }

    [Fact]
    public void OtherLinks_AreAGuess_AndPicturesAreNotTorrents()
    {
        FeedItem item = ParseItem("<title>a</title><link>https://example.org/get?id=1</link><enclosure url=\"https://example.org/a.jpg\" type=\"image/jpeg\"/>");
        Assert.Equal("https://example.org/get?id=1", item.TorrentLink?.AbsoluteUri);
        Assert.True(item.IsLinkGuessed);

        Assert.False(ParseItem("<title>a</title><link>file:///C:/Windows/a.torrent</link>").CanDownload);
        Assert.False(ParseItem("<title>a</title><link>javascript:alert(1)</link>").CanDownload);
    }

    [Fact]
    public void EnclosureLength_ThatMayBeTheTorrentFileItself_IsNotTheSize() =>
        Assert.Null(ParseItem("<title>a</title><enclosure url=\"https://example.org/a.torrent\" length=\"20480\" type=\"application/x-bittorrent\"/>").Size);

    [Theory]
    [InlineData("Tue, 29 Dec 2026 10:15:00 GMT", "2026-12-29T10:15:00Z")]
    [InlineData("Mon, 29 Dec 2026 10:15:00 GMT", "2026-12-29T10:15:00Z")] // the wrong weekday
    [InlineData("29 Dec 26 10:15 EST", "2026-12-29T15:15:00Z")]
    [InlineData("Tue, 29 Dec 2026 10:15:00 -0500", "2026-12-29T15:15:00Z")]
    [InlineData("2026-12-29T10:15:00+03:00", "2026-12-29T07:15:00Z")]
    [InlineData("2026-12-29 10:15:00", "2026-12-29T10:15:00Z")]
    [InlineData("Thu, 01 Jan 1970 00:00:00 GMT", null)]
    [InlineData("yesterday", null)]
    [InlineData("", null)]
    public void Dates(string text, string? expected)
    {
        FeedItem item = ParseItem($"<title>a</title><pubDate>{text}</pubDate>");
        Assert.Equal(expected is null ? null : DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture), item.Published);
    }

    [Fact]
    public void Encodings_AreTakenFromTheDeclarationTheHeaderOrTheBytes()
    {
        const string Body = "<rss><channel><title>Кино</title></channel></rss>";
        Encoding cyrillic = CodePagesEncodingProvider.Instance.GetEncoding(1251)!;

        Assert.Equal("Кино", FeedParser.Parse(cyrillic.GetBytes("<?xml version=\"1.0\" encoding=\"windows-1251\"?>" + Body), Address).Title);
        Assert.Equal("Кино", FeedParser.Parse(cyrillic.GetBytes(Body), Address, "windows-1251").Title);
        Assert.Equal("Кино", FeedParser.Parse(Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + Body), Address, "ISO-8859-1").Title);
        Assert.Equal("Кино", FeedParser.Parse([.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(Body)], Address).Title);
        Assert.Equal("Кино", FeedParser.Parse([.. Encoding.Unicode.GetPreamble(), .. Encoding.Unicode.GetBytes(Body)], Address).Title);

        // Declared as UTF-8, but it is not: the header knows better.
        Assert.Equal("Кино", FeedParser.Parse(cyrillic.GetBytes("<?xml version=\"1.0\" encoding=\"utf-8\"?>" + Body), Address, "windows-1251").Title);
        Assert.Equal("Кино", FeedParser.Parse(Encoding.UTF8.GetBytes("<?xml version=\"1.0\" encoding=\"no-such\"?>" + Body), Address).Title);
    }

    [Fact]
    public void SmallMistakes_AreRepaired()
    {
        FeedItem item = Assert.Single(Parse("\r\n <?xml version=\"1.0\"?><rss><channel><item>"
            + "<title>Tom&nbsp;& Jerry\u0001 &#x1F;</title><link>https://example.org/a.torrent?a=1&b=2</link>"
            + "<description><![CDATA[x & y &nbsp; z]]></description></item></channel></rss>").Items);
        Assert.Equal("Tom & Jerry", item.Title);
        Assert.Equal("https://example.org/a.torrent?a=1&b=2", item.TorrentLink?.AbsoluteUri);
        Assert.Equal("x & y z", item.Description);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<html><body>Log in</body></html>")]
    [InlineData("<rss></rss>")]
    [InlineData("<rss><channel><item>")]
    public void NotAFeed_IsSaidSo_WithoutTheAddress(string text)
    {
        var error = Assert.Throws<FeedException>(() => Parse(text));
        Assert.Equal(FeedFailure.NotAFeed, error.Failure);
        Assert.DoesNotContain("SECRET", error.ToString());
        Assert.Contains("feeds.example.org", error.Message);
    }

    [Fact]
    public void Dtd_IsRefused_SoEntitiesCannotReadFilesOrGrow()
    {
        string file = Path.GetTempFileName();
        try
        {
            File.WriteAllText(file, "PRIVATE");
            Assert.Throws<FeedException>(() => Parse($"<!DOCTYPE rss [<!ENTITY x SYSTEM \"{new Uri(file)}\">]><rss><channel><title>&x;</title></channel></rss>"));
            Assert.Throws<FeedException>(() => Parse("<!DOCTYPE rss [<!ENTITY a \"aaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;\">]><rss><channel><title>&b;</title></channel></rss>"));
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void Items_AreLimited()
    {
        string items = string.Concat(Enumerable.Range(0, FeedParser.MaxItems + 50).Select(i => $"<item><title>{i}</title></item>"));
        Assert.Equal(FeedParser.MaxItems, Parse($"<rss><channel>{items}</channel></rss>").Items.Count);
    }

    [Fact]
    public void Keys_SurviveANewPasskeyAndANewDomain()
    {
        FeedItem before = ParseItem("<title>a</title><link>https://old.example.org/dl?id=7&amp;passkey=ONE</link>");
        FeedItem after = ParseItem("<title>a</title><link>https://new.example.org/dl?id=7&amp;passkey=TWO</link>");
        FeedItem other = ParseItem("<title>a</title><link>https://new.example.org/dl?id=8&amp;passkey=TWO</link>");
        Assert.Equal(before.Keys, after.Keys);
        Assert.NotEqual(after.Keys, other.Keys);
        Assert.DoesNotContain(before.Keys, k => k.Contains("ONE", StringComparison.Ordinal));
    }

    [Fact]
    public void Keys_IgnoreAnIdSharedByDifferentItems_AndMergeRealDuplicates()
    {
        FeedContent feed = Parse("<rss><channel>"
            + "<item><title>a</title><guid>https://example.org/</guid><link>https://example.org/a.torrent</link></item>"
            + "<item><title>b</title><guid>https://example.org/</guid><link>https://example.org/b.torrent</link></item>"
            + "<item><title>b</title><guid>https://example.org/</guid><link>https://example.org/b.torrent</link></item>"
            + "</channel></rss>");
        Assert.Equal(["a", "b"], feed.Items.Select(i => i.Title));
        Assert.Empty(feed.Items[0].Keys.Intersect(feed.Items[1].Keys));
    }

    [Fact]
    public void Item_WithoutAnyId_StillHasAKey()
    {
        Assert.Single(ParseItem("<title>News</title>").Keys);
    }

    [Fact]
    public void Text_DoesNotShowLinks()
    {
        FeedItem item = ParseItem("<title>a</title><link>https://example.org/a.torrent?passkey=SECRET</link>");
        Assert.DoesNotContain("SECRET", item.ToString());
        Assert.DoesNotContain("SECRET", new FeedContent { Items = [item] }.ToString());
        Assert.DoesNotContain("SECRET", new FeedSubscription { Address = Address }.ToString());
    }
}

public class FeedAddressTests
{
    [Theory]
    [InlineData("https://example.org/rss?k=1", "https://example.org/rss?k=1")]
    [InlineData("  example.org/rss ", "https://example.org/rss")]
    [InlineData("feed://example.org/rss", "https://example.org/rss")]
    [InlineData("feed:http://example.org/rss", "http://example.org/rss")]
    [InlineData("localhost:9117/rss", "https://localhost:9117/rss")]
    public void TryParse_TakesWhatPeoplePaste(string text, string expected)
    {
        Assert.True(FeedAddress.TryParse(text, out Uri? address));
        Assert.Equal(expected, address.AbsoluteUri);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("feed:")]
    [InlineData("file:///C:/feed.xml")]
    [InlineData("ftp://example.org/rss")]
    [InlineData("magnet:?xt=urn:btih:0000000000000000000000000000000000000000")]
    [InlineData("two words")]
    public void TryParse_RefusesTheRest(string? text) => Assert.False(FeedAddress.TryParse(text, out _));

    [Fact]
    public void Describe_ShowsTheSiteOnly() =>
        Assert.Equal("example.org:8080", FeedAddress.Describe(new Uri("https://user:pass@example.org:8080/key/SECRET?passkey=SECRET#SECRET")));

    [Theory]
    [InlineData("http://localhost/", true)]
    [InlineData("http://127.0.0.1/", true)]
    [InlineData("http://[::1]/", true)]
    [InlineData("http://[::ffff:192.168.1.1]/", true)]
    [InlineData("http://[fd00::1]/", true)]
    [InlineData("http://192.168.1.1/", true)]
    [InlineData("http://172.20.0.1/", true)]
    [InlineData("http://3232235777/", true)] // 192.168.1.1 as one number
    [InlineData("http://router/", true)]
    [InlineData("http://nas.local/", true)]
    [InlineData("http://172.32.0.1/", false)]
    [InlineData("https://example.org/", false)]
    [InlineData("http://[2001:db8::1]/", false)]
    public void IsLocal(string address, bool expected) => Assert.Equal(expected, FeedAddress.IsLocal(new Uri(address)));
}

public class InfoHashTests
{
    [Fact]
    public void Normalize_KnowsHexAndBase32()
    {
        const string Hex = "DD8255ECDC7CA55FB0BBF81323D87062DB1F6D1C";
        Assert.Equal(Hex, InfoHash.Normalize(Hex.ToLowerInvariant()));
        Assert.Equal(Hex, InfoHash.Normalize("3WBFL3G4PSSV7MF37AJSHWDQMLNR63I4"));
        Assert.Null(InfoHash.Normalize("DD82"));
        Assert.Null(InfoHash.Normalize(new string('Z', 40)));
        Assert.Null(InfoHash.Normalize(null));
    }

    [Fact]
    public void TorrentFile_IsRecognized()
    {
        byte[] file = Sample.Torrent("Sintel");
        Assert.True(InfoHash.TryFromTorrentFile(file, out string? hash));
        Assert.Equal(Sample.Hash("Sintel"), hash);
        Assert.Equal(hash, InfoHash.FromMagnet(Sample.Magnet("Sintel")));
    }

    [Fact]
    public void AnythingElse_IsNot()
    {
        byte[] file = Sample.Torrent("Sintel");
        for (int length = 0; length < file.Length; length++)
        {
            Assert.False(InfoHash.TryFromTorrentFile(file.AsSpan(0, length), out _));
        }

        Assert.False(InfoHash.TryFromTorrentFile("<html>Log in</html>"u8, out _));
        Assert.False(InfoHash.TryFromTorrentFile("d4:infodee"u8, out _));
        Assert.False(InfoHash.TryFromTorrentFile("d99999999999999999999:"u8, out _));
        Assert.False(InfoHash.TryFromTorrentFile(Encoding.ASCII.GetBytes("d1:a" + new string('l', 100_000)), out _));
    }
}
