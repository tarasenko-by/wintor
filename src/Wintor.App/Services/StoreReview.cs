using Windows.ApplicationModel;
using Windows.Services.Store;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// The one-time Microsoft Store "Rate and review" question (Core/ReviewPrompt decides when). It is the system dialog,
/// never one of Wintor's own, and only in the build installed from the Store: a developer or sideloaded package has
/// no Store listing to rate, and the demo and the UI tests must not be interrupted by it.
/// </summary>
public sealed class StoreReview(AppSettings settings)
{
    /// <summary>The Store page's "Ratings and reviews" (Settings → About → Rate Wintor).</summary>
    public static readonly Uri ReviewUri = new($"ms-windows-store://review/?ProductId={ViewModels.SettingsViewModel.StoreProductId}");

    private static readonly bool IsStoreBuild = DetectStoreBuild();

    private bool _asking;

    /// <summary>Saves the first-launch date that <see cref="AppSettings.Load"/> filled in for a new or older install.</summary>
    public void Start()
    {
        if (!Demo.IsOn)
        {
            settings.Save();
        }
    }

    /// <summary>Counts a torrent that just finished and asks for a rating when the time has come.</summary>
    public async void OnTorrentCompleted(IntPtr hwnd, bool windowInForeground)
    {
        if (Demo.IsOn)
        {
            return; // the demo's settings are thrown away on the next run anyway
        }

        settings.CompletedTorrents++;
        bool ask = IsStoreBuild && !_asking && ReviewPrompt.ShouldAsk(settings.ReviewPromptShown,
            settings.CompletedTorrents, settings.FirstLaunch, DateTimeOffset.Now, windowInForeground);
        if (ask)
        {
            // Stored before the dialog opens: quitting with it open, or a Store error, must not bring it back.
            settings.ReviewPromptShown = true;
        }

        settings.Save();
        if (!ask)
        {
            return;
        }

        _asking = true;
        try
        {
            StoreContext context = StoreContext.GetDefault();
            WinRT.Interop.InitializeWithWindow.Initialize(context, hwnd);
            await context.RequestRateAndReviewAppAsync();
        }
        catch (Exception ex)
        {
            // No Store, no network, an account problem, the Store broker not answering: the question is a courtesy
            // and fails without a word to the user (it was marked as asked, so it does not come back).
            Log.Write("store", "The rating question did not open", ex);
        }
        finally
        {
            _asking = false;
        }
    }

    private static bool DetectStoreBuild()
    {
        try
        {
            return Package.Current.SignatureKind == PackageSignatureKind.Store;
        }
        catch (InvalidOperationException)
        {
            return false; // unpackaged
        }
    }
}
