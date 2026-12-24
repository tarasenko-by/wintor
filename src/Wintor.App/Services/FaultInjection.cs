#if DEBUG
using System.Runtime.InteropServices;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// "wintor --demo --fault=enqueue:800706BA" (Debug builds only; not compiled into a release): throws that HRESULT where
/// a real failure would come from, to check what the app survives and what the diagnostic log says. The window stays
/// hidden, so a check does not disturb anyone. Places: enqueue, timer, asyncvoid, thread, task, failfast, closing (the
/// last two ignore the code).
/// </summary>
public static class FaultInjection
{
    private const string Option = "--fault=";
    private static UiTimer? _timer; // kept alive until it ticks

    private static string? Requested => Environment.GetCommandLineArgs()
        .FirstOrDefault(a => a.StartsWith(Option, StringComparison.Ordinal))?[Option.Length..];

    public static bool IsOn => Requested is not null;

    public static void Start()
    {
        if (Requested?.Split(':') is not [var place, var code])
        {
            return;
        }

        int hresult = unchecked((int)Convert.ToUInt32(code, 16));
        switch (place)
        {
            case "enqueue":
                UiThread.Post("fault", () => Throw(hresult));
                break;
            case "timer":
                _timer = new UiTimer("fault", TimeSpan.FromMilliseconds(200), () => Throw(hresult));
                _timer.Start();
                break;
            case "asyncvoid":
                ThrowLater(hresult);
                break;
            case "failfast":
                Environment.FailFast("Injected fault"); // no handler runs: only the next start can tell
                break;
            case "closing":
                // Ticks as fast as they go while Wintor quits, so that one is due while the queue shuts down.
                _timer = new UiTimer("fault", TimeSpan.FromMilliseconds(1), () => _ = App.Window.AppWindow.Title);
                _timer.Start();
                App.Window.Closed += (_, _) => Log.Write("fault", "The window is closed");
                QuitLater();
                break;
            case "thread":
                new Thread(() => Throw(hresult)).Start();
                break;
            case "task":
                Task.Run(() => Throw(hresult));
                Task.Delay(500).ContinueWith(_ => GC.Collect(), TaskScheduler.Default);
                break;
        }
    }

    private static async void QuitLater()
    {
        await Task.Delay(1000);
        App.Window.Exit();
    }

    private static async void ThrowLater(int hresult)
    {
        await Task.Delay(200);
        Throw(hresult);
    }

    private static void Throw(int hresult) =>
        throw new COMException("Injected fault " + RemoteFailure.Describe(hresult), hresult);
}
#endif
