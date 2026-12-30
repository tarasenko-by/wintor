using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Windows.Storage;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core;
using Wintor.Core.Feeds;
using Wintor.Engine.MonoTorrent;
using Wintor.Engine.MonoTorrent.Network;

namespace Wintor.App;

public partial class App : Application
{
    /// <summary>The main application window (for dialogs, pickers and interop).</summary>
    public static MainWindow Window { get; private set; } = null!;

    /// <summary>The native window handle, needed by file and folder pickers.</summary>
    public static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(Window);

    public static IServiceProvider Services { get; private set; } = null!;

    public App()
    {
        InitializeComponent();
        UiThread.Initialize();
        UnhandledException += OnUnhandledException;
    }

    /// <summary>
    /// Last resort for an error no one caught in a XAML event or an async method on the UI thread (callbacks of the
    /// dispatcher queue and its timers never get here: <see cref="UiThread"/> guards those). A call into another process
    /// that went away (see <see cref="RemoteFailure"/>) leaves Wintor's own state intact, so Wintor keeps running and
    /// logs it; anything else is a bug, logged and left to end the app as before.
    /// </summary>
    private static void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        bool survive = RemoteFailure.IsPeerGone(e.Exception) || RemoteFailure.IsPeerGone(e.Exception?.HResult ?? 0);
        Log.Write("unhandled", (survive ? "Kept running after a failed call into another process: " : "Closing after an error: ")
            + e.Message, e.Exception);
        e.Handled = survive;
    }

    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        Services = ConfigureServices();

        var notifications = Services.GetRequiredService<NotificationService>();
        notifications.Register();
        notifications.Invoked += (action, path) => UiThread.Post("notifications", () => OnNotification(action, path));

        ActivationRequest? activation = ActivationRequest.Read(AppInstance.GetCurrent().GetActivatedEventArgs(), "first");
        if (activation?.IsQuit == true)
        {
            UiThread.BeginClosing(); // there is no window to post to
            Exit(); // nothing was running
            return;
        }

        var settings = Services.GetRequiredService<AppSettings>();
        bool startHidden = activation?.Kind == ExtendedActivationKind.StartupTask && settings.CloseToTray;

        Window = new MainWindow();
        _ = StartAsync();
#if DEBUG
        startHidden |= FaultInjection.IsOn;
#endif
        if (!startHidden)
        {
            Window.Activate();
        }

        if (activation is not null)
        {
            Route(activation);
        }

#if DEBUG
        FaultInjection.Start();
#endif
    }

    private static async Task StartAsync()
    {
        // Side by side: a long list must not hold up the window. The engine blocks everyone until it is there.
        _ = Services.GetRequiredService<IpFilterService>().StartAsync();
        await Services.GetRequiredService<TorrentsViewModel>().InitializeAsync();
        Services.GetRequiredService<WatchFolderService>().Start();
        await Services.GetRequiredService<FeedHost>().StartAsync();
    }

    /// <summary>
    /// A second launch redirected here, on a background thread. The arguments are read now, before returning: the
    /// launching process waits only until this handler is done, then exits, and its arguments go with it.
    /// </summary>
    public static void OnRedirected(AppActivationArguments arguments)
    {
        ActivationRequest? activation = ActivationRequest.Read(arguments, "redirected");
        UiThread.Post("activation", () =>
        {
            if (activation?.IsQuit == true)
            {
                Window.Exit();
                return;
            }

            // Unreadable (null): the user still asked for Wintor, so it comes to the front.
            Window.ShowAndActivate();
            if (activation is not null)
            {
                Route(activation);
            }
        });
    }

    private static void Route(ActivationRequest activation)
    {
        Log.Action("launch: " + activation.Kind);
        var torrents = Services.GetRequiredService<TorrentsViewModel>();
        switch (activation.Kind)
        {
            case ExtendedActivationKind.File:
                foreach (string path in activation.TorrentFiles)
                {
                    torrents.RequestAdd(AddRequest.File(path));
                }

                Window.ShowTorrents();
                break;
            case ExtendedActivationKind.Protocol:
                if (activation.MagnetLink is { } link)
                {
                    torrents.RequestAdd(AddRequest.Magnet(link));
                }

                Window.ShowTorrents();
                break;
            case ExtendedActivationKind.AppNotification when activation.NotificationArguments is { } arguments:
                Services.GetRequiredService<NotificationService>().HandleActivation(arguments);
                break;
        }
    }

    private static void OnNotification(string action, string? path)
    {
        Log.Action("notification clicked");
        if (action == NotificationService.ActionOpenFolder && path is not null)
        {
            Shell.OpenFolder(path);
            return;
        }

        Window.ShowAndActivate();
    }

    private static ServiceProvider ConfigureServices()
    {
        // Packaged apps get a private folder that Windows removes on uninstall.
        string dataDirectory = ApplicationData.Current.LocalFolder.Path;
        DemoEngine? demo = Demo.IsOn ? new DemoEngine() : null;
        AppSettings settings = demo is null ? AppSettings.Load(dataDirectory) : Demo.CreateSettings(dataDirectory, demo);

        settings.ProxyPassword = settings.ProxyHost.Length > 0 ? ProxyPassword.Load() : "";

        var history = new SpeedHistory();
        demo?.Prefill(history);

        DemoFeeds? demoFeeds = demo is null ? null : new DemoFeeds();

        return new ServiceCollection()
            .AddSingleton(settings)
            .AddSingleton<ITorrentEngine>(_ => demo ?? (ITorrentEngine)new MonoTorrentEngine(settings.ToEngineOptions())
            {
                Log = (message, exception) => Log.Write("network", message, exception),
            })
            .AddSingleton<INetworkAdapterList>(_ => demo is null ? new NetworkAdapterList() : new DemoAdapters())
            .AddSingleton<IpFilterService>()
            .AddSingleton<ConnectionService>()
            .AddSingleton<ITorrentCreator, MonoTorrentCreator>()
            .AddSingleton<NotificationService>()
            .AddSingleton<StoreReview>()
            .AddSingleton(history)
            .AddSingleton<TorrentsViewModel>()
            .AddSingleton<WhenDoneService>()
            .AddSingleton<SpeedLimitsService>()
            .AddSingleton<SeedingLimitService>()
            .AddSingleton<KeepAwakeService>()
            .AddSingleton<WatchFolderService>()
            .AddSingleton<INetworkHttp>(s => demoFeeds ?? (INetworkHttp)new EngineHttp((MonoTorrentEngine)s.GetRequiredService<ITorrentEngine>()))
            .AddSingleton<FeedTarget>()
            .AddSingleton<IFeedTarget>(s => demoFeeds ?? (IFeedTarget)s.GetRequiredService<FeedTarget>())
            .AddSingleton(s => new FeedService(
                new FeedStore(Path.Combine(settings.DataDirectory, "feeds")),
                new FeedDownloader(s.GetRequiredService<INetworkHttp>().GetClient),
                s.GetRequiredService<IFeedTarget>(),
                log: message => Log.Write("feeds", message)))
            .AddSingleton<FeedHost>()
            .AddSingleton<FeedsViewModel>()
            .AddTransient<TorrentDetailsViewModel>()
            .AddTransient<SettingsViewModel>()
            .BuildServiceProvider();
    }
}
