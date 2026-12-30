namespace Wintor.Core.Tests;

public class SpeedScheduleTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");

    private static readonly SpeedSchedule Day = new(true, new TimeOnly(9, 0), new TimeOnly(18, 0), Weekdays.All);
    private static readonly SpeedSchedule Night = new(true, new TimeOnly(22, 0), new TimeOnly(6, 0), Weekdays.All);

    // June 1, 2026 is a Monday.
    private static DateTimeOffset June(int day, int hour, int minute = 0) => new(2026, 6, day, hour, minute, 0, TimeSpan.Zero);

    private static DateTimeOffset At(string utc) => DateTimeOffset.Parse(utc + "Z", System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData(8, 59, false)]
    [InlineData(9, 0, true)]
    [InlineData(17, 59, true)]
    [InlineData(18, 0, false)]
    public void Covers_from_the_start_up_to_the_end(int hour, int minute, bool expected) =>
        Assert.Equal(expected, Day.Covers(June(1, hour, minute), Utc));

    [Fact]
    public void Off_or_without_days_covers_nothing()
    {
        foreach (SpeedSchedule schedule in new[] { Day with { IsOn = false }, Day with { Days = Weekdays.None } })
        {
            Assert.False(schedule.Covers(June(1, 12), Utc));
            Assert.Null(schedule.NextChange(June(1, 12), Utc));
        }
    }

    [Fact]
    public void Past_midnight_belongs_to_the_day_it_started()
    {
        SpeedSchedule friday = Night with { Days = Weekdays.Friday };
        Assert.False(friday.Covers(June(5, 3), Utc)); // the night from Thursday
        Assert.True(friday.Covers(June(5, 23), Utc));
        Assert.True(friday.Covers(June(6, 5, 59), Utc)); // Saturday morning
        Assert.False(friday.Covers(June(6, 6), Utc));
        Assert.False(friday.Covers(June(6, 23), Utc));
    }

    [Fact]
    public void Same_start_and_end_is_a_whole_day()
    {
        SpeedSchedule sunday = new(true, new TimeOnly(8, 0), new TimeOnly(8, 0), Weekdays.Sunday);
        Assert.False(sunday.Covers(June(7, 7, 59), Utc));
        Assert.True(sunday.Covers(June(8, 7, 59), Utc));
        Assert.False(sunday.Covers(June(8, 8), Utc));

        // Every day: it never ends, so there is no next change.
        Assert.Null((sunday with { Days = Weekdays.All }).NextChange(June(3, 12), Utc));
    }

    [Fact]
    public void Next_change_is_the_end_then_the_next_start()
    {
        Assert.Equal(June(1, 18), Day.NextChange(June(1, 12), Utc));
        Assert.Equal(June(2, 9), Day.NextChange(June(1, 18), Utc));
        SpeedSchedule monday = Day with { Days = Weekdays.Monday };
        Assert.Equal(June(8, 9), monday.NextChange(June(1, 18), Utc));
    }

    [Theory]
    [InlineData(DayOfWeek.Monday, Weekdays.Monday)]
    [InlineData(DayOfWeek.Saturday, Weekdays.Saturday)]
    [InlineData(DayOfWeek.Sunday, Weekdays.Sunday)]
    public void Days_map_to_flags(DayOfWeek day, Weekdays flag) => Assert.Equal(flag, SpeedSchedule.ToFlag(day));

    // Berlin, March 29, 2026: 02:00 becomes 03:00 (01:00 UTC).
    [Fact]
    public void Spring_a_skipped_start_is_the_jump_and_the_night_is_an_hour_shorter()
    {
        SpeedSchedule early = new(true, new TimeOnly(2, 30), new TimeOnly(5, 0), Weekdays.All);
        Assert.False(early.Covers(At("2026-03-29 00:59"), Berlin));
        Assert.True(early.Covers(At("2026-03-29 01:00"), Berlin));
        Assert.Equal(At("2026-03-29 03:00"), early.NextChange(At("2026-03-29 01:00"), Berlin));

        // 22:00–06:00: from 21:00 UTC to 04:00 UTC, seven hours.
        Assert.Equal(At("2026-03-28 21:00"), Night.NextChange(At("2026-03-28 12:00"), Berlin));
        Assert.Equal(At("2026-03-29 04:00"), Night.NextChange(At("2026-03-28 21:00"), Berlin));

        // A period entirely inside the skipped hour does not happen that day.
        SpeedSchedule skipped = new(true, new TimeOnly(2, 10), new TimeOnly(2, 50), Weekdays.Sunday);
        Assert.Equal(At("2026-04-05 00:10"), skipped.NextChange(At("2026-03-28 12:00"), Berlin));
    }

    // Berlin, October 25, 2026: 03:00 becomes 02:00 (01:00 UTC), so 02:00–03:00 comes twice.
    [Fact]
    public void Autumn_a_period_ending_in_the_repeated_hour_does_not_start_again()
    {
        SpeedSchedule early = new(true, new TimeOnly(1, 0), new TimeOnly(2, 30), Weekdays.All);
        Assert.True(early.Covers(At("2026-10-25 00:29"), Berlin)); // 02:29, the first time
        Assert.False(early.Covers(At("2026-10-25 00:30"), Berlin));
        Assert.False(early.Covers(At("2026-10-25 01:10"), Berlin)); // 02:10 again
        Assert.Equal(At("2026-10-26 00:00"), early.NextChange(At("2026-10-25 00:30"), Berlin));
    }

    [Fact]
    public void Follows_the_time_zone_the_pc_is_in()
    {
        DateTimeOffset moment = June(1, 1); // 03:00 in Berlin, 10:00 in Tokyo
        Assert.False(Day.Covers(moment, Berlin));
        Assert.True(Day.Covers(moment, Tokyo));
    }
}

