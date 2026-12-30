using System.Net;
using System.Security.Cryptography;
using System.Text;
using Wintor.Core;
using Wintor.Core.Feeds;

namespace Wintor.App.Services;

/// <summary>
/// Feeds for "wintor --demo": open content, made up on the spot. The "client" answers from here and has no way to the
/// network; "Download" marks an item as added without adding anything.
/// </summary>
public sealed class DemoFeeds : HttpMessageHandler, INetworkHttp, IFeedTarget
{
    private const string Site = "https://feeds.example.org/";

    private static readonly (string File, string Title, (string Title, double GiB, double DaysAgo)[] Items)[] All =
    [
        ("linux.xml", "Linux releases",
        [
            ("Ubuntu 26.10 Desktop (64-bit)", 6.1, 0.2),
            ("Debian 13.3.0 amd64 netinst", 0.7, 0.9),
            ("Fedora Workstation 43 Live x86_64", 2.4, 2),
            ("Ubuntu 26.04.1 LTS Desktop (64-bit)", 5.9, 5),
            ("Arch Linux 2026.12.01 x86_64", 1.3, 9),
            ("Ubuntu 26.04.1 LTS Server (64-bit)", 2.8, 12),
            ("Linux Mint 22.3 Cinnamon (64-bit)", 2.9, 16),
            ("openSUSE Leap 16.0 DVD x86_64", 4.2, 27),
        ]),
        ("movies.xml", "Open movies",
        [
            ("Wing It! (2023) 4K", 1.1, 1),
            ("Charge (2022) 4K", 1.6, 3),
            ("Sprite Fright (2021) 1080p", 0.9, 8),
            ("Spring (2019) 4K", 2.2, 15),
            ("Cosmos Laundromat (2015) 1080p", 1.6, 22),
            ("Tears of Steel (2012) 4K", 6.2, 30),
            ("Sintel (2010) 4K", 6.0, 41),
            ("Big Buck Bunny (2008) 1080p", 0.9, 55),
        ]),
        ("data.xml", "Open data",
        [
            ("English Wikipedia articles, December 2026", 24.6, 6),
            ("OpenStreetMap planet, 21 December 2026", 84.3, 8),
            ("Project Gutenberg catalog, December 2026", 0.4, 13),
        ]),
    ];

    private readonly HttpClient _client;
    private readonly HashSet<string> _asked = [];

    public DemoFeeds() => _client = new HttpClient(this, disposeHandler: false);

    public event Action? Restored
    {
        add { }
        remove { }
    }

    public HttpClient? GetClient() => _client;

    public Task<string> AddAsync(FeedTorrent torrent, CancellationToken cancellationToken) => Task.FromResult(IdOf(torrent.Title));

    public bool HasTorrent(string torrentId) => true;

    /// <summary>Three feeds, a rule, and some items downloaded already.</summary>
    public static async Task PrepareAsync(FeedService feeds, CancellationToken cancellationToken)
    {
        var added = new List<FeedSubscription>();
        foreach ((string file, _, _) in All)
        {
            var address = new Uri(Site + file);
            added.Add(feeds.Subscribe(address, content: await feeds.FetchAsync(address, cancellationToken)));
        }

        var rule = new FeedRule { FeedIds = [added[0].Id], Contains = "ubuntu lts", Excludes = "server", Label = "Linux" };
        feeds.SaveRule(rule);
        await feeds.DownloadMatchesAsync(rule.Id, cancellationToken);
        await feeds.DownloadAsync(added[0].Id, feeds.GetItems(added[0].Id)[4].Item, cancellationToken: cancellationToken);
        await feeds.DownloadAsync(added[1].Id, feeds.GetItems(added[1].Id)[6].Item, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Besides the feeds: "moved.xml" is a feed when it is added and gone on every later check, "page.html" is no feed,
    /// and anything else is not found.
    /// </summary>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string name = request.RequestUri!.AbsolutePath.TrimStart('/');
        string? content = name switch
        {
            "page.html" => "<!doctype html><html><head><title>Releases</title></head><body>Releases</body></html>",
            "moved.xml" => IsFirst(name) ? Rss("Moved feed", [("Big Buck Bunny (2008) 1080p", 0.9, 55)]) : null,
            _ => All.Where(f => f.File == name).Select(f => Rss(f.Title, f.Items)).FirstOrDefault(),
        };
        return Task.FromResult(new HttpResponseMessage(content is null ? HttpStatusCode.NotFound : HttpStatusCode.OK)
        {
            Content = new StringContent(content ?? "", Encoding.UTF8, "application/rss+xml"),
        });
    }

    private bool IsFirst(string name)
    {
        lock (_asked)
        {
            return _asked.Add(name);
        }
    }

    private static string Rss(string title, (string Title, double GiB, double DaysAgo)[] items)
    {
        var rss = new StringBuilder($"<?xml version=\"1.0\"?><rss version=\"2.0\"><channel><title>{title}</title>");
        foreach ((string name, double size, double days) in items)
        {
            rss.Append($"<item><title>{WebUtility.HtmlEncode(name)}</title><guid>{IdOf(name)}</guid>")
                .Append($"<link>https://example.org/{IdOf(name)[..8]}</link>")
                .Append($"<pubDate>{DateTimeOffset.UtcNow.AddDays(-days):R}</pubDate>")
                .Append($"<enclosure url=\"magnet:?xt=urn:btih:{IdOf(name)}\" type=\"application/x-bittorrent\" length=\"{(long)(size * 1024 * 1024 * 1024)}\"/></item>");
        }

        return rss.Append("</channel></rss>").ToString();
    }

    private static string IdOf(string name) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(name)));
}
