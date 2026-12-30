namespace Wintor.Core.Feeds;

/// <summary>When to check a feed next.</summary>
public static class FeedSchedule
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(30);

    /// <summary>What a user may choose at most often: sites ban readers that come more often than that.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromMinutes(10);

    public static readonly TimeSpan MaxInterval = TimeSpan.FromDays(1);

    // A feed may ask to be checked rarely, but a mistaken "once a month" must not stop it.
    private static readonly TimeSpan MaxTimeToLive = TimeSpan.FromHours(6);

    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(12);

    // Only a safety net: FeedService.OnNetworkRestored checks at once.
    private static readonly TimeSpan NetworkClosedDelay = TimeSpan.FromMinutes(5);

    /// <param name="interval">The user's choice for this feed; null follows the feed's own wish.</param>
    /// <param name="timeToLive">The feed's wish.</param>
    public static TimeSpan GetInterval(TimeSpan? interval, TimeSpan? timeToLive)
    {
        if (interval is { } chosen)
        {
            return Clamp(chosen, MinInterval, MaxInterval);
        }

        return Clamp(timeToLive ?? DefaultInterval, DefaultInterval, MaxTimeToLive);
    }

    /// <param name="failures">Failures in a row; 0 after a success.</param>
    /// <param name="roll">A random number from 0 to 1. Adds up to a tenth, so that feeds do not all come at once and
    /// many Wintors do not hit a site at the same minute. Never makes a check earlier.</param>
    public static TimeSpan GetDelay(TimeSpan interval, int failures, FeedFailure failure, TimeSpan? retryAfter, double roll)
    {
        if (failure == FeedFailure.NetworkClosed)
        {
            return NetworkClosedDelay;
        }

        TimeSpan delay = interval;
        if (failures > 1)
        {
            // Twice as long after every further failure.
            TimeSpan limit = interval > MaxBackoff ? interval : MaxBackoff;
            delay = TimeSpan.FromTicks((long)Math.Min(interval.Ticks * Math.Pow(2, Math.Min(failures - 1, 16)), limit.Ticks));
        }

        if (retryAfter is { } asked)
        {
            asked = Clamp(asked, TimeSpan.Zero, MaxInterval);
            delay = asked > delay ? asked : delay;
        }

        return delay * (1 + (Math.Clamp(roll, 0, 1) * 0.1));
    }

    private static TimeSpan Clamp(TimeSpan value, TimeSpan min, TimeSpan max) => value < min ? min : value > max ? max : value;
}
