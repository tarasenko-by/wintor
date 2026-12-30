using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Windows.ApplicationModel;
using Windows.Globalization;
using Wintor.App.Services;
using Wintor.Core;

namespace Wintor.App.ViewModels;

public partial class SettingsViewModel : ObservableObject
{
    private const string StartupTaskId = "WintorStartup";

    // "" follows Windows; the rest are the folders under Strings/.
    private static readonly string[] LanguageTags =
        ["", "en-US", "ru-RU", "de-DE", "fr-FR", "es-ES", "it-IT", "pt-BR", "pl-PL", "uk-UA", "tr-TR", "zh-Hans", "ja-JP"];

    private readonly AppSettings _settings;
    private readonly ITorrentEngine _engine;
    private readonly SpeedLimitsService _speedLimits;
    private readonly SeedingLimitService _seedingLimit;
    private readonly KeepAwakeService _keepAwake;
    private readonly WatchFolderService _watchFolder;
    private readonly ConnectionService _connection;
    private readonly IpFilterService _ipFilter;
    private readonly int _startLanguageIndex;
    private bool _loading = true;

    public SettingsViewModel(AppSettings settings, ITorrentEngine engine, SpeedLimitsService speedLimits, SeedingLimitService seedingLimit, KeepAwakeService keepAwake, WatchFolderService watchFolder,
        ConnectionService connection, IpFilterService ipFilter)
    {
        _settings = settings;
        _engine = engine;
        _speedLimits = speedLimits;
        _seedingLimit = seedingLimit;
        _keepAwake = keepAwake;
        _watchFolder = watchFolder;
        _connection = connection;
        _ipFilter = ipFilter;
        DownloadDirectory = settings.DownloadDirectory;
        ThemeIndex = settings.Theme switch { ElementTheme.Light => 1, ElementTheme.Dark => 2, _ => 0 };
        BackdropIndex = (int)settings.Backdrop;
        DensityIndex = (int)settings.Density;
        MaxDownloadKiB = settings.MaxDownloadKiB;
        MaxUploadKiB = settings.MaxUploadKiB;
        AlternativeDownloadKiB = settings.AlternativeDownloadKiB;
        AlternativeUploadKiB = settings.AlternativeUploadKiB;
        ScheduleIsOn = settings.SpeedSchedule.IsOn;
        ScheduleFrom = settings.SpeedSchedule.From.ToTimeSpan();
        ScheduleTo = settings.SpeedSchedule.To.ToTimeSpan();
        ScheduleDays = Enumerable.Range(0, 7)
            .Select(i => (System.DayOfWeek)(((int)CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek + i) % 7))
            .Select(d => new ScheduleDay(d, settings.SpeedSchedule.Days.HasFlag(SpeedSchedule.ToFlag(d)), SaveSchedule))
            .ToList();
        UpdateLimitsText();
        UpdateWatchFolder();
        UpdateConnection();
        MaxActiveDownloads = settings.MaxActiveDownloads ?? 0;
        SeedingRatio = settings.SeedingRatio;
        SeedingHours = settings.SeedingHours;
        UpdateSeedingText();
        ListenPort = settings.ListenPort;
        ProxyIsOn = settings.ProxyIsOn;
        ProxyHost = settings.ProxyHost;
        ProxyPort = settings.ProxyPort;
        ProxyUser = settings.ProxyUser;
        ProxyPassword = settings.ProxyPassword;
        KeepAwake = settings.KeepAwake;
        CloseToTray = settings.CloseToTray;
        TrayIconIndex = (int)settings.TrayIcon;
        NotifyWhenComplete = settings.NotifyWhenComplete;
        ShowWhatsNewAfterUpdates = settings.ShowWhatsNew;
        LanguageNames = LanguageTags.Select(t => t.Length == 0 ? Strings.Get("LanguageSystem") : NativeName(t)).ToList();
        _startLanguageIndex = Math.Max(0, Array.IndexOf(LanguageTags, settings.Language));
        LanguageIndex = _startLanguageIndex;
        _loading = false;
    }

