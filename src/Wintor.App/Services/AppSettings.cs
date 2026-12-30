using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Xaml;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>What the window lies on. None is the solid palette (the default).</summary>
public enum WindowBackdrop
{
    None,
    Mica,
    MicaAlt,
    Acrylic,
    AcrylicThin,
}

/// <summary>How tightly the torrents page is laid out. Text keeps its size.</summary>
public enum Density
{
    Normal,
    Compact,
}

/// <summary>The notification-area icon: the color logo (the default), or a monochrome bolt and tray like the Windows icons.</summary>
public enum TrayIconStyle
{
    Color,
    Monochrome,
}

/// <summary>
/// The window's restored bounds in screen pixels, and whether it was maximized: the next launch opens it where the
/// user left it.
/// </summary>
public sealed record WindowPlacement(int X, int Y, int Width, int Height, bool Maximized);

/// <summary>User preferences stored as JSON next to the engine data.</summary>
public sealed class AppSettings
{
    public const int DefaultListenPort = 52413;

    /// <summary>Downloads at a time for a new install. Existing installs keep "no limit" (see <see cref="Load"/>).</summary>
    public const int DefaultMaxActiveDownloads = 3;

    private string _filePath = "";

    public string DownloadDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");

    /// <summary>.torrent files that appear in this folder are added by themselves; empty until the user picks one.</summary>
    public string WatchFolder { get; set; } = "";

    public bool WatchFolderIsOn { get; set; }

    /// <summary>The files in <see cref="WatchFolder"/> that are dealt with (Core/FolderInbox).</summary>
    public List<HandledFile> WatchedFiles { get; set; } = [];

    public ElementTheme Theme { get; set; } = ElementTheme.Default;

    public WindowBackdrop Backdrop { get; set; } = WindowBackdrop.None;

    public Density Density { get; set; } = Density.Normal;

    /// <summary>KiB/s; 0 means unlimited.</summary>
    public int MaxDownloadKiB { get; set; }

    /// <summary>KiB/s; 0 means unlimited.</summary>
    public int MaxUploadKiB { get; set; }

    /// <summary>
    /// Finished torrents without a limit of their own stop at this ratio (uploaded ÷ size) or after this many hours of
    /// seeding, whichever comes first; 0 means no limit.
    /// </summary>
    public double SeedingRatio { get; set; }

    public double SeedingHours { get; set; }

    [JsonIgnore]
    public SeedingLimit SeedingLimit => SeedingLimit.FromHours(SeedingRatio, SeedingHours);

    /// <summary>
    /// The second pair of limits, KiB/s; 0 means unlimited. Not zero from the start: turning them on has to do something.
    /// </summary>
    public int AlternativeDownloadKiB { get; set; } = 1024;

    public int AlternativeUploadKiB { get; set; } = 256;

    /// <summary>When the alternative limits apply by themselves. Services/SpeedLimitsService changes it.</summary>
    public SpeedSchedule SpeedSchedule { get; set; } = SpeedSchedule.Default;

    /// <summary>The alternative limits turned on or off by hand; null while the schedule decides, or they are just off.</summary>
    public SpeedSwitch? SpeedSwitch { get; set; }

    /// <summary>Which pair of limits applies right now.</summary>
    [JsonIgnore]
    public bool UsesAlternativeLimits => AlternativeLimits.IsOn(SpeedSchedule, SpeedSwitch, DateTimeOffset.UtcNow, TimeZoneInfo.Local);

    public int ListenPort { get; set; } = DefaultListenPort;

    /// <summary>The only network adapter torrents may use, usually a VPN; null lets Windows choose. Only the user changes it.</summary>
    public NetworkBinding? NetworkBinding { get; set; }

    /// <summary>Torrents go only through the SOCKS5 proxy below, or nowhere while it is incomplete.</summary>
    public bool ProxyIsOn { get; set; }

    public string ProxyHost { get; set; } = "";

    public int ProxyPort { get; set; } = 1080;

    /// <summary>Empty when the proxy asks for no name and password.</summary>
    public string ProxyUser { get; set; } = "";

    /// <summary>Kept by Windows (Services/ProxyPassword), never in this file.</summary>
    [JsonIgnore]
    public string ProxyPassword { get; set; } = "";

    public bool IpFilterIsOn { get; set; }

    /// <summary>The list the user chose. Wintor reads its own copy (Core/IpFilterFile) and this one only when asked to.</summary>
    public string IpFilterFile { get; set; } = "";

    /// <summary>The list in use; null until Services/IpFilterService has read it.</summary>
    [JsonIgnore]
    public IpFilter? IpFilter { get; set; }

    /// <summary>Closing the window keeps Wintor seeding in the notification area.</summary>
    public bool CloseToTray { get; set; } = true;

    /// <summary>
    /// The PC does not go to sleep by itself while torrents download, unless it runs on battery. On by default: people
    /// leave a download running overnight and expect it to be there in the morning.
    /// </summary>
    public bool KeepAwake { get; set; } = true;

    public TrayIconStyle TrayIcon { get; set; } = TrayIconStyle.Color;

    public bool NotifyWhenComplete { get; set; } = true;

    /// <summary>Interface language as a Strings/ folder name ("ru-RU"), or empty to follow Windows.</summary>
    public string Language { get; set; } = "";

    /// <summary>Where the window was, in screen pixels (not maximized); null until it was first closed.</summary>
    public WindowPlacement? Window { get; set; }

