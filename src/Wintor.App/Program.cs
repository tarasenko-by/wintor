using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.Globalization;
using Windows.Storage;
using Wintor.Core;

namespace Wintor.App;

/// <summary>
/// Custom entry point that keeps Wintor single-instance: two engines sharing one state file
/// would overwrite each other's torrent list. A second launch (a .torrent double-click, a magnet
/// link, the Start menu) hands its activation to the running instance and exits.
/// </summary>
public static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        StartLogging();

        // The demo (screenshots) is an instance of its own, so it can run beside the real Wintor.
        Services.Demo.Detect();
        if (FindMainInstance(Services.Demo.IsOn ? "demo" : "main") is not { } mainInstance)
        {
            return 0; // handed over to the running Wintor
        }

        Services.Log.BeginSession(Services.Demo.IsOn ? "demo" : "main");

        // Comes on a background thread; App marshals it to the UI thread.
        mainInstance.Activated += (_, activation) => App.OnRedirected(activation);

        // The interface language must be set before XAML starts: it picks its strings once, at startup. Our settings
        // decide, not the value Windows keeps for the app (that one did not survive reinstalls reliably).
        ApplicationLanguages.PrimaryLanguageOverride = Services.Demo.IsOn
            ? "en-US"
            : Services.AppSettings.Load(ApplicationData.Current.LocalFolder.Path).Language;
        if (Services.Demo.IsOn)
        {
            // Numbers and dates too ("5.78 GB", not the machine's "5,78 GB"): the screenshots are in English.
            CultureInfo.DefaultThreadCurrentCulture = CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.GetCultureInfo("en-US");
            CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        }

        Application.Start(callbackParams =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        Services.Log.EndSession();
        return 0;
    }

    /// <summary>
    /// Registers this process as the main instance, or hands this launch to the running one (null: done, exit).
    /// The running Wintor may be closing at that very moment; the redirect then fails with RPC_S_SERVER_UNAVAILABLE,
    /// and once it is gone this launch becomes the main instance itself instead of crashing.
    /// </summary>
    private static AppInstance? FindMainInstance(string key)
    {
        for (int attempt = 1; ; attempt++)
        {
            AppInstance mainInstance = AppInstance.FindOrRegisterForKey(key);
            if (mainInstance.IsCurrent)
            {
                return mainInstance;
            }

            try
            {
                AppActivationArguments activation = AppInstance.GetCurrent().GetActivatedEventArgs();
                // Redirect off the STA thread so the call cannot deadlock on it.
                Task.Run(() => mainInstance.RedirectActivationToAsync(activation).AsTask()).Wait();
                return null;
            }
            catch (Exception ex) when (RemoteFailure.IsPeerGone(ex) && attempt < 3)
            {
                Services.Log.Write("activation", $"The running Wintor did not take the launch (attempt {attempt})", ex);
                Thread.Sleep(1000); // a closing Wintor saves its torrents first, then gives up the key
            }
            catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
            {
                Services.Log.Write("activation", "The running Wintor did not take the launch; giving up", ex);
                return null;
            }
        }
    }

    /// <summary>The diagnostic log, and a last line in it for errors that end the process or were never observed.</summary>
    private static void StartLogging()
    {
        try
        {
            Services.Log.Initialize(ApplicationData.Current.LocalFolder.Path);
        }
        catch (Exception)
        {
            return; // unpackaged (no package identity): no private folder, no log
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            Services.Log.Write("unhandled", "Closing after an error", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            // .NET does not end the app for these; they are logged so a failed fire-and-forget call is not invisible.
            Services.Log.Write("task", "An error in a background task went unobserved", e.Exception);
            e.SetObserved();
        };
    }
}
