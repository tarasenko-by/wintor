using System.Net;
using System.Security.Cryptography;
using System.Text;
using Wintor.Core.Feeds;

namespace Wintor.Core.Tests.Feeds;

/// <summary>A clock that moves only when told to, timers included.</summary>
internal sealed class ManualTime : TimeProvider
{
    private readonly Lock _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _now;
        }
    }

    public override long GetTimestamp() => GetUtcNow().Ticks;

    public void Advance(TimeSpan span)
    {
        List<ManualTimer> due;
        lock (_lock)
        {
            _now += span;
            due = _timers.Where(t => t.Due <= _now).ToList();
            _timers.RemoveAll(due.Contains);
        }

        due.ForEach(t => t.Fire());
    }

    public int TimerCount
    {
        get
        {
            lock (_lock)
            {
                return _timers.Count;
            }
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new ManualTimer(this, callback, state);
        timer.Change(dueTime, period);
        return timer;
    }

    private sealed class ManualTimer(ManualTime owner, TimerCallback callback, object? state) : ITimer
    {
        public DateTimeOffset Due { get; private set; }

        public void Fire() => callback(state);

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._lock)
            {
                owner._timers.Remove(this);
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Due = owner._now + dueTime;
                    owner._timers.Add(this);
                }
            }

            return true;
        }

        public void Dispose() => Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>Answers instead of the internet, and remembers what was asked.</summary>
internal sealed class FakeWeb : HttpMessageHandler
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _pages = [];
    private readonly List<(string Url, Dictionary<string, string> Headers)> _requests = [];

    public bool IsClosed { get; set; }

    public List<(string Url, Dictionary<string, string> Headers)> Requests
    {
        get
        {
            lock (_lock)
            {
                return [.. _requests];
            }
        }
    }

    public HttpClient? GetClient() => IsClosed ? null : new HttpClient(this, disposeHandler: false);

    public int Count(string url) => Requests.Count(r => r.Url == url);

    public void Set(string url, Func<HttpRequestMessage, HttpResponseMessage> answer) =>
        SetAsync(url, (request, _) => Task.FromResult(answer(request)));

    public void SetAsync(string url, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
    {
        lock (_lock)
        {
            _pages[url] = answer;
        }
    }

    public void Set(string url, string content) => Set(url, _ => Ok(Encoding.UTF8.GetBytes(content)));

    public void Set(string url, byte[] content) => Set(url, _ => Ok(content));

    public static HttpResponseMessage Ok(byte[] content) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(content) };

    public static HttpResponseMessage Status(HttpStatusCode status, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status) { Content = new ByteArrayContent([]) };
        foreach ((string name, string value) in headers)
        {
            response.Headers.TryAddWithoutValidation(name, value);
        }

        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string url = request.RequestUri!.AbsoluteUri;
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? answer;
        lock (_lock)
        {
            _requests.Add((url, request.Headers.NonValidated.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            _pages.TryGetValue(url, out answer);
        }

        return answer is null ? Status(HttpStatusCode.NotFound) : await answer(request, cancellationToken);
    }
}

/// <summary>The app: remembers what feeds added.</summary>
internal sealed class FakeApp : IFeedTarget
{
    public List<FeedTorrent> Added { get; } = [];

    public HashSet<string> Present { get; } = [];

    public Exception? Error { get; set; }

    public IEnumerable<string> Titles => Added.Select(t => t.Title);

    public Task<string> AddAsync(FeedTorrent torrent, CancellationToken cancellationToken)
    {
        if (Error is not null)
        {
            throw Error;
        }

        Added.Add(torrent);
        string id = $"torrent-{Added.Count}";
        Present.Add(id);
        return Task.FromResult(id);
    }

    public bool HasTorrent(string torrentId) => Present.Contains(torrentId);
}

/// <summary>Feeds and torrents of open content, made up on the spot.</summary>
internal static class Sample
{
    /// <summary>A minimal valid .torrent file.</summary>
    public static byte[] Torrent(string name) => Encoding.UTF8.GetBytes(
        $"d8:announce26:http://tracker.example.org4:info{Info(name)}e");

    public static string Hash(string name) => Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(Info(name))));

    public static string Magnet(string name) => $"magnet:?xt=urn:btih:{Hash(name)}&dn={Uri.EscapeDataString(name)}";

    public static string Rss(params string[] items) =>
        $"<?xml version=\"1.0\" encoding=\"utf-8\"?><rss version=\"2.0\"><channel><title>Open movies</title>{string.Concat(items)}</channel></rss>";

    /// <summary>An item with a magnet link.</summary>
    public static string Item(string title, string? guid = null) =>
        $"<item><title>{WebUtility.HtmlEncode(title)}</title><guid>{guid ?? "id-" + title}</guid>"
        + $"<link>{WebUtility.HtmlEncode(Magnet(title))}</link></item>";

    /// <summary>An item with a link to a .torrent file.</summary>
    public static string FileItem(string title, string url) =>
        $"<item><title>{WebUtility.HtmlEncode(title)}</title><guid>id-{title}</guid>"
        + $"<enclosure url=\"{WebUtility.HtmlEncode(url)}\" type=\"application/x-bittorrent\" length=\"1000\"/></item>";

    private static string Info(string name) =>
        $"d6:lengthi1000e4:name{Encoding.UTF8.GetByteCount(name)}:{name}12:piece lengthi16384e6:pieces20:aaaaaaaaaaaaaaaaaaaae";
}
