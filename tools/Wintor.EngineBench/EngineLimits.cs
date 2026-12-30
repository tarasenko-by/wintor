using System.Runtime.CompilerServices;
using MonoTorrent.Client;
using Wintor.Engine.MonoTorrent;

namespace Wintor.EngineBench;

/// <summary>
/// The engine limits under test. Null = whatever the engine uses now, so "default" stays true when the engine's own
/// values change. <c>EngineOptions</c> has none of them yet; README.md, "Limits", says how they would move there.
/// </summary>
internal sealed record EngineLimits(
    int? Connections = null,
    int? PerTorrent = null,
    int? HalfOpen = null,
    int? DiskCacheBytes = null,
    int? UploadSlots = null)
{
    /// <summary>One change at a time first, then all of them together. The reasons are in README.md.</summary>
    public static readonly IReadOnlyDictionary<string, EngineLimits> Presets = new Dictionary<string, EngineLimits>
    {
        ["default"] = new(),
        ["halfopen"] = new(HalfOpen: 30),
        ["connections"] = new(Connections: 500, PerTorrent: 100),
        ["cache"] = new(DiskCacheBytes: 64 << 20),
        ["combined"] = new(Connections: 500, PerTorrent: 100, HalfOpen: 30, DiskCacheBytes: 64 << 20),
        ["wide"] = new(Connections: 1000, PerTorrent: 200, HalfOpen: 50, DiskCacheBytes: 64 << 20),
    };

    /// <summary>A preset name or <c>connections=300,perTorrent=80,halfOpen=20,cache=32M,slots=8</c>.</summary>
    public static EngineLimits Parse(string text)
    {
        if (Presets.TryGetValue(text, out EngineLimits? preset))
        {
            return preset;
        }

        var limits = new EngineLimits();
        foreach (string part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] pair = part.Split('=', 2);
            if (pair.Length != 2)
            {
                throw new UsageException($"Unknown limits '{text}'. Presets: {string.Join(", ", Presets.Keys)}.");
            }

            int value = checked((int)Units.ParseSize(pair[1]));
            limits = pair[0].ToLowerInvariant() switch
            {
                "connections" => limits with { Connections = value },
                "pertorrent" => limits with { PerTorrent = value },
                "halfopen" => limits with { HalfOpen = value },
                "cache" => limits with { DiskCacheBytes = value },
                "slots" => limits with { UploadSlots = value },
                _ => throw new UsageException($"Unknown limit '{pair[0]}'."),
            };
        }

        return limits;
    }

    public EngineSettings Apply(EngineSettings current, bool loopbackOnly)
    {
        var builder = new EngineSettingsBuilder(current);
        builder.MaximumConnections = Connections ?? builder.MaximumConnections;
        builder.MaximumHalfOpenConnections = HalfOpen ?? builder.MaximumHalfOpenConnections;
        builder.DiskCacheBytes = DiskCacheBytes ?? builder.DiskCacheBytes;
        if (loopbackOnly)
        {
            // Nothing of a local run may reach the network, and Windows Firewall does not ask about loopback listeners.
            foreach (string key in builder.ListenEndPoints.Keys.ToList())
            {
                if (builder.ListenEndPoints[key].AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    builder.ListenEndPoints[key] = new(System.Net.IPAddress.Loopback, builder.ListenEndPoints[key].Port);
                }
                else
                {
                    builder.ListenEndPoints.Remove(key);
                }
            }

            builder.DhtEndPoint = null;
            builder.AllowPortForwarding = false;
            builder.AllowLocalPeerDiscovery = false;
            // The test peers speak plain text only; qBittorrent is set up the same way.
            builder.AllowedEncryption = [MonoTorrent.Connections.EncryptionType.PlainText];
        }

        return builder.ToSettings();
    }

    public TorrentSettings Apply(TorrentSettings current)
    {
        var builder = new TorrentSettingsBuilder(current);
        builder.MaximumConnections = PerTorrent ?? builder.MaximumConnections;
        builder.UploadSlots = UploadSlots ?? builder.UploadSlots;
        return builder.ToSettings();
    }

    /// <summary>
    /// The adapter keeps MonoTorrent private, as it should. A benchmark is the one place that has to look inside; if the
    /// field is renamed this throws <see cref="MissingFieldException"/> instead of measuring the wrong limits.
    /// </summary>
    public static ClientEngine Inside(MonoTorrentEngine engine) =>
        EngineField(engine) ?? throw new InvalidOperationException("The engine is not running.");

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_engine")]
    private static extern ref ClientEngine? EngineField(MonoTorrentEngine engine);
}