    /// <summary>"As in Windows", then each language in its own name (Deutsch, 日本語…) so anyone can find theirs.</summary>
    public IReadOnlyList<string> LanguageNames { get; }

    [ObservableProperty]
    public partial int LanguageIndex { get; set; }

    /// <summary>Another language was picked; it applies after a restart.</summary>
    [ObservableProperty]
    public partial bool LanguageNeedsRestart { get; set; }

    [ObservableProperty]
    public partial string DownloadDirectory { get; set; }

    [ObservableProperty]
    public partial bool WatchFolderIsOn { get; set; }

    /// <summary>The watched folder, or what it is for while there is none.</summary>
    [ObservableProperty]
    public partial string WatchFolderText { get; set; } = "";

    /// <summary>What is wrong with the watched folder or its files.</summary>
    [ObservableProperty]
    public partial string? WatchFolderNote { get; set; }

    /// <summary>0 as in Windows, 1 light, 2 dark.</summary>
    [ObservableProperty]
    public partial int ThemeIndex { get; set; }

    /// <summary>Index of <see cref="WindowBackdrop"/>.</summary>
    [ObservableProperty]
    public partial int BackdropIndex { get; set; }

    /// <summary>Index of <see cref="Density"/>.</summary>
    [ObservableProperty]
    public partial int DensityIndex { get; set; }

    [ObservableProperty]
    public partial double MaxDownloadKiB { get; set; }

    [ObservableProperty]
    public partial double MaxUploadKiB { get; set; }

    [ObservableProperty]
    public partial double AlternativeDownloadKiB { get; set; }

    [ObservableProperty]
    public partial double AlternativeUploadKiB { get; set; }

    /// <summary>Whether the alternative limits are on now and until when, or what they are for.</summary>
    [ObservableProperty]
    public partial string AlternativeLimitsText { get; set; } = "";

    [ObservableProperty]
    public partial bool ScheduleIsOn { get; set; }

    [ObservableProperty]
    public partial TimeSpan ScheduleFrom { get; set; }

    [ObservableProperty]
    public partial TimeSpan ScheduleTo { get; set; }

    /// <summary>The week, from the day it starts on in the user's region.</summary>
    public IReadOnlyList<ScheduleDay> ScheduleDays { get; }

    /// <summary>What the schedule does next, or what is missing.</summary>
    [ObservableProperty]
    public partial string ScheduleText { get; set; } = "";

    /// <summary>"The next day" under the end time when it is past midnight.</summary>
    [ObservableProperty]
    public partial string? ScheduleToText { get; set; }

    /// <summary>Past midnight it matters which of the two days is meant.</summary>
    [ObservableProperty]
    public partial string? ScheduleDaysText { get; set; }

    /// <summary>Downloads at a time; 0 means no limit (no queue).</summary>
    [ObservableProperty]
    public partial double MaxActiveDownloads { get; set; }

    public double MaxActiveDownloadsLimit => DownloadQueue.MaxLimit;

    /// <summary>Uploaded ÷ size at which finished torrents stop; 0 means no limit.</summary>
    [ObservableProperty]
    public partial double SeedingRatio { get; set; }

    [ObservableProperty]
    public partial double SeedingHours { get; set; }

    /// <summary>When finished torrents stop, or that they do not.</summary>
    [ObservableProperty]
    public partial string SeedingLimitText { get; set; } = "";

    [ObservableProperty]
    public partial double ListenPort { get; set; }

    /// <summary>What tying torrents to an adapter does, or what is wrong with the chosen one.</summary>
    [ObservableProperty]
    public partial string NetworkText { get; set; } = "";

    [ObservableProperty]
    public partial bool IpFilterIsOn { get; set; }

    /// <summary>A file was chosen before; it may be another one's turn, also while the filter is off.</summary>
    [ObservableProperty]
    public partial bool IpFilterHasFile { get; set; }

    /// <summary>Not reading a list right now.</summary>
    [ObservableProperty]
    public partial bool IpFilterIsReady { get; set; } = true;

