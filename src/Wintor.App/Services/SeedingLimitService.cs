using Wintor.App.ViewModels;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// The general seeding limit from Settings. The engine hears of a change only once the user has stopped changing it: on
/// the way to 3, a limit of 1 would already stop torrents.
/// </summary>
public sealed class SeedingLimitService
{
    private readonly AppSettings _settings;
    private readonly ITorrentEngine _engine;
    private readonly TorrentsViewModel _torrents;
    private readonly UiTimer _timer;

    public SeedingLimitService(AppSettings settings, ITorrentEngine engine, TorrentsViewModel torrents)
    {
        _settings = settings;
        _engine = engine;
        _torrents = torrents;
        _timer = new UiTimer("seedinglimit", TimeSpan.FromSeconds(1.5), Apply);
    }

    /// <summary>0 means no limit.</summary>
    public void Set(double ratio, double hours)
    {
        _settings.SeedingRatio = ratio;
        _settings.SeedingHours = hours;
        _settings.Save();
        _timer.Stop();
        _timer.Start();
    }

    /// <summary>"ratio 2", "3d 0h" or "ratio 2 or 3d 0h"; null when there is no limit.</summary>
    public static string? Describe(SeedingLimit limit)
    {
        string? ratio = DescribeRatio(limit);
        string? time = DescribeTime(limit);
        return ratio is not null && time is not null ? Strings.Format("Info_LimitEither", ratio, time) : ratio ?? time;
    }

    public static string? DescribeRatio(SeedingLimit limit) =>
        limit.Ratio is { } ratio ? Strings.Format("Info_LimitRatio", ratio.ToString("0.##")) : null;

    public static string? DescribeTime(SeedingLimit limit) => limit.Time is { } time ? Formatting.Duration(time) : null;

    private void Apply()
    {
        _timer.Stop();
        _ = ApplyAsync();
    }

    private async Task ApplyAsync()
    {
        try
        {
            // While the engine starts, it has yet to read what was seeded so far.
            await _torrents.InitializeAsync();
            await _engine.SetGeneralSeedingLimitAsync(_settings.SeedingLimit);
        }
        catch (Exception ex)
        {
            Log.Write("seedinglimit", "Could not apply the seeding limit", ex);
        }
    }
}
