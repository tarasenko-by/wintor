namespace Wintor.Core;

[Flags]
public enum Weekdays
{
    None = 0,
    Monday = 1,
    Tuesday = 2,
    Wednesday = 4,
    Thursday = 8,
    Friday = 16,
    Saturday = 32,
    Sunday = 64,
    All = 127,
}

/// <summary>
/// The hours and days when the alternative speed limits are on by themselves. The times are what the clock on the wall
/// says, wherever the PC is. With <see cref="To"/> at or before <see cref="From"/> they stay on past midnight, and
/// <see cref="Days"/> are the days on which they start: Friday 22:00–06:00 ends on Saturday morning.
/// </summary>
public sealed record SpeedSchedule(bool IsOn, TimeOnly From, TimeOnly To, Weekdays Days)
{
    /// <summary>What a user who turns the schedule on starts with: every day, in working hours.</summary>
    public static readonly SpeedSchedule Default = new(false, new TimeOnly(9, 0), new TimeOnly(18, 0), Weekdays.All);

    public bool EndsNextDay => To <= From;

    public static Weekdays ToFlag(DayOfWeek day) => day == DayOfWeek.Sunday ? Weekdays.Sunday : (Weekdays)(1 << ((int)day - 1));

    /// <summary>Whether the schedule wants the alternative limits at <paramref name="moment"/>.</summary>
    public bool Covers(DateTimeOffset moment, TimeZoneInfo zone) =>
        Periods(moment, zone, days: 0).Any(p => p.Start <= moment && moment < p.End);

    /// <summary>
    /// The next time <see cref="Covers"/> changes after <paramref name="moment"/>; null when it never does (the
    /// schedule is off, has no days, or covers the whole week).
    /// </summary>
    public DateTimeOffset? NextChange(DateTimeOffset moment, TimeZoneInfo zone)
    {
        bool now = Covers(moment, zone);
        // Eight days ahead: one chosen day a week comes again after seven, and a clock change may add an hour to that.
        return Periods(moment, zone, days: 8)
            .SelectMany(p => new[] { p.Start, p.End })
            .Where(t => t > moment)
            .Order()
            .Select(t => (DateTimeOffset?)t)
            .FirstOrDefault(t => Covers(t!.Value, zone) != now);
    }

    /// <summary>The periods that start from the day before <paramref name="moment"/> to <paramref name="days"/> after it.</summary>
    private IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> Periods(DateTimeOffset moment, TimeZoneInfo zone, int days)
    {
        if (!IsOn)
        {
            yield break;
        }

        DateOnly today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(moment, zone).DateTime);
        for (int i = -1; i <= days; i++)
        {
            DateOnly day = today.AddDays(i);
            if (Days.HasFlag(ToFlag(day.DayOfWeek)))
            {
                yield return (ToMoment(day.ToDateTime(From), zone), ToMoment((EndsNextDay ? day.AddDays(1) : day).ToDateTime(To), zone));
            }
        }
    }

    /// <summary>
    /// When a wall clock shows this time. In spring, a time that is skipped is the moment the clock jumps; in autumn, one
    /// that comes twice is the first, so that a period is not on, off and on again within the hour.
    /// </summary>
    private static DateTimeOffset ToMoment(DateTime wall, TimeZoneInfo zone)
    {
        while (zone.IsInvalidTime(wall))
        {
            wall = wall.AddMinutes(1);
        }

        return new DateTimeOffset(wall, zone.IsAmbiguousTime(wall) ? zone.GetAmbiguousTimeOffsets(wall).Max() : zone.GetUtcOffset(wall));
    }
}

/// <summary>The user turned the alternative limits on or off by hand at that moment.</summary>
public sealed record SpeedSwitch(bool On, DateTimeOffset At);

/// <summary>
/// Which of the two sets of speed limits applies: the usual one or the alternative one.
/// <para>
/// Without a schedule, what the user chose by hand stays until they change it. With one, it stays until the schedule
/// itself next turns the limits on or off, and the schedule goes on from there. So limits turned off at noon come back
/// the next time they are due, and limits turned on an hour early simply run into the scheduled period and end with it.
/// </para>
/// <para>
/// All of it follows from the clock and the time zone at the moment of asking, never from a timer that was set earlier:
/// after sleep, a trip or a clock change the next question gets the right answer.
/// </para>
/// </summary>
public static class AlternativeLimits
{
    public static bool IsOn(SpeedSchedule schedule, SpeedSwitch? choice, DateTimeOffset now, TimeZoneInfo zone) =>
        Settle(schedule, choice, now, zone)?.On ?? schedule.Covers(now, zone);

    /// <summary>
    /// The user's choice as it still stands: null once the schedule has taken over. Keep the result: a choice made
    /// "later than now" (the clock was set back since) counts from now on, or it would hold until that time comes again.
    /// </summary>
    public static SpeedSwitch? Settle(SpeedSchedule schedule, SpeedSwitch? choice, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (choice is null || !schedule.IsOn)
        {
            return choice;
        }

        if (choice.At > now)
        {
            return choice with { At = now };
        }

        return schedule.NextChange(choice.At, zone) <= now ? null : choice;
    }

    /// <summary>The user's choice after they switch by hand; null when that is what the schedule wants anyway.</summary>
    public static SpeedSwitch? Toggle(SpeedSchedule schedule, SpeedSwitch? choice, DateTimeOffset now, TimeZoneInfo zone)
    {
        bool on = !IsOn(schedule, choice, now, zone);
        return on == schedule.Covers(now, zone) ? null : new SpeedSwitch(on, now);
    }

    /// <summary>When the limits next go on or off by themselves; null when they do not.</summary>
    public static DateTimeOffset? NextChange(SpeedSchedule schedule, SpeedSwitch? choice, DateTimeOffset now, TimeZoneInfo zone)
    {
        DateTimeOffset? next = schedule.NextChange(now, zone);
        // A choice against the schedule: at the next change the schedule only catches up with it.
        return next is { } catchesUp && IsOn(schedule, choice, now, zone) != schedule.Covers(now, zone)
            ? schedule.NextChange(catchesUp, zone)
            : next;
    }
}
