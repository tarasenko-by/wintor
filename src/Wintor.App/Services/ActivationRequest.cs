using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// What a launch asked for, copied out of its <see cref="AppActivationArguments"/> into plain values.
/// <para>
/// A redirected launch (a .torrent double-click or a magnet link while Wintor runs) hands over arguments that are
/// proxies into the second, launching process — and that process exits as soon as the redirect completes. Read later,
/// on the UI thread, they fail with RPC_S_SERVER_UNAVAILABLE (0x800706BA), and that ended Wintor. So they are read
/// here, at once, in the Activated handler, while the launching process still waits for it.
/// </para>
/// </summary>
public sealed record ActivationRequest(
    ExtendedActivationKind Kind,
    bool IsQuit,
    IReadOnlyList<string> TorrentFiles,
    string? MagnetLink,
    IReadOnlyDictionary<string, string>? NotificationArguments)
{
    /// <summary>Copies the request; null when the launching process is already gone (logged).</summary>
    public static ActivationRequest? Read(AppActivationArguments activation, string source)
    {
        try
        {
            ExtendedActivationKind kind = activation.Kind;
            object data = activation.Data;
            return kind switch
            {
                ExtendedActivationKind.Launch when data is ILaunchActivatedEventArgs launch =>
                    new(kind, LaunchArguments.IsQuit(launch.Arguments), [], null, null),
                ExtendedActivationKind.File when data is IFileActivatedEventArgs file =>
                    new(kind, false, file.Files.Select(f => f.Path).Where(TorrentInput.IsTorrentFile).ToList(), null, null),
                ExtendedActivationKind.Protocol when data is IProtocolActivatedEventArgs protocol =>
                    new(kind, false, [], protocol.Uri?.OriginalString is { } link && TorrentInput.IsMagnetLink(link) ? link : null, null),
                ExtendedActivationKind.AppNotification when data is AppNotificationActivatedEventArgs notification =>
                    new(kind, false, [], null, new Dictionary<string, string>(notification.Arguments)),
                _ => new(kind, false, [], null, null),
            };
        }
        catch (Exception ex) when (RemoteFailure.IsPeerGone(ex))
        {
            // The launch is lost (the user clicks the file or link again), Wintor is not.
            Log.Write("activation", $"Could not read a {source} launch: the launching process is gone", ex);
            return null;
        }
    }
}
