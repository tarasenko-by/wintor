using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core.Feeds;

namespace Wintor.App.Views;

/// <summary>
/// Adds a feed by its address, or changes one. A new address is tried before the dialog closes, so that a mistake shows
/// right where it can be corrected.
/// </summary>
public sealed partial class FeedDialog : ContentDialog
{
    /// <summary>Null: as often as the feed itself wants.</summary>
    private static readonly TimeSpan?[] Intervals =
    [
        null, TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(30), TimeSpan.FromHours(1), TimeSpan.FromHours(3),
        TimeSpan.FromHours(6), TimeSpan.FromHours(12), TimeSpan.FromDays(1),
    ];

    private readonly FeedsViewModel _feeds;
    private readonly FeedSubscription? _old;
    private readonly CancellationTokenSource _closed = new();

    /// <param name="old">The feed to change; null adds one.</param>
    public FeedDialog(FeedsViewModel feeds, FeedSubscription? old)
    {
        InitializeComponent();
        _feeds = feeds;
        _old = old;
        Title = Strings.Get(old is null ? "FeedDialog_AddTitle" : "FeedDialog_EditTitle");
        PrimaryButtonText = Strings.Get(old is null ? "FeedDialog_Add" : "FeedDialog_Save");
        CloseButtonText = Strings.Get("Cancel");
        if (old is not null)
        {
            NameBox.Visibility = IntervalBox.Visibility = Visibility.Visible;
            NameBox.Text = old.Name;
            AddressBox.Text = old.Address.OriginalString;
            foreach (TimeSpan? interval in Intervals)
            {
                IntervalBox.Items.Add(Strings.Get(interval is { } time ? $"FeedInterval_{(int)time.TotalMinutes}" : "FeedInterval_Auto"));
            }

            IntervalBox.SelectedIndex = Math.Max(Array.IndexOf(Intervals, old.Interval), 0);
        }

        UpdateButton();
        Loaded += (_, _) => (old is null ? AddressBox : NameBox).Focus(FocusState.Programmatic);
    }

    /// <summary>The address that works; null if the user gave up.</summary>
    public Uri? Address { get; private set; }

    /// <summary>What is at a new address.</summary>
    public FeedContent? Found { get; private set; }

    public string FeedName => NameBox.Text.Trim();

    public TimeSpan? Interval => Intervals[Math.Max(IntervalBox.SelectedIndex, 0)];

    private void Box_TextChanged(object sender, TextChangedEventArgs e)
    {
        ErrorBar.IsOpen = false;
        UpdateButton();
    }

    private void UpdateButton() =>
        IsPrimaryButtonEnabled = AddressBox.Text.Trim().Length > 0 && (_old is null || FeedName.Length > 0);

    private async void Primary_Click(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (!FeedAddress.TryParse(AddressBox.Text, out Uri? address))
        {
            args.Cancel = true;
            ShowError(Strings.Get("FeedDialog_NotAnAddress"));
            return;
        }

        if (address == _old?.Address)
        {
            Address = address;
            return;
        }

        // Stays open while the site answers; Cancel works meanwhile.
        args.Cancel = true;
        SetBusy(true);
        try
        {
            Found = await _feeds.FetchAsync(address, _closed.Token);
            Address = address;
            Hide();
        }
        catch (OperationCanceledException)
        {
        }
        catch (FeedException e)
        {
            ShowError(FeedTexts.Describe(e.Failure));
        }
        catch (Exception e)
        {
            Log.Write("feeds", $"A new feed was not checked: {e.GetType().Name}");
            ShowError(FeedTexts.Describe(FeedFailure.NotAFeed));
        }

        SetBusy(false);
    }

    private void SetBusy(bool isBusy)
    {
        Progress.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        AddressBox.IsEnabled = NameBox.IsEnabled = IntervalBox.IsEnabled = !isBusy;
        ErrorBar.IsOpen &= !isBusy;
        if (isBusy)
        {
            IsPrimaryButtonEnabled = false;
        }
        else
        {
            UpdateButton();
        }
    }

    private void ShowError(string text)
    {
        ErrorBar.Message = text;
        ErrorBar.IsOpen = true;

        // Disabled controls lose the focus to Cancel, and the next Enter would close the dialog instead of trying again.
        AddressBox.IsEnabled = true;
        AddressBox.Focus(FocusState.Programmatic);
    }

    private void Dialog_Closed(ContentDialog sender, ContentDialogClosedEventArgs args) => _closed.Cancel();
}