    /// <summary>The list in use and how many of its lines make sense, or what the filter is for.</summary>
    [ObservableProperty]
    public partial string IpFilterText { get; set; } = "";

    [ObservableProperty]
    public partial bool ProxyIsOn { get; set; }

    [ObservableProperty]
    public partial string ProxyHost { get; set; } = "";

    [ObservableProperty]
    public partial double ProxyPort { get; set; }

    [ObservableProperty]
    public partial string ProxyUser { get; set; } = "";

    [ObservableProperty]
    public partial string ProxyPassword { get; set; } = "";

    /// <summary>What does not work through a proxy, or why it does not work itself.</summary>
    [ObservableProperty]
    public partial string ProxyText { get; set; } = "";

    /// <summary>What is wrong with the list.</summary>
    [ObservableProperty]
    public partial string? IpFilterNote { get; set; }

    [ObservableProperty]
    public partial bool KeepAwake { get; set; }

    [ObservableProperty]
    public partial bool CloseToTray { get; set; }

    /// <summary>Index of <see cref="TrayIconStyle"/>.</summary>
    [ObservableProperty]
    public partial int TrayIconIndex { get; set; }

    [ObservableProperty]
    public partial bool NotifyWhenComplete { get; set; }

    [ObservableProperty]
    public partial bool StartWithWindows { get; set; }

    [ObservableProperty]
    public partial bool CanChangeStartup { get; set; } = true;

    /// <summary>Why "start with Windows" cannot be changed here (turned off in Windows settings or by policy).</summary>
    [ObservableProperty]
    public partial string? StartupNote { get; set; }

    /// <summary>The project's founder, shown with "and Wintor contributors" so later contributors are credited too.</summary>
    public const string Author = "Siarhei Tarasenka";

    public const string GitHubUrl = "https://github.com/tarasenko-by/wintor";

    /// <summary>Required by the Microsoft Store for apps that use the network; also linked from About.</summary>
    public const string PrivacyUrl = "https://github.com/tarasenko-by/wintor/blob/main/docs/PRIVACY.md";

    /// <summary>The Microsoft Store product ID (Partner Center); empty until the app is listed, which hides the link.</summary>
    public const string StoreProductId = "9P7P2DH9P4XN";

    public bool HasStoreListing => StoreProductId.Length > 0;

    [ObservableProperty]
    public partial bool ShowWhatsNewAfterUpdates { get; set; }

