using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Wintor.Core.Feeds;

/// <summary>
/// Reads RSS 2.0 (and 1.0) and Atom as sites really write them, with the torrent extensions in use: "torrent:"
/// (ezRSS), Torznab attributes, and size and info hash elements of other namespaces. The XML is foreign: no DTD, no
/// external entities, and a limited size and number of items.
/// </summary>
public static partial class FeedParser
{
    public const int MaxItems = 1000;

    private const int MaxTitle = 500;
    private const int MaxDescription = 500;
    private const int MaxLink = 16 * 1024;

    // Query parameters that hold the reader's key. They change when the user renews the key, the item does not.
    private static readonly HashSet<string> KeyParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "passkey", "torrent_pass", "authkey", "apikey", "api_key", "jackett_apikey", "rsskey", "rss_key", "token",
    };

    /// <param name="data">The document as downloaded.</param>
    /// <param name="address">Where it came from: links in it may be relative.</param>
    /// <param name="charset">The one from the Content-Type header, if any.</param>
    /// <exception cref="FeedException">It is not a feed.</exception>
    public static FeedContent Parse(ReadOnlySpan<byte> data, Uri address, string? charset = null)
    {
        string text = Decode(data, charset);
        if (!TryLoad(text, out XDocument? document) && !TryLoad(Repair(text), out document))
        {
            throw new FeedException(FeedFailure.NotAFeed, address);
        }

        XElement root = document.Root!;
        XElement? head;
        IEnumerable<XElement> entries;
        switch (root.Name.LocalName.ToLowerInvariant())
        {
            case "rss":
                head = root.Elements().FirstOrDefault(e => e.Name.LocalName == "channel");
                entries = head?.Elements().Where(e => e.Name.LocalName == "item") ?? [];
                break;
            case "rdf":
                head = root.Elements().FirstOrDefault(e => e.Name.LocalName == "channel");
                entries = root.Elements().Where(e => e.Name.LocalName == "item");
                break;
            case "feed":
                head = root;
                entries = root.Elements().Where(e => e.Name.LocalName == "entry");
                break;
            default:
                head = null;
                entries = [];
                break;
        }

        if (head is null)
        {
            throw new FeedException(FeedFailure.NotAFeed, address);
        }

        var drafts = entries.Take(MaxItems).Select(e => Draft.Read(e, address)).OfType<Draft>().ToList();
        string title = FeedText.ToPlain(Child(head, "title"), MaxTitle);
        return new FeedContent
        {
            Title = title.Length > 0 ? title : null,
            Items = Identify(drafts),
            TimeToLive = int.TryParse(Child(head, "ttl"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int minutes) && minutes > 0
                ? TimeSpan.FromMinutes(minutes)
                : null,
        };
    }

    // Some feeds give every item the same id or link (the site's address). Such a key would make them all one item.
    private static List<FeedItem> Identify(List<Draft> drafts)
    {
        HashSet<string> useless = drafts
            .SelectMany(d => d.Keys().Select(key => (key, d.Content)))
            .Distinct()
            .GroupBy(pair => pair.key, pair => pair.Content)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToHashSet();

        var items = new List<FeedItem>(drafts.Count);
        var known = new HashSet<string>();
        foreach (Draft draft in drafts)
        {
            List<string> keys = draft.Keys().Where(key => !useless.Contains(key)).ToList();
            if (keys.Count == 0)
            {
                keys.Add("t:" + draft.Item.Title + "|" + draft.Item.Published?.ToUnixTimeSeconds());
            }

            keys = keys.ConvertAll(Hash);
            if (!keys.Any(known.Contains))
            {
                items.Add(draft.Item with { Keys = keys });
            }

            known.UnionWith(keys);
        }

        return items;
    }

    private static string Hash(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)), 0, 12);

    /// <summary>A link without the site and the reader's key: sites move to other domains and keys get renewed.</summary>
    private static string Stable(Uri link)
    {
        string[] all = link.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries);
        string[] kept = all.Where(p => !KeyParameters.Contains(p.Split('=')[0])).ToArray();

        // Nothing else in the query: the "key" may well be what tells the items apart.
        return link.AbsolutePath + "?" + string.Join('&', kept.Length > 0 ? kept : all);
    }

    // ---- Text and XML ----

    private static bool TryLoad(string text, [NotNullWhen(true)] out XDocument? document)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            CheckCharacters = false, // "&#x1F;" in one title must not cost the whole feed
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), settings);
            document = XDocument.Load(reader);
            return document.Root is not null;
        }
        catch (XmlException)
        {
            document = null;
            return false;
        }
    }

    /// <summary>
    /// The declared encoding if the bytes fit it, else the next guess. The declaration goes before the header: feeds
    /// are often served with the web server's default charset.
    /// </summary>
    private static string Decode(ReadOnlySpan<byte> data, string? charset)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]) || data.StartsWith("<\0"u8))
        {
            return Clean(Encoding.Unicode.GetString(data));
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]) || data.StartsWith("\0<"u8))
        {
            return Clean(Encoding.BigEndianUnicode.GetString(data));
        }

        string? declared = null;
        if (!data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            Match match = Declaration().Match(Encoding.Latin1.GetString(data[..Math.Min(data.Length, 256)]));
            declared = match.Success ? match.Groups[1].Value : null;
        }

        foreach (string? name in new[] { declared, charset?.Trim(' ', '"', '\''), "utf-8" })
        {
            try
            {
                if (GetEncoding(name) is { } encoding)
                {
                    return Clean(encoding.GetString(data));
                }
            }
            catch (DecoderFallbackException)
            {
            }
        }

        return Clean(Encoding.UTF8.GetString(data));
    }

    private static Encoding? GetEncoding(string? name)
    {
        // UTF-16 has been ruled out by the first bytes; a document that still claims it was re-encoded on the way.
        if (string.IsNullOrEmpty(name) || name.StartsWith("utf-16", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            // windows-1251 and the like are not known to Encoding itself, and registering them is a process-wide change.
            return CodePagesEncodingProvider.Instance.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)
                ?? Encoding.GetEncoding(name, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Drops characters XML does not allow, and anything before the first tag.</summary>
    private static string Clean(string text)
    {
        int start = Math.Max(text.IndexOf('<', StringComparison.Ordinal), 0);
        var clean = new StringBuilder(text.Length - start);
        for (int i = start; i < text.Length; i++)
        {
            char c = text[i];
            if (XmlConvert.IsXmlChar(c))
            {
                clean.Append(c);
            }
            else if (i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], c))
            {
                clean.Append(c).Append(text[++i]);
            }
        }

        return clean.ToString();
    }

    /// <summary>Fixes the usual mistake, HTML entities and a bare "&amp;" outside CDATA.</summary>
    private static string Repair(string text)
    {
        const string Open = "<![CDATA[", Close = "]]>";
        var fixedText = new StringBuilder(text.Length + 256);
        int position = 0;
        while (position < text.Length)
        {
            int open = text.IndexOf(Open, position, StringComparison.Ordinal);
            int end = open < 0 ? text.Length : open;
            fixedText.Append(Ampersand().Replace(text[position..end], match =>
            {
                string decoded = WebUtility.HtmlDecode(match.Value);
                return decoded == match.Value ? "&amp;" + match.Value[1..] : decoded;
            }));
            if (open < 0)
            {
                break;
            }

            int close = text.IndexOf(Close, open, StringComparison.Ordinal);
            position = close < 0 ? text.Length : close + Close.Length;
            fixedText.Append(text, open, position - open);
        }

        return fixedText.ToString();
    }

    /// <summary>
    /// The text of an element of the feed's own namespace: "title", not "media:title".
    /// </summary>
    private static string? Child(XElement parent, string name) => parent.Element(parent.Name.Namespace + name)?.Value;

    [GeneratedRegex("""^[^<]{0,8}<\?xml[^>]{0,200}?encoding\s*=\s*["']([A-Za-z0-9._:-]{1,40})["']""")]
    private static partial Regex Declaration();

    [GeneratedRegex("&(?!(?:amp|lt|gt|quot|apos|#[0-9]{1,7}|#x[0-9A-Fa-f]{1,6});)(?:[A-Za-z][A-Za-z0-9]{1,31};)?")]
    private static partial Regex Ampersand();

    [GeneratedRegex("""magnet:\?[^\s"'<>]+""", RegexOptions.IgnoreCase)]
    private static partial Regex Magnet();

    // ---- Items ----

    private sealed record Link(string Address, string Type, long? Length, bool IsEnclosure);

    private sealed class Draft
    {
        private string? _id;

        public required FeedItem Item { get; init; }

        /// <summary>What the item downloads, to tell whether two items with the same id are really one.</summary>
        public string Content => Item.InfoHash ?? Item.TorrentLink?.AbsoluteUri ?? Item.MagnetLink ?? Item.Title;

        public IEnumerable<string> Keys()
        {
            if (!string.IsNullOrWhiteSpace(_id))
            {
                yield return "g:" + (Uri.TryCreate(_id, UriKind.Absolute, out Uri? link) && FeedAddress.IsWeb(link) ? Stable(link) : _id.Trim());
            }

            if (Item.InfoHash is not null)
            {
                yield return "h:" + Item.InfoHash;
            }

            if (Item.TorrentLink is not null)
            {
                yield return "l:" + Stable(Item.TorrentLink);
            }
        }

        public static Draft? Read(XElement entry, Uri address)
        {
            Uri baseAddress = GetBase(entry, address);
            string? id = Child(entry, "guid") ?? Child(entry, "id");
            string? rawDescription = Child(entry, "description") ?? Child(entry, "summary") ?? Child(entry, "content");
            List<Link> links = ReadLinks(entry);
            Dictionary<string, string> extra = ReadExtensions(entry);

            string? magnet = links.Select(l => l.Address)
                .Append(extra.GetValueOrDefault("magneturi"))
                .Append(extra.GetValueOrDefault("magneturl"))
                .Append(id)
                .Select(l => l?.Trim())
                .FirstOrDefault(l => l?.Length <= MaxLink && TorrentInput.IsMagnetLink(l));
            if (magnet is null && rawDescription is not null)
            {
                Match match = Magnet().Match(rawDescription);
                string found = match.Success ? WebUtility.HtmlDecode(match.Value) : "";
                magnet = found.Length <= MaxLink && TorrentInput.IsMagnetLink(found) ? found : null;
            }

            string? infoHash = InfoHash.Normalize(extra.GetValueOrDefault("infohash")) ?? InfoHash.FromMagnet(magnet);
            Uri? torrent = PickTorrent(links, id, baseAddress, out Link? source);
            Uri? page = links.Where(l => !l.IsEnclosure).Select(l => Resolve(l.Address, baseAddress))
                .FirstOrDefault(l => l is not null && l != torrent);

            string title = FeedText.ToPlain(Child(entry, "title"), MaxTitle);
            string description = FeedText.ToPlain(rawDescription, MaxDescription);
            if (title.Length == 0)
            {
                title = FeedText.ToPlain(InfoHash.NameFromMagnet(magnet), MaxTitle);
            }

            if (title.Length == 0 && torrent is not null && TorrentInput.IsTorrentFile(torrent.AbsolutePath))
            {
                title = FeedText.ToPlain(Uri.UnescapeDataString(torrent.Segments[^1])[..^".torrent".Length], MaxTitle);
            }

            if (title.Length == 0)
            {
                title = FeedText.ToPlain(description, 80);
            }

            // Better than guessing: the hash alone is enough to find the torrent.
            if (torrent is null && magnet is null && infoHash is not null)
            {
                magnet = $"magnet:?xt=urn:{(infoHash.Length == 40 ? "btih:" : "btmh:1220")}{infoHash}&dn={Uri.EscapeDataString(title)}";
            }

            bool guessed = false;
            if (torrent is null && magnet is null)
            {
                torrent = page;
                guessed = torrent is not null;
            }

            if (title.Length == 0 && torrent is null && magnet is null)
            {
                return null;
            }

            return new Draft
            {
                _id = id,
                Item = new FeedItem
                {
                    Title = title,
                    Keys = [],
                    Description = description.Length > 0 ? description : null,
                    Page = page,
                    TorrentLink = torrent,
                    IsLinkGuessed = guessed,
                    MagnetLink = magnet,
                    InfoHash = infoHash,
                    Size = ReadSize(extra, source, links),
                    Published = FeedDate.Parse(Child(entry, "pubDate") ?? Child(entry, "published") ?? Child(entry, "updated")
                        ?? entry.Elements().FirstOrDefault(e => e.Name.LocalName == "date")?.Value),
                },
            };
        }

        private static List<Link> ReadLinks(XElement entry)
        {
            var links = new List<Link>();
            foreach (XElement element in entry.Elements())
            {
                bool own = element.Name.Namespace == entry.Name.Namespace;
                string? target = null;
                bool enclosure = false;
                switch (element.Name.LocalName)
                {
                    case "enclosure" when own:
                        (target, enclosure) = (element.Attribute("url")?.Value, true);
                        break;
                    case "link" when own && element.Attribute("href") is { } href: // Atom
                        string relation = element.Attribute("rel")?.Value ?? "alternate";
                        (target, enclosure) = (href.Value, relation == "enclosure");
                        if (!enclosure && relation != "alternate")
                        {
                            continue; // "self", "edit", "replies"…
                        }

                        break;
                    case "link" when own:
                        target = element.Value;
                        break;
                }

                if (!string.IsNullOrWhiteSpace(target))
                {
                    links.Add(new Link(target.Trim(), element.Attribute("type")?.Value.Trim().ToLowerInvariant() ?? "",
                        FeedText.ParseSize(element.Attribute("length")?.Value), enclosure));
                }
            }

            return links;
        }

        /// <summary>
        /// Elements of the torrent extensions by lower-case name, wherever they are nested, and Torznab's
        /// name/value attributes. The names are distinctive, so the namespace, which sites get wrong, is not checked.
        /// </summary>
        private static Dictionary<string, string> ReadExtensions(XElement entry)
        {
            var values = new Dictionary<string, string>();
            foreach (XElement element in entry.Descendants())
            {
                string name = element.Name.LocalName.ToLowerInvariant();
                string? value = element.HasElements ? null : element.Value;
                if (name == "attr")
                {
                    name = element.Attribute("name")?.Value.ToLowerInvariant() ?? "";
                    value = element.Attribute("value")?.Value;
                }

                if (name is "infohash" or "contentlength" or "size" or "magneturi" or "magneturl" && !string.IsNullOrWhiteSpace(value))
                {
                    values.TryAdd(name, value.Trim());
                }
            }

            return values;
        }

        /// <summary>The link that is a .torrent file for sure, or null.</summary>
        private static Uri? PickTorrent(List<Link> links, string? id, Uri baseAddress, out Link? source)
        {
            foreach (Link link in links.OrderByDescending(l => l.Type == "application/x-bittorrent").ThenByDescending(l => l.IsEnclosure))
            {
                if (Resolve(link.Address, baseAddress) is not { } resolved)
                {
                    continue;
                }

                // An enclosure of no particular type is what the feed offers to download; a picture is not.
                bool plainEnclosure = link.IsEnclosure && link.Type is "" or "application/octet-stream";
                if (link.Type == "application/x-bittorrent" || plainEnclosure || TorrentInput.IsTorrentFile(resolved.AbsolutePath))
                {
                    source = link;
                    return resolved;
                }
            }

            source = null;
            return Uri.TryCreate(id, UriKind.Absolute, out Uri? byId) && FeedAddress.IsWeb(byId) && TorrentInput.IsTorrentFile(byId.AbsolutePath)
                ? byId
                : null;
        }

        private static long? ReadSize(Dictionary<string, string> extra, Link? source, List<Link> links)
        {
            long? told = FeedText.ParseSize(extra.GetValueOrDefault("contentlength")) ?? FeedText.ParseSize(extra.GetValueOrDefault("size"));
            if (told is not null)
            {
                return told;
            }

            // The length of an enclosure should be the size of the .torrent file, but most sites put the content's
            // there. What is too big for a .torrent file can only be the content.
            Link? enclosure = source ?? links.FirstOrDefault(l => l.IsEnclosure && TorrentInput.IsMagnetLink(l.Address));
            return enclosure?.Length is { } length && (length > FeedDownloader.MaxTorrentBytes || TorrentInput.IsMagnetLink(enclosure.Address))
                ? length
                : null;
        }

        private static Uri? Resolve(string? link, Uri baseAddress) =>
            link is { Length: > 0 and <= MaxLink } && Uri.TryCreate(baseAddress, link, out Uri? resolved) && FeedAddress.IsWeb(resolved)
                ? resolved
                : null;

        private static Uri GetBase(XElement entry, Uri address)
        {
            Uri result = address;
            foreach (XElement element in entry.AncestorsAndSelf().Reverse())
            {
                result = Resolve(element.Attribute(XNamespace.Xml + "base")?.Value, result) ?? result;
            }

            return result;
        }
    }
}
