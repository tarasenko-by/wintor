using Windows.Globalization;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// Switches the engine between the usual speed limits and the alternative ones, on the schedule or by hand (the rules:
/// <see cref="AlternativeLimits"/>). It asks the clock every few seconds rather than setting a timer for the next change:
/// timers stand still while the PC sleeps and know nothing of a new time zone or a changed clock.
/// </summary>
public sealed class SpeedLimitsService
{
    private readonly AppSettings _settings;
    private readonly ITorrentEngine _engine;
    private readonly UiTimer _timer;

    // What the engine was last told; null until the first tick. The engine starts with the limits of the moment it was
    // created, and by the time it is up the schedule may have moved on, so the first tick tells it once more.
    private bool? _applied;
    private (bool IsOn, DateTimeOffset? Next) _shown;

    public SpeedLimitsService(AppSettings settings, ITorrentEngine engine)
    {
        _settings = settings;
        _engine = engine;
        _shown = (IsAlternative, NextChange);
        // Created on the UI thread, so the timer ticks there too.
        _timer = new UiTimer("speedlimits", TimeSpan.FromSeconds(5), Check);
        _timer.Start();
    }

    /// <summary>The alternative limits went on or off, or will at another time than before. On the UI thread.</summary>
    public event Action? Changed;

    public bool IsAlternative => _settings.UsesAlternativeLimits;

    /// <summary>When they next go on or off by themselves, if they do.</summary>
    public DateTimeOffset? NextChange =>
        AlternativeLimits.NextChange(_settings.SpeedSchedule, _settings.SpeedSwitch, DateTimeOffset.UtcNow, TimeZoneInfo.Local);

    /// <summary>"Alternative speed limits are on until 18:00"; null while they are off.</summary>
    public string? StatusText => !IsAlternative ? null
        : NextChange is { } end ? Strings.Format("AltLimits_OnUntil", Describe(end))
        : Strings.Get("AltLimits_On");

    /// <summary>For the menus: what choosing it does.</summary>
    public string ToggleText => Strings.Get(IsAlternative ? "Actions_AltLimitsTurnOff" : "Actions_AltLimitsTurnOn");

    /// <summary>The user switches by hand, from Actions or the notification area.</summary>
    public void Toggle()
    {
        _settings.SpeedSwitch = AlternativeLimits.Toggle(
            _settings.SpeedSchedule, _settings.SpeedSwitch, DateTimeOffset.UtcNow, TimeZoneInfo.Local);
        _settings.Save();
        Check();
    }

    /// <summary>A new schedule starts clean: it decides from now on, not a choice made against the old one.</summary>
    public void SetSchedule(SpeedSchedule schedule)
    {
        if (schedule == _settings.SpeedSchedule)
        {
            return;
        }

        _settings.SpeedSchedule = schedule;
        _settings.SpeedSwitch = null;
        _settings.Save();
        Check();
    }

    /// <summary>"18:00" today, "Mon 09:00" on another day.</summary>
    public static string Describe(DateTimeOffset moment)
    {
        DateTime local = moment.LocalDateTime;
        string time = local.ToString("t");
        return local.Date == DateTime.Today ? time : $"{DayNames.GetAbbreviatedDayName(local.DayOfWeek)} {time}";
    }

    /// <summary>Day names in the language of the interface, which need not be that of Windows.</summary>
    public static System.Globalization.DateTimeFormatInfo DayNames { get; } =
        new System.Globalization.CultureInfo(Demo.IsOn ? "en-US" : ApplicationLanguages.Languages[0]).DateTimeFormat;

    private void Check()
    {
        // .NET remembers the time zone it first saw; the PC may have moved since.
        TimeZoneInfo.ClearCachedData();
        SpeedSwitch? settled = AlternativeLimits.Settle(
            _settings.SpeedSchedule, _settings.SpeedSwitch, DateTimeOffset.UtcNow, TimeZoneInfo.Local);
        if (settled != _settings.SpeedSwitch)
        {
            _settings.SpeedSwitch = settled;
            _settings.Save();
        }

        if (_applied != IsAlternative)
        {
            _applied = IsAlternative;
            _ = ApplyAsync();
        }

        if (_shown != (IsAlternative, NextChange))
        {
            _shown = (IsAlternative, NextChange);
            Changed?.Invoke();
        }
    }

    private async Task ApplyAsync()
    {
        try
        {
            await _engine.ApplyOptionsAsync(_settings.ToEngineOptions());
        }
        catch (Exception ex)
        {
            _applied = null; // the next tick tries again
            Log.Write("speedlimits", "Could not switch the speed limits", ex);
        }
    }
}