    public string Version
    {
        get
        {
            PackageVersion v = Package.Current.Id.Version;
            return $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    /// <summary>"Version 0.4.2" under the About card. Only the version: with the copyright too it wrapped next to the
    /// header links.</summary>
    public string AboutDescription => Strings.Format("About_Version", Version);

    /// <summary>"© 2026 … and Wintor contributors. Free and open source under GPL-3.0-or-later." on the License row.</summary>
    public string LicenseDescription => Strings.Format("About_License", Author);

    public async Task LoadStartupAsync()
    {
        try
        {
            StartupTask task = await StartupTask.GetAsync(StartupTaskId);
            ShowStartup(task.State);
        }
        catch (Exception ex)
        {
            CanChangeStartup = false;
            Log.Write("startup", "Start with Windows is not available", ex);
        }
    }

    partial void OnDownloadDirectoryChanged(string value) => Save(s => s.DownloadDirectory = value);

    partial void OnLanguageIndexChanged(int value)
    {
        if (_loading || value < 0 || value >= LanguageTags.Length)
        {
            return;
        }

        // Applied at the next start (Program.Main), before XAML loads any string.
        Save(s => s.Language = LanguageTags[value]);
        ApplicationLanguages.PrimaryLanguageOverride = LanguageTags[value];
        LanguageNeedsRestart = value != _startLanguageIndex;
    }

    private static string NativeName(string tag)
    {
        var culture = new CultureInfo(tag);
        // "English", not "English (United States)": one variant each, except Brazilian Portuguese and Simplified Chinese.
        string name = tag is "pt-BR" or "zh-Hans" ? culture.NativeName : culture.Parent.NativeName;
        return char.ToUpper(name[0], culture) + name[1..];
    }

    partial void OnThemeIndexChanged(int value)
    {
        ElementTheme theme = value switch { 1 => ElementTheme.Light, 2 => ElementTheme.Dark, _ => ElementTheme.Default };
        Save(s => s.Theme = theme);
        if (!_loading)
        {
            App.Window.Theme = theme;
        }
    }

    partial void OnBackdropIndexChanged(int value)
    {
        Save(s => s.Backdrop = (WindowBackdrop)Math.Clamp(value, 0, (int)WindowBackdrop.AcrylicThin));
        if (!_loading)
        {
            Appearance.Apply();
        }
    }

    // The torrents page applies it when the user goes back to it.
    partial void OnDensityIndexChanged(int value) =>
        Save(s => s.Density = (Density)Math.Clamp(value, 0, (int)Density.Compact));

    partial void OnMaxDownloadKiBChanged(double value) => SaveEngine(s => s.MaxDownloadKiB = Whole(value));

    partial void OnMaxUploadKiBChanged(double value) => SaveEngine(s => s.MaxUploadKiB = Whole(value));

    partial void OnAlternativeDownloadKiBChanged(double value) => SaveEngine(s => s.AlternativeDownloadKiB = Whole(value));

    partial void OnAlternativeUploadKiBChanged(double value) => SaveEngine(s => s.AlternativeUploadKiB = Whole(value));

    partial void OnScheduleIsOnChanged(bool value) => SaveSchedule();

    partial void OnScheduleFromChanged(TimeSpan value) => SaveSchedule();

    partial void OnScheduleToChanged(TimeSpan value) => SaveSchedule();

    partial void OnProxyIsOnChanged(bool value) => SaveProxy();

    partial void OnProxyHostChanged(string value) => SaveProxy();

    partial void OnProxyPortChanged(double value) => SaveProxy();

    partial void OnProxyUserChanged(string value) => SaveProxy();

    partial void OnProxyPasswordChanged(string value) => SaveProxy();

    /// <summary>The boxes report when the user leaves them, so half an address does not count as a proxy.</summary>
    private void SaveProxy()
    {
        if (!_loading)
        {
            // An empty port box is NaN.
            int port = ProxyPort is >= 1 and <= 65535 ? (int)ProxyPort : 0;
            _ = _connection.SetProxyAsync(ProxyIsOn, ProxyHost, port, ProxyUser, ProxyPassword);
        }
    }

    private void SaveSchedule()
    {
        if (_loading)
        {
            return;
        }

        Weekdays days = ScheduleDays.Where(d => d.IsOn).Aggregate(Weekdays.None, (all, d) => all | SpeedSchedule.ToFlag(d.Day));
        _speedLimits.SetSchedule(new SpeedSchedule(ScheduleIsOn, TimeOnly.FromTimeSpan(ScheduleFrom), TimeOnly.FromTimeSpan(ScheduleTo), days));
        UpdateLimitsText();
    }

    /// <summary>The page is on screen: its texts follow the schedule and the switch in Actions.</summary>
    public void Attach()
    {
        _speedLimits.Changed += UpdateLimitsText;
        UpdateLimitsText();
        _watchFolder.Changed += UpdateWatchFolder;
        UpdateWatchFolder();
        _connection.Changed += UpdateConnection;
        UpdateConnection();
    }

    public void Detach()
    {
        _speedLimits.Changed -= UpdateLimitsText;
        _watchFolder.Changed -= UpdateWatchFolder;
        _connection.Changed -= UpdateConnection;
    }

    private void UpdateConnection()
    {
        ConnectionNotice? notice = _connection.Notice;
        ProxyText = notice?.Source == ConnectionSource.Proxy ? notice.Title : Strings.Get("Proxy_Description");
        NetworkText = notice?.Source == ConnectionSource.Adapter ? notice.Title
            : Strings.Get(_connection.Binding is null ? "Network_Description" : "Network_BoundText");

        IpFilterIsOn = _ipFilter.IsOn;
        IpFilterHasFile = _ipFilter.HasFile;
        IpFilterIsReady = !_ipFilter.IsLoading;
        IpFilterText = _ipFilter.IsLoading ? Strings.Get("IpFilter_Loading")
            : _ipFilter.IsOn && _ipFilter.Lines is { } lines ? Strings.Format("IpFilter_Lines", Path.GetFileName(_settings.IpFilterFile), lines.Loaded, lines.Skipped)
            : Strings.Get("IpFilter_Description");
        IpFilterNote = _ipFilter.Problem switch
        {
            IpFilterProblem.NotTurnedOn => Strings.Get("IpFilter_NotTurnedOn"),
            IpFilterProblem.NotUpdated => Strings.Get("IpFilter_NotUpdated"),
            // Also said above every page (MainWindow), unless a missing network takes that place.
            IpFilterProblem.NotLoaded => Strings.Get("IpFilter_NotLoadedTitle") + "\n" + Strings.Get("IpFilter_NotLoadedText"),
            _ => null,
        };
    }

    /// <summary>"Any", every adapter of this PC, and the chosen one even if it is gone. Not for the UI thread's own pace: await it.</summary>
    public async Task<IReadOnlyList<AdapterChoice>> GetAdapterChoicesAsync()
    {
        IReadOnlyList<NetworkAdapter> adapters = await _connection.GetAdaptersAsync();
        NetworkBinding? binding = _connection.Binding;
        NetworkAdapter? chosen = binding?.Find(adapters);
        var choices = new List<AdapterChoice> { new(null, Strings.Get("Network_Any"), Strings.Get("Network_Any"), binding is null) };
        choices.AddRange(adapters.Select(a => new AdapterChoice(
            a == chosen ? binding : NetworkBinding.To(a),
            a.IsUp ? a.Name : Strings.Format("Network_ItemOff", a.Name),
            string.IsNullOrEmpty(a.Description) || a.Description == a.Name ? a.Name : $"{a.Name} · {a.Description}",
            a == chosen)));
        if (binding is not null && chosen is null)
        {
            choices.Add(new AdapterChoice(binding, Strings.Format("Network_ItemOff", binding.AdapterName), binding.AdapterName, true));
        }

        return choices;
    }

    public Task BindAsync(NetworkBinding? binding) => _connection.BindAsync(binding);

    public NetworkBinding? Binding => _connection.Binding;

    public event Action? AdaptersMayHaveChanged
    {
        add => _connection.Changed += value;
        remove => _connection.Changed -= value;
    }

    private void UpdateWatchFolder()
    {
        WatchFolderIsOn = _watchFolder.IsOn;
        WatchFolderText = _watchFolder.IsOn ? _settings.WatchFolder : Strings.Get("WatchFolder_Description");
        IReadOnlyList<string> bad = _watchFolder.BadFiles;
        WatchFolderNote = _watchFolder.IsMissing ? Strings.Get("WatchFolder_Missing")
            : bad.Count > 0 ? WatchFolderService.DescribeBad(bad)
            : null;
    }

    private void UpdateLimitsText()
    {
        SpeedSchedule schedule = _settings.SpeedSchedule;
        AlternativeLimitsText = _speedLimits.StatusText ?? Strings.Get("AltLimits_Description");
        ScheduleText = !schedule.IsOn ? Strings.Get("Schedule_Description")
            : schedule.Days == Weekdays.None ? Strings.Get("Schedule_NoDays")
            : _speedLimits.NextChange is not { } next ? Strings.Get("Schedule_Always")
            : Strings.Format(_speedLimits.IsAlternative ? "Schedule_TurnsOff" : "Schedule_TurnsOn", SpeedLimitsService.Describe(next));
        ScheduleToText = schedule.EndsNextDay ? Strings.Get("Schedule_NextDay") : null;
        ScheduleDaysText = schedule.EndsNextDay ? Strings.Get("Schedule_DaysStart") : null;
    }

    // The torrent list applies it on its next refresh, within a second (Core/DownloadQueue).
    partial void OnMaxActiveDownloadsChanged(double value) =>
        Save(s => s.MaxActiveDownloads = double.IsNaN(value) ? 0 : (int)Math.Clamp(value, 0, DownloadQueue.MaxLimit));

    partial void OnSeedingRatioChanged(double value) => SaveSeedingLimit();

    partial void OnSeedingHoursChanged(double value) => SaveSeedingLimit();

    private void SaveSeedingLimit()
    {
        if (_loading)
        {
            return;
        }

        // An empty box is NaN, which the settings file cannot hold.
        _seedingLimit.Set(double.IsNaN(SeedingRatio) ? 0 : SeedingRatio, double.IsNaN(SeedingHours) ? 0 : SeedingHours);
        UpdateSeedingText();
    }

    private void UpdateSeedingText() =>
        SeedingLimitText = SeedingLimitService.Describe(_settings.SeedingLimit) is { } limit
            ? Strings.Format("SeedingLimit_On", limit)
            : Strings.Get("SeedingLimit_Off");

    partial void OnListenPortChanged(double value)
    {
        int port = double.IsNaN(value) ? AppSettings.DefaultListenPort : (int)Math.Clamp(value, 1024, 65535);
        SaveEngine(s => s.ListenPort = port);
    }

    partial void OnKeepAwakeChanged(bool value)
    {
        Save(s => s.KeepAwake = value);
        if (!_loading)
        {
            _keepAwake.Check();
        }
    }

    partial void OnCloseToTrayChanged(bool value) => Save(s => s.CloseToTray = value);

    partial void OnTrayIconIndexChanged(int value)
    {
        Save(s => s.TrayIcon = (TrayIconStyle)Math.Clamp(value, 0, (int)TrayIconStyle.Monochrome));
        if (!_loading)
        {
            App.Window.UpdateTrayIcon();
        }
    }

    partial void OnNotifyWhenCompleteChanged(bool value) => Save(s => s.NotifyWhenComplete = value);

    partial void OnShowWhatsNewAfterUpdatesChanged(bool value) => Save(s => s.ShowWhatsNew = value);

    partial void OnStartWithWindowsChanged(bool value)
    {
        if (!_loading)
        {
            _ = SetStartupAsync(value);
        }
    }

    // NumberBox gives NaN for an empty box: read as "unlimited".
    private static int Whole(double value) => double.IsNaN(value) ? 0 : (int)Math.Clamp(value, 0, 10_000_000);

    private void Save(Action<AppSettings> change)
    {
        if (_loading)
        {
            return;
        }

        change(_settings);
        _settings.Save();
    }

    private void SaveEngine(Action<AppSettings> change)
    {
        if (_loading)
        {
            return;
        }

        Save(change);
        _ = _engine.ApplyOptionsAsync(_settings.ToEngineOptions());
    }

    private async Task SetStartupAsync(bool on)
    {
        try
        {
            StartupTask task = await StartupTask.GetAsync(StartupTaskId);
            if (on)
            {
                ShowStartup(await task.RequestEnableAsync());
            }
            else
            {
                task.Disable();
                ShowStartup(task.State);
            }
        }
        catch (Exception ex)
        {
            CanChangeStartup = false;
            Log.Write("startup", "Start with Windows is not available", ex);
        }
    }

    private void ShowStartup(StartupTaskState state)
    {
        _loading = true;
        StartWithWindows = state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
        _loading = false;
        CanChangeStartup = state is not (StartupTaskState.DisabledByPolicy or StartupTaskState.EnabledByPolicy);
        StartupNote = state switch
        {
            StartupTaskState.DisabledByUser => Strings.Get("Settings_StartupDisabledByUser"),
            StartupTaskState.DisabledByPolicy or StartupTaskState.EnabledByPolicy => Strings.Get("Settings_StartupByPolicy"),
            _ => null,
        };
    }
}