/// <summary>The clock is a value here, so "the next morning" or "after a trip" is just another call.</summary>
public class AlternativeLimitsTests
{
    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static readonly SpeedSchedule Day = new(true, new TimeOnly(9, 0), new TimeOnly(18, 0), Weekdays.All);
    private static readonly SpeedSchedule Off = Day with { IsOn = false };

    private static DateTimeOffset June(int day, int hour, int minute = 0) => new(2026, 6, day, hour, minute, 0, TimeSpan.Zero);

    [Fact]
    public void Without_a_schedule_a_choice_stays_until_changed()
    {
        SpeedSwitch? on = AlternativeLimits.Toggle(Off, null, June(1, 12), Utc);
        Assert.True(AlternativeLimits.IsOn(Off, on, June(1, 12), Utc));
        Assert.True(AlternativeLimits.IsOn(Off, on, June(30, 3), Utc));
        Assert.Null(AlternativeLimits.NextChange(Off, on, June(1, 12), Utc));
        Assert.Null(AlternativeLimits.Toggle(Off, on, June(30, 3), Utc));
    }

    [Fact]
    public void Turned_off_during_the_period_comes_back_with_the_next_one()
    {
        SpeedSwitch? off = AlternativeLimits.Toggle(Day, null, June(1, 12), Utc);
        Assert.False(AlternativeLimits.IsOn(Day, off, June(1, 12), Utc));
        Assert.False(AlternativeLimits.IsOn(Day, off, June(1, 17, 59), Utc));
        Assert.False(AlternativeLimits.IsOn(Day, off, June(2, 8, 59), Utc));
        Assert.True(AlternativeLimits.IsOn(Day, off, June(2, 9), Utc));
        Assert.Equal(June(2, 9), AlternativeLimits.NextChange(Day, off, June(1, 12), Utc));
    }

    [Fact]
    public void Turned_on_early_runs_into_the_period_and_ends_with_it()
    {
        SpeedSwitch? on = AlternativeLimits.Toggle(Day, null, June(1, 7), Utc);
        Assert.True(AlternativeLimits.IsOn(Day, on, June(1, 8), Utc));
        Assert.True(AlternativeLimits.IsOn(Day, on, June(1, 12), Utc));
        Assert.False(AlternativeLimits.IsOn(Day, on, June(1, 18), Utc));
        Assert.Equal(June(1, 18), AlternativeLimits.NextChange(Day, on, June(1, 7), Utc));
    }

    [Fact]
    public void Switching_back_returns_to_the_schedule()
    {
        SpeedSwitch? off = AlternativeLimits.Toggle(Day, null, June(1, 12), Utc);
        Assert.Null(AlternativeLimits.Toggle(Day, off, June(1, 13), Utc));
    }

    [Fact]
    public void Asleep_through_the_end_of_the_choice_and_awake_in_the_same_part_of_the_day()
    {
        // Turned off on Monday noon, the lid opens again on Tuesday noon: the choice was for Monday.
        SpeedSwitch? off = AlternativeLimits.Toggle(Day, null, June(1, 12), Utc);
        Assert.Null(AlternativeLimits.Settle(Day, off, June(2, 12), Utc));
        Assert.True(AlternativeLimits.IsOn(Day, off, June(2, 12), Utc));
    }

    [Fact]
    public void A_clock_set_back_does_not_freeze_the_choice()
    {
        SpeedSwitch? off = AlternativeLimits.Toggle(Day, null, June(20, 12), Utc);
        SpeedSwitch? settled = AlternativeLimits.Settle(Day, off, June(1, 12), Utc);
        Assert.Equal(new SpeedSwitch(false, June(1, 12)), settled);
        Assert.True(AlternativeLimits.IsOn(Day, settled, June(2, 12), Utc));
    }

    [Fact]
    public void A_choice_survives_a_trip_until_the_schedule_changes_there()
    {
        // Turned on at 07:00 UTC; in Tokyo that was 16:00, inside the period, which ends at 18:00 there (09:00 UTC).
        TimeZoneInfo tokyo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Tokyo");
        SpeedSwitch? on = AlternativeLimits.Toggle(Day, null, June(1, 7), Utc);
        Assert.True(AlternativeLimits.IsOn(Day, on, June(1, 8), tokyo));
        Assert.False(AlternativeLimits.IsOn(Day, on, June(1, 9), tokyo));
    }
}
