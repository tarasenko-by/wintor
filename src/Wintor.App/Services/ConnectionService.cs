using System.Net.NetworkInformation;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>Why torrents do not connect to anyone, in words for the user.</summary>
/// <param name="IsBrief">It will be over in a moment by itself: not worth opening a message for.</param>
public sealed record ConnectionNotice(string Title, string Message, bool IsBrief = false);

/// <summary>
/// The network adapter torrents are tied to, and what to tell the user when they have no network. Lives on the UI
/// thread.
/// </summary>
public sealed class ConnectionService
{
    private readonly AppSettings _settings;
    private readonly ITorrentEngine _engine;
    private readonly INetworkAdapterList _adapters;
    private readonly IpFilterService _filter;

    public ConnectionService(AppSettings settings, ITorrentEngine engine, INetworkAdapterList adapters, IpFilterService filter)
    {
        _settings = settings;
        _engine = engine;
        _adapters = adapters;
        _filter = filter;
        engine.NetworkStatusChanged += _ => PostChanged();
        filter.Changed += () => Changed?.Invoke();

        // A VPN that connects shows up in the list right away.
        NetworkChange.NetworkAddressChanged += (_, _) => PostChanged();
    }

    /// <summary>The status or the adapters may have changed.</summary>
    public event Action? Changed;

    public NetworkBinding? Binding => _settings.NetworkBinding;

    public NetworkStatus Status => _adapters is DemoAdapters demo ? demo.StatusOf(Binding) : _engine.NetworkStatus;

    public ConnectionNotice? Notice => Describe(Status) ?? (_filter.IsOn && _filter.Problem == IpFilterProblem.NotLoaded
        ? new ConnectionNotice(Strings.Get("IpFilter_NotLoadedTitle"), Strings.Get("IpFilter_NotLoadedText"))
        : null);

    public Task<IReadOnlyList<NetworkAdapter>> GetAdaptersAsync() => Task.Run(_adapters.GetAll);

    /// <summary>Ties torrents to an adapter; null lets Windows choose. The old network is closed by the time this returns its task.</summary>
    public async Task BindAsync(NetworkBinding? binding)
    {
        _settings.NetworkBinding = binding;
        _settings.Save();
        Task applying = _engine.ApplyOptionsAsync(_settings.ToEngineOptions());
        Changed?.Invoke();
        try
        {
            await applying;
        }
        catch (Exception ex)
        {
            Log.Write("network", "Could not apply the network adapter", ex);
        }

        Changed?.Invoke();
    }

    private static ConnectionNotice? Describe(NetworkStatus status)
    {
        if (status is not { State: NetworkState.WaitingForAdapter, Binding: { } binding })
        {
            return null;
        }

        string Title(string key) => Strings.Format(key, binding.AdapterName);
        return status.Reason switch
        {
            NetworkWaitReason.AdapterMissing or NetworkWaitReason.AdapterDown => new(Title("Network_OffTitle"), Strings.Get("Network_WaitText")),
            NetworkWaitReason.NoAddress => new(Title("Network_NoAddressTitle"), Strings.Get("Network_WaitText")),
            NetworkWaitReason.AddressNotUnique => new(Title("Network_SameAddressTitle"), Strings.Get("Network_SameAddressText")),
            NetworkWaitReason.WeakHostSend => new(Title("Network_WeakHostTitle"), Strings.Get("Network_WeakHostText")),
            _ => new(Title("Network_SettlingTitle"), Strings.Get("Network_WaitText"), IsBrief: true),
        };
    }

    private void PostChanged() => UiThread.Post("network", () => Changed?.Invoke());
}