    /// <summary>Open "What's new" once after an update.</summary>
    public bool ShowWhatsNew { get; set; } = true;

    /// <summary>The last version whose "What's new" was shown or skipped ("0.2.0"); empty before the first launch.</summary>
    public string WhatsNewSeenVersion { get; set; } = "";

    /// <summary>
    /// When Wintor first ran with this settings file. Null only in a file from before the Store rating question,
    /// until <see cref="Load"/> fills it in.
    /// </summary>
    public DateTimeOffset? FirstLaunch { get; set; }

    /// <summary>Torrents that finished while Wintor was running (Core/ReviewPrompt).</summary>
    public int CompletedTorrents { get; set; }

    /// <summary>The one-time Store rating question was asked (whatever the answer): it never comes again.</summary>
    public bool ReviewPromptShown { get; set; }

    /// <summary>The user's own order of torrents (the № column), by id. The download queue starts torrents in it.</summary>
    public List<string> Queue { get; set; } = [];

    /// <summary>
    /// How many torrents download at a time (Core/DownloadQueue); 0 means no limit. Null only in a settings file from
    /// before the queue existed, until <see cref="Load"/> fills it in.
    /// </summary>
    public int? MaxActiveDownloads { get; set; }

    /// <summary>Torrents the user started by hand past the limit: they download until done and never wait in the queue.</summary>
    public List<string> ForcedDownloads { get; set; } = [];

    /// <summary>The user was told once that the order does nothing without a download limit (Core/QueueOrder).</summary>
    public bool OrderHintShown { get; set; }

    public TorrentSort Sort { get; set; } = TorrentSort.Queue;

    public bool SortDescending { get; set; }

    /// <summary>Label names, including ones no torrent has right now.</summary>
    public List<string> Labels { get; set; } = [];

    /// <summary>Label name → color key (Services/LabelColors).</summary>
    public Dictionary<string, string> LabelColors { get; set; } = [];

    /// <summary>Torrent id → label name.</summary>
    public Dictionary<string, string> TorrentLabels { get; set; } = [];

    /// <summary>Table columns the user turned off (see ViewModels/TableColumns for the keys).</summary>
    public List<string> HiddenColumns { get; set; } = [.. ColumnDefaults.Hidden];

    /// <summary>
    /// The last <see cref="ColumnDefaults.Revision"/> applied to <see cref="HiddenColumns"/>. Null only in a settings
    /// file from before it existed, until <see cref="Load"/> fills it in.
    /// </summary>
    public int? ColumnsRevision { get; set; }

    /// <summary>Column widths the user dragged, in DIPs, by column key.</summary>
    public Dictionary<string, double> ColumnWidths { get; set; } = [];

    /// <summary>Height of the details pane under the torrent table, in DIPs.</summary>
    public double DetailsPaneHeight { get; set; } = 300;

    /// <summary>Where the engine keeps its state; not saved, set at startup.</summary>
    [JsonIgnore]
    public string EngineDirectory { get; private set; } = "";

    /// <summary>Wintor's private folder, where this file is too.</summary>
    [JsonIgnore]
    public string DataDirectory => Path.GetDirectoryName(_filePath)!;

    public EngineOptions ToEngineOptions() => new()
    {
        DataDirectory = EngineDirectory,
        ListenPort = ListenPort is >= 1 and <= 65535 ? ListenPort : DefaultListenPort,
        MaxDownloadRate = Math.Max(UsesAlternativeLimits ? AlternativeDownloadKiB : MaxDownloadKiB, 0) * 1024,
        MaxUploadRate = Math.Max(UsesAlternativeLimits ? AlternativeUploadKiB : MaxUploadKiB, 0) * 1024,
        Binding = NetworkBinding,
        Proxy = ProxyIsOn ? new ProxyOptions(ProxyHost, ProxyPort, ProxyUser, ProxyPassword) : null,

        // Nobody until the list is there: torrents must not run without a filter that is on.
        IpFilter = !IpFilterIsOn ? Core.IpFilter.Empty : IpFilter ?? Core.IpFilter.Everything,
    };

    public static AppSettings Load(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, "settings.json");
        bool existed = SafeFile.Exists(path);

        // The version before rather than the defaults: they would forget the VPN and connect past it.
        AppSettings settings = SafeFile.Read(path, text => JsonSerializer.Deserialize(text, AppSettingsJsonContext.Default.AppSettings)) ?? new();

        // An update must not suddenly hold back downloads the user has running: only a new install starts with a limit.
        settings.MaxActiveDownloads ??= existed ? 0 : DefaultMaxActiveDownloads;
        // "Time left" became a default column: shown once to everyone, then the user's choice again.
        settings.ColumnsRevision = ColumnDefaults.Upgrade(settings.HiddenColumns, settings.ColumnsRevision ?? 0);
        // An older install starts counting its days of use from this update. StoreReview saves it at startup.
        settings.FirstLaunch ??= DateTimeOffset.Now;
        settings._filePath = path;
        settings.EngineDirectory = Path.Combine(dataDirectory, "engine");
        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            SafeFile.Write(_filePath, JsonSerializer.Serialize(this, AppSettingsJsonContext.Default.AppSettings));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A settings file that cannot be written (disk full, locked) must not crash the app; the change still applies.
        }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class AppSettingsJsonContext : JsonSerializerContext;
