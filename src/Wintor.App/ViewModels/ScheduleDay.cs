using CommunityToolkit.Mvvm.ComponentModel;
using Wintor.App.Services;

namespace Wintor.App.ViewModels;

/// <summary>One day of the week in the speed schedule (Settings).</summary>
public sealed partial class ScheduleDay : ObservableObject
{
    private readonly Action? _changed;

    public ScheduleDay(DayOfWeek day, bool isOn, Action changed)
    {
        Day = day;
        IsOn = isOn;
        _changed = changed;
    }

    public DayOfWeek Day { get; }

    /// <summary>"Mo", as short as the language has it: seven of them fit in the narrowest window.</summary>
    public string ShortName => SpeedLimitsService.DayNames.GetShortestDayName(Day);

    public string Name => SpeedLimitsService.DayNames.GetDayName(Day);

    public string AutomationId => "ScheduleDay" + Day;

    [ObservableProperty]
    public partial bool IsOn { get; set; }

    partial void OnIsOnChanged(bool value) => _changed?.Invoke();
}
