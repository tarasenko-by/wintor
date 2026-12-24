namespace Wintor.Core;

/// <summary>
/// Runs a callback that native code invokes (a DispatcherQueue callback or a timer tick). An exception leaving one ends
/// the process on the spot: neither Application.UnhandledException nor AppDomain.UnhandledException is raised, so the
/// decision and the log entry have to be made here.
/// </summary>
public static class CallbackGuard
{
    /// <summary>
    /// A call into another process that went away (<see cref="RemoteFailure"/>) is logged and the callback given up.
    /// Anything else is a bug: logged, then thrown on, and the app ends as it would have.
    /// </summary>
    public static void Run(string area, Action callback, Action<string, string, Exception> log)
    {
        try
        {
            callback();
        }
        catch (Exception ex) when (Survives(area, ex, log))
        {
        }
    }

    private static bool Survives(string area, Exception exception, Action<string, string, Exception> log)
    {
        bool survives = RemoteFailure.IsPeerGone(exception);
        log(area, survives ? "Kept running after a failed call into another process" : "Closing after an error", exception);
        return survives;
    }
}
