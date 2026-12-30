using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using Wintor.App.Services;
using Wintor.App.ViewModels;
using Wintor.Core;

namespace Wintor.App.Views;

public sealed partial class SettingsPage : Page, ISearchablePage
{
    private readonly WatchFolderService _watchFolder = App.Services.GetRequiredService<WatchFolderService>();
    private readonly IpFilterService _ipFilter = App.Services.GetRequiredService<IpFilterService>();
    private bool _fillingAdapters;
    private bool _askingAboutAdapter;

    public SettingsPage()
    {
        InitializeComponent();
        ProxyPasswordBox.Password = ViewModel.ProxyPassword;
    }

    public SettingsViewModel ViewModel { get; } = App.Services.GetRequiredService<SettingsViewModel>();

    public string SearchPlaceholder => Strings.Get("Search_Settings");

    public static bool HasText(string? text) => !string.IsNullOrEmpty(text);

    /// <summary>
    /// Shows the cards whose title or description contain every word of the query, with their section headers;
    /// an empty query shows everything. The page is one column of headers followed by their cards.
    /// </summary>
    public void ApplySearch(string text)
    {
        string query = text.Trim();
        bool any = false;
        TextBlock? header = null;
        bool headerHasMatch = false;

        foreach (UIElement child in SettingsPanel.Children)
        {
            switch (child)
            {
                case TextBlock block when block.Style == (Style)Application.Current.Resources["SectionHeaderStyle"]:
                    CloseSection();
                    header = block;
                    headerHasMatch = false;
                    break;
                case SettingsCard or SettingsExpander:
                    bool match = query.Length == 0 || Matches((Control)child, query);
                    child.Visibility = match ? Visibility.Visible : Visibility.Collapsed;
                    headerHasMatch |= match;
                    any |= match;
                    break;
            }
        }

        CloseSection();
        SettingsNothingFound.Visibility = query.Length > 0 && !any ? Visibility.Visible : Visibility.Collapsed;

        void CloseSection()
        {
            if (header is not null)
            {
                header.Visibility = query.Length == 0 || headerHasMatch ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Attach();
        ViewModel.AdaptersMayHaveChanged += FillAdapters;
        FillAdapters();
        await ViewModel.LoadStartupAsync();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        ViewModel.ProxyPassword = ProxyPasswordBox.Password; // typed, and the page left without leaving the box
        ViewModel.AdaptersMayHaveChanged -= FillAdapters;
        ViewModel.Detach();
    }

    /// <summary>A card matches on its header and description; an expander also on its inner cards (License, …).</summary>
    private static bool Matches(Control card, string query)
    {
        IEnumerable<string?> texts = card switch
        {
            SettingsExpander expander => new[] { expander.Header as string, expander.Description as string }
                .Concat(expander.Items.OfType<SettingsCard>().SelectMany(c => new[] { c.Header as string, c.Description as string })),
            SettingsCard settingsCard => [settingsCard.Header as string, settingsCard.Description as string],
            _ => [],
        };
        return TorrentQuery.MatchesSearch(string.Join(" ", texts.Where(t => t is not null)), query);
    }

    private void RestartForLanguage_Click(object sender, RoutedEventArgs e) => App.Window.Restart();

    public Uri GitHubUri { get; } = new(SettingsViewModel.GitHubUrl);

    public Uri PrivacyUri { get; } = new(SettingsViewModel.PrivacyUrl);

    public Uri StoreUri { get; } = new($"ms-windows-store://pdp/?ProductId={SettingsViewModel.StoreProductId}");

    public Uri RateUri => StoreReview.ReviewUri;

    private void WhatsNew_Click(object sender, RoutedEventArgs e) => _ = WhatsNewDialog.ShowAsync(XamlRoot);

    private async void WatchFolderSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (WatchFolderSwitch.IsOn == ViewModel.WatchFolderIsOn)
        {
            return; // the view model moved the switch, not the user
        }

        if (!WatchFolderSwitch.IsOn)
        {
            _watchFolder.TurnOff();
            return;
        }

        string folder = App.Services.GetRequiredService<AppSettings>().WatchFolder;
        await WatchAsync(folder.Length > 0 ? folder : await Shell.PickFolderAsync());
    }

    private async void ChangeWatchFolder_Click(object sender, RoutedEventArgs e) => await WatchAsync(await Shell.PickFolderAsync());

    /// <summary>
    /// Watches the folder; null when none was picked. Files that lie there already may be old ones the user is long done
    /// with, or the very ones they want: only they know, so Wintor asks.
    /// </summary>
    private async Task WatchAsync(string? folder)
    {
        if (folder is not null)
        {
            IReadOnlyList<FolderFile> found = await _watchFolder.FindNewAsync(folder);
            ContentDialogResult answer = found.Count == 0 ? ContentDialogResult.Primary : await AskAboutFilesAsync(found.Count);
            if (answer != ContentDialogResult.None)
            {
                await _watchFolder.TurnOnAsync(folder, answer == ContentDialogResult.Secondary ? found : []);
            }
        }

        WatchFolderSwitch.IsOn = ViewModel.WatchFolderIsOn;
    }

    private async Task<ContentDialogResult> AskAboutFilesAsync(int count)
    {
        ContentDialog dialog = Dialogs.Prepare(new ContentDialog
        {
            Title = Strings.Get("WatchFolder_AskTitle"),
            Content = new TextBlock { Text = Strings.Format("WatchFolder_AskText", count), TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = Strings.Get("WatchFolder_AddAll"),
            SecondaryButtonText = Strings.Get("WatchFolder_OnlyNew"),
            CloseButtonText = Strings.Get("Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        }, XamlRoot);
        AutomationProperties.SetAutomationId(dialog, "WatchFolderDialog");
        return await dialog.ShowQueuedAsync();
    }

    /// <summary>Brings the network adapter into view, for the message about it above the page.</summary>
    public void ShowConnection() => UiThread.Post("settings", () => NetworkCard.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.3 }),
        Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);

    private async void FillAdapters()
    {
        // An open list would close under the user's hand; it is filled again when they are done with it.
        if (NetworkBox.IsDropDownOpen || _askingAboutAdapter)
        {
            return;
        }

        IReadOnlyList<AdapterChoice> choices = await ViewModel.GetAdapterChoicesAsync();
        if (NetworkBox.IsDropDownOpen || _askingAboutAdapter
            || (NetworkBox.ItemsSource is IReadOnlyList<AdapterChoice> shown && shown.SequenceEqual(choices)
                && (NetworkBox.SelectedItem as AdapterChoice)?.IsChosen == true))
        {
            return;
        }

        _fillingAdapters = true;
        NetworkBox.ItemsSource = choices;
        NetworkBox.SelectedItem = choices.First(c => c.IsChosen);
        _fillingAdapters = false;
    }

    private void NetworkBox_DropDownOpened(object sender, object e) => Log.Action("network adapters");

    private void NetworkBox_DropDownClosed(object sender, object e) => FillAdapters();

    /// <summary>
    /// Leaving the chosen adapter can show the user's real address, and a turn of the mouse wheel over the box is enough
    /// to pick another one: Wintor asks first, and goes on through the old one meanwhile.
    /// </summary>
    private async void NetworkBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingAdapters || _askingAboutAdapter || NetworkBox.SelectedItem is not AdapterChoice choice || choice.Binding == ViewModel.Binding)
        {
            return;
        }

        if (ViewModel.Binding is { } old)
        {
            _askingAboutAdapter = true;
            try
            {
                ContentDialog dialog = Dialogs.Prepare(new ContentDialog
                {
                    Title = Strings.Format("Network_LeaveTitle", old.AdapterName),
                    Content = new TextBlock
                    {
                        Text = choice.Binding is null ? Strings.Get("Network_LeaveForAnyText") : Strings.Format("Network_LeaveText", choice.Binding.AdapterName),
                        TextWrapping = TextWrapping.Wrap,
                    },
                    PrimaryButtonText = Strings.Get("Network_Leave"),
                    CloseButtonText = Strings.Get("Cancel"),
                    DefaultButton = ContentDialogButton.Close,
                }, XamlRoot);
                AutomationProperties.SetAutomationId(dialog, "NetworkLeaveDialog");
                if (await dialog.ShowQueuedAsync() == ContentDialogResult.Primary)
                {
                    await ViewModel.BindAsync(choice.Binding);
                }
            }
            finally
            {
                _askingAboutAdapter = false;
            }
        }
        else
        {
            await ViewModel.BindAsync(choice.Binding);
        }

        FillAdapters();
    }

    /// <summary>A proxy without an address stops torrents: the box for it must be on screen.</summary>
    private void ProxySwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (ProxySwitch.IsOn && ViewModel.ProxyHost.Length == 0)
        {
            ProxyCard.IsExpanded = true;
        }
    }

