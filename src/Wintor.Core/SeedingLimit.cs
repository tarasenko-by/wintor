namespace Wintor.Core;

/// <summary>Why a torrent no longer seeds.</summary>
public enum SeedingStop
{
    None,
    Ratio,
    Time,
}

/// <summary>
/// When a finished torrent has seeded enough: whichever comes first. The ratio is what was uploaded, divided by the size
/// of what was downloaded; so it also means something for files the user had before. Nothing or 0 is no limit.
/// </summary>
public sealed record SeedingLimit
{
    public static readonly SeedingLimit None = new(null, null);

    public SeedingLimit(double? ratio, TimeSpan? time)
    {
        Ratio = ratio is > 0 and < double.PositiveInfinity ? ratio : null;
        Time = time > TimeSpan.Zero ? time : null;
    }

    public double? Ratio { get; }

    public TimeSpan? Time { get; }

    public bool IsNone => Ratio is null && Time is null;

    public SeedingStop Check(double ratio, TimeSpan time) =>
        ratio >= Ratio ? SeedingStop.Ratio
        : time >= Time ? SeedingStop.Time
        : SeedingStop.None;
}

/// <summary>What a torrent has seeded, over all sessions.</summary>
/// <param name="Uploaded">Bytes sent to others.</param>
/// <param name="Time">How long it was seeding.</param>
/// <param name="OwnLimit">The torrent's own limit; null when it goes by the general one.</param>
/// <param name="Limit">The limit that applies.</param>
/// <param name="Stop">Set while the torrent stands still because of the limit.</param>
public sealed record SeedingInfo(long Uploaded, TimeSpan Time, SeedingLimit? OwnLimit, SeedingLimit Limit, SeedingStop Stop)
{
    public static readonly SeedingInfo Empty = new(0, TimeSpan.Zero, null, SeedingLimit.None, SeedingStop.None);
}
