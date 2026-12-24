using Microsoft.UI.Dispatching;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// The way onto the UI thread. Use <see cref="Post"/> and <see cref="UiTimer"/> instead of DispatcherQueue.TryEnqueue
/// and the timers of WinUI: an exception leaving one of those callbacks ends the process without a trace
/// (see <see cref="CallbackGuard"/>), and one that runs while the app closes finds the window gone.
/// </summary>
public static class UiThread
{
    private static DispatcherQueue? _queue;
    private static volatile bool _isClosing;

    /// <summary>Wintor is quitting: callbacks still on their way are dropped.</summary>
    public static bool IsClosing => _isClosing;

    /// <summary>Raised once on the UI thread by <see cref="BeginClosing"/>.</summary>
    public static event Action? Closing;

    /// <summary>On the UI thread, before anything posts to it.</summary>
    public static void Initialize() => _queue = DispatcherQueue.GetForCurrentThread();

    /// <summary>On the UI thread, first thing when quitting: the timers stop, for good.</summary>
    public static void BeginClosing()
    {
        if (!_isClosing)
        {
            _isClosing = true;
            Closing?.Invoke();
        }
    }

    /// <summary>Runs <paramref name="callback"/> on the UI thread, later. From any thread.</summary>
    public static void Post(string area, Action callback, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal)
    {
        if (!_isClosing)
        {
            _queue?.TryEnqueue(priority, () => Run(area, callback));
        }
    }

    internal static void Run(string area, Action callback)
    {
        if (!_isClosing)
        {
            CallbackGuard.Run(area, callback, Log.Write);
        }
    }
}

/// <summary>A repeating timer on the UI thread that stops by itself when Wintor quits. Create it on the UI thread.</summary>
public sealed class UiTimer : IDisposable
{
    private readonly DispatcherQueueTimer _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
    private readonly string _area;
    private readonly Action _tick;
    private bool _disposed;

    public UiTimer(string area, TimeSpan interval, Action tick)
    {
        _area = area;
        _tick = tick;
        _timer.Interval = interval;
        _timer.Tick += OnTick;
        UiThread.Closing += Dispose;
    }

    public void Start()
    {
        if (!_disposed && !UiThread.IsClosing)
        {
            _timer.Start();
        }
    }

    public void Stop() => _timer.Stop();

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            UiThread.Closing -= Dispose;
            _timer.Stop();
            _timer.Tick -= OnTick;
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args) => UiThread.Run(_area, _tick);
}