    private void ProxyBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            ViewModel.ProxyHost = ProxyHostBox.Text;
            ViewModel.ProxyUser = ProxyUserBox.Text;
        }
    }

    // Not a binding: PasswordBox reports every letter, and each one would be a try with a wrong password.
    private void ProxyPasswordBox_LostFocus(object sender, RoutedEventArgs e) => ViewModel.ProxyPassword = ProxyPasswordBox.Password;

    private void ProxyPasswordBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            ViewModel.ProxyPassword = ProxyPasswordBox.Password;
        }
    }

    private async void IpFilterSwitch_Toggled(object sender, RoutedEventArgs e)
    {
        if (IpFilterSwitch.IsOn == ViewModel.IpFilterIsOn)
        {
            return; // the view model moved the switch, not the user
        }

        if (!IpFilterSwitch.IsOn)
        {
            _ipFilter.TurnOff();
            return;
        }

        if (_ipFilter.HasFile)
        {
            await _ipFilter.TurnOnAsync();
        }
        else if (await Shell.PickFileAsync() is { } file)
        {
            await _ipFilter.ImportAsync(file);
        }

        IpFilterSwitch.IsOn = ViewModel.IpFilterIsOn;
    }

    private async void IpFilterChoose_Click(object sender, RoutedEventArgs e)
    {
        if (await Shell.PickFileAsync() is { } file)
        {
            await _ipFilter.ImportAsync(file);
        }
    }

    private async void IpFilterRefresh_Click(object sender, RoutedEventArgs e) => await _ipFilter.ImportAsync(null);

    private async void ChangeFolder_Click(object sender, RoutedEventArgs e)
    {
        if (await Shell.PickFolderAsync() is { } folder)
        {
            ViewModel.DownloadDirectory = folder;
        }
    }
}
