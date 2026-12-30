using System.Net.NetworkInformation;
using Wintor.Core;
using Wintor.Core.Feeds;

namespace Wintor.App.Services;

/// <summary>
/// Runs the feeds (<see cref="FeedService"/>) for as long as Wintor runs: reads them at launch, checks them once the
/// engine is there, tries again when the network comes back, and stops before the engine goes. Lives on the UI thread.
/// </summary>
public sealed class FeedHost
{
    // Some PCs report changes of their network all the time; a site that is really down must not be asked every time.
    private static readonly TimeSpan RestoreAtMostEvery = TimeSpan.FromMinutes(1);

    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<Task> _running = [];
    private readonly UiTimer _networkTimer;
    private long _lastRestored = Environment.TickCount64 - (long)RestoreAtMostEvery.TotalMilliseconds;

    public FeedHost(FeedService feeds, INetworkHttp http, IFeedTarget target)
    {
        Feeds = feeds;
        http.Restored += feeds.OnNetworkRestored;
        if (target is FeedTarget app)
        {
            feeds.AddingFinished += app.FinishBatch;
        }

        // The torrents' network says when a VPN or proxy is back, but not when plain Wi-Fi is.
        _networkTimer = new UiTimer("feeds", TimeSpan.FromSeconds(5), OnNetworkTimer);
        NetworkChange.NetworkAddressChanged += (_, _) => UiThread.Post("feeds", _networkTimer.Start);

        // Off the UI thread: the history may be long.
        Loading = Task.Run(async () =>
        {
            FeedLoadResult result = feeds.Load();
            if (Demo.IsOn)
            {
                await DemoFeeds.PrepareAsync(feeds, _stop.Token);
            }

            return result;
        });
    }

    public FeedService Feeds { get; }

    /// <summary>Reading the saved feeds; anything but <see cref="FeedLoadResult.Ok"/> is for the user to know.</summary>
    public Task<FeedLoadResult> Loading { get; }

    /// <summary>Once the engine has loaded its torrents: adding before that would lose them.</summary>
    public async Task StartAsync()
    {
        await Loading;
        if (!UiThread.IsClosing)
        {
            _ = RunAsync(Feeds.RunAsync);
        }
    }

    /// <summary>
    /// Work on the feeds, off the UI thread, that ends when Wintor quits. Its errors are logged by type: their text may
    /// quote an address with the user's key.
    /// </summary>
    /// <returns>False if it failed, for instance because the disk is full.</returns>
    public async Task<bool> RunAsync(Func<CancellationToken, Task> work)
    {
        if (_stop.IsCancellationRequested)
        {
            return true;
        }

        Task task = Task.Run(() => work(_stop.Token));
        _running.Add(task);
        try
        {
            await task;
            return true;
        }
        catch (OperationCanceledException)
        {
            return true;
        }
        catch (Exception e)
        {
            Log.Write("feeds", $"Work on the feeds failed: {e.GetType().Name} {RemoteFailure.Describe(e.HResult)}");
            return false;
        }
        finally
        {
            _running.Remove(task);
        }
    }

    /// <summary>Quitting: a torrent being added is finished and remembered, the rest waits for the next start.</summary>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await Task.WhenAll(_running).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception)
        {
            // Cancelled, as asked, or reported in RunAsync.
        }
    }

    private void OnNetworkTimer()
    {
        if (TimeSpan.FromMilliseconds(Environment.TickCount64 - _lastRestored) < RestoreAtMostEvery)
        {
            return; // the next tick looks again
        }

        _networkTimer.Stop();
        _lastRestored = Environment.TickCount64;
        _ = Task.Run(Feeds.OnNetworkRestored);
    }
}
