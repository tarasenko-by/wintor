using System.Net.NetworkInformation;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>Why torrents do not connect to anyone, in words for the user.</summary>
/// <param name="IsBrief">It will be over in a moment by itself: not worth opening a message for.</param>
/// <param name="Source">Which setting it is about.</param>
public sealed record ConnectionNotice(string Title, string Message, ConnectionSource Source, bool IsBrief = false);

public enum ConnectionSource
{
    Adapter,
    Proxy,
    IpFilter,
}

/// <summary>
/// The network adapter and the proxy torrents are tied to, and what to tell the user when they have no network. Lives on the UI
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

    public NetworkStatus Status => _adapters is DemoAdapters demo ? demo.StatusOf(Binding, _settings.ToEngineOptions().Proxy) : _engine.NetworkStatus;

    public ConnectionNotice? Notice => Describe(Status) ?? (_filter.IsOn && _filter.Problem == IpFilterProblem.NotLoaded
        ? new ConnectionNotice(Strings.Get("IpFilter_NotLoadedTitle"), Strings.Get("IpFilter_NotLoadedText"), ConnectionSource.IpFilter)
        : null);

    public Task<IReadOnlyList<NetworkAdapter>> GetAdaptersAsync() => Task.Run(_adapters.GetAll);

    /// <summary>Ties torrents to an adapter; null lets Windows choose. The old network is closed by the time this returns its task.</summary>
    public Task BindAsync(NetworkBinding? binding)
    {
        _settings.NetworkBinding = binding;
        return ApplyAsync();
    }

    /// <summary>Takes over a proxy, on or off. The password goes to Windows, everything else into the settings.</summary>
    public Task SetProxyAsync(bool isOn, string host, int port, string user, string password)
    {
        host = host.Trim();
        user = user.Trim();
        if (password != _settings.ProxyPassword)
        {
            _settings.ProxyPassword = password;
            ProxyPassword.Save(password);
        }
        else if ((isOn, host, port, user) == (_settings.ProxyIsOn, _settings.ProxyHost, _settings.ProxyPort, _settings.ProxyUser))
        {
            return Task.CompletedTask;
        }

        (_settings.ProxyIsOn, _settings.ProxyHost, _settings.ProxyPort, _settings.ProxyUser) = (isOn, host, port, user);
        return ApplyAsync();
    }

    private async Task ApplyAsync()
    {
        _settings.Save();
        Task applying = _engine.ApplyOptionsAsync(_settings.ToEngineOptions());
        Changed?.Invoke();
        try
        {
            await applying;
        }
        catch (Exception ex)
        {
            Log.Write("network", "Could not apply the network settings", ex);
        }

        Changed?.Invoke();
    }

    private ConnectionNotice? Describe(NetworkStatus status)
    {
        if (status.State != NetworkState.WaitingForAdapter)
        {
            return null;
        }

        string proxy = $"{_settings.ProxyHost}:{_settings.ProxyPort}";
        switch (status.Reason)
        {
            case NetworkWaitReason.ProxyIncomplete:
                return new(Strings.Get("Proxy_IncompleteTitle"), Strings.Get("Proxy_IncompleteText"), ConnectionSource.Proxy);
            case NetworkWaitReason.ProxyUnreachable:
                return new(Strings.Format("Proxy_UnreachableTitle", proxy), Strings.Get("Proxy_WaitText"), ConnectionSource.Proxy);
            case NetworkWaitReason.ProxyLoginRefused:
                return new(Strings.Format("Proxy_LoginTitle", proxy), Strings.Get("Proxy_LoginText"), ConnectionSource.Proxy);
            case NetworkWaitReason.ProxyNotSocks5:
                return new(Strings.Format("Proxy_NotSocksTitle", proxy), Strings.Get("Proxy_NotSocksText"), ConnectionSource.Proxy);
        }

        if (status.Binding is not { } binding)
        {
            return new(Strings.Format("Proxy_ConnectingTitle", proxy), Strings.Get("Proxy_WaitText"), ConnectionSource.Proxy, IsBrief: true);
        }

        string Title(string key) => Strings.Format(key, binding.AdapterName);
        return status.Reason switch
        {
            NetworkWaitReason.AdapterMissing or NetworkWaitReason.AdapterDown => new(Title("Network_OffTitle"), Strings.Get("Network_WaitText"), ConnectionSource.Adapter),
            NetworkWaitReason.NoAddress => new(Title("Network_NoAddressTitle"), Strings.Get("Network_WaitText"), ConnectionSource.Adapter),
            NetworkWaitReason.AddressNotUnique => new(Title("Network_SameAddressTitle"), Strings.Get("Network_SameAddressText"), ConnectionSource.Adapter),
            NetworkWaitReason.WeakHostSend => new(Title("Network_WeakHostTitle"), Strings.Get("Network_WeakHostText"), ConnectionSource.Adapter),
            _ => new(Title("Network_SettlingTitle"), Strings.Get("Network_WaitText"), ConnectionSource.Adapter, IsBrief: true),
        };
    }

    private void PostChanged() => UiThread.Post("network", () => Changed?.Invoke());
}
