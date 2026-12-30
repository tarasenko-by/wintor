using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>What is wrong with the IP filter.</summary>
public enum IpFilterProblem
{
    None,

    /// <summary>The filter is off, and the file chosen for it cannot be read.</summary>
    NotTurnedOn,

    /// <summary>A new file cannot be read; the previous list still applies.</summary>
    NotUpdated,

    /// <summary>
    /// The filter is on, but its list is lost: torrents connect to nobody until the user decides
    /// (<see cref="AppSettings.ToEngineOptions"/>).
    /// </summary>
    NotLoaded,
}

/// <summary>
/// The list of addresses torrents do not connect to (Settings → Connection). Large lists are read off the UI thread.
/// Lives on the UI thread.
/// </summary>
public sealed class IpFilterService(AppSettings settings, ITorrentEngine engine)
{
    private readonly IpFilterFile _file = new(settings.DataDirectory);

    /// <summary>Raised when anything below changed.</summary>
    public event Action? Changed;

    public bool IsOn => settings.IpFilterIsOn;

    public bool HasFile => settings.IpFilterFile.Length > 0;

    public bool IsLoading { get; private set; }

    public IpFilterProblem Problem { get; private set; }

    /// <summary>Lines of the list in use; null while there is none.</summary>
    public (int Loaded, int Skipped)? Lines { get; private set; }

    /// <summary>At launch. Until it is done the engine blocks everyone.</summary>
    public async Task StartAsync()
    {
        if (IsOn)
        {
            await LoadAsync(ReadAgain, IpFilterProblem.NotLoaded);
        }
    }

    /// <summary>Turns the filter on with the file chosen before.</summary>
    public Task TurnOnAsync() => IsOn ? Task.CompletedTask : LoadAsync(ReadAgain, IpFilterProblem.NotTurnedOn);

    public void TurnOff()
    {
        settings.IpFilterIsOn = false;
        settings.IpFilter = null;
        settings.Save();
        Lines = null;
        Problem = IpFilterProblem.None;
        _ = ApplyAsync();
        Changed?.Invoke();
    }

    /// <summary>Uses another file, or with null the same one as it is now.</summary>
    public Task ImportAsync(string? path)
    {
        string source = path ?? settings.IpFilterFile;
        IpFilterProblem failure = !IsOn ? IpFilterProblem.NotTurnedOn
            : settings.IpFilter is null ? IpFilterProblem.NotLoaded
            : IpFilterProblem.NotUpdated;
        return LoadAsync(() => _file.Import(source), failure, source);
    }

    /// <summary>Wintor's copy; should it be damaged, the original may still be there.</summary>
    private IpFilterResult ReadAgain()
    {
        try
        {
            return _file.Load();
        }
        catch (Exception ex) when (IsUnreadable(ex) && HasFile)
        {
            return _file.Import(settings.IpFilterFile);
        }
    }

    private async Task LoadAsync(Func<IpFilterResult> read, IpFilterProblem failure, string? source = null)
    {
        if (IsLoading)
        {
            return;
        }

        IsLoading = true;
        Changed?.Invoke();
        try
        {
            IpFilterResult result = await Task.Run(read);
            settings.IpFilter = result.Filter;
            settings.IpFilterIsOn = true;
            settings.IpFilterFile = source ?? settings.IpFilterFile;
            settings.Save();
            Lines = (result.Loaded, result.Skipped);
            Problem = IpFilterProblem.None;
            await ApplyAsync();
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            Problem = failure;
            Log.Write("ip filter", "Could not read the list", ex);
        }
        finally
        {
            IsLoading = false;
            Changed?.Invoke();
        }
    }

    private static bool IsUnreadable(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException;

    private async Task ApplyAsync()
    {
        try
        {
            await engine.ApplyOptionsAsync(settings.ToEngineOptions());
        }
        catch (Exception ex)
        {
            // The filter itself is set before anything in there can fail.
            Log.Write("ip filter", "Could not apply the engine options", ex);
        }
    }
}
