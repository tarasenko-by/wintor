using System.Net;
using System.Net.NetworkInformation;
using MonoTorrent;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// Ties the engine to the chosen adapter: watches the adapter, closes the <see cref="NetworkGate"/> the moment it
/// goes away, and opens it again, with the new address, when it is back. A proxy is watched the same way.
/// </summary>
/// <remarks>
/// <para>Closing: gate and sockets at once, then <c>suspend</c> stops the torrents. In the other order each of them
/// would tell its trackers "stopped" through a network that is no longer the chosen one.</para>
/// <para>Opening: the adapter is ready and stays so for a moment, the gate opens, then <c>resume</c> starts the
/// torrents. MonoTorrent opens its listeners when the first torrent starts, so they get the new address by
/// themselves; the engine's settings keep <see cref="IPAddress.Any"/> and only the port of them counts.</para>
/// <para>With a proxy the gate opens only after the proxy has accepted us, and closes when it stops answering: torrents
/// that wait start again the moment it is back, while ones that kept failing would sit out their trackers' pauses.</para>
/// </remarks>
internal sealed class EngineNetwork : IAsyncDisposable
{
    // A busy proxy may miss one check; torrents stop after the second.
    private const int ProxyFailuresToClose = 2;

    private static readonly TimeSpan ProxyTimeLimit = TimeSpan.FromSeconds(15);

    // Asking again too often looks like guessing the password.
    private static readonly TimeSpan LoginRetryDelay = TimeSpan.FromMinutes(1);

    private readonly Func<Task> _suspend;
    private readonly Func<Task> _resume;
    private readonly Action<string, Exception?> _log;
    private readonly INetworkAdapters _adapters;
    private readonly TimeSpan _settleTime;
    private readonly Timer _timer;
    private readonly Lock _lock = new();

    // One transition at a time.
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly CancellationTokenSource _disposing = new();
    private CancellationTokenSource _reconfigured = new();
    private NetworkBinding? _binding;
    private ProxyOptions? _proxy;
    private BoundAdapter? _settledAdapter; // ready, and waits only for the proxy
    private NetworkRoute? _acceptedRoute; // the proxy accepted us on it, and the gate is about to open
    private NetworkWaitReason _proxyReason = NetworkWaitReason.Settling;
    private bool _checkingProxy;
    private int _proxyFailures;
    private long _lastProxyCheck;
    private long _nextProxyCheck;
    private NetworkStatus _status = new(NetworkState.WaitingForAdapter);
    private bool _configured;
    private bool _torrentsMayRun;
    private bool _mustSettle;
    private int _queued;

    /// <param name="suspend">Stops all running torrents, keeping note of which ones to start again.</param>
    /// <param name="resume">Starts them. Not the ones the user paused or the queue holds back.</param>
    /// <param name="adapters">Windows' adapters by default.</param>
    /// <param name="dns">DNS through one adapter; Windows' own by default.</param>
    /// <param name="log">Writes to the diagnostic log.</param>
    /// <param name="settleTime">How long an adapter that came back must stay ready.</param>
    /// <param name="checkInterval">How often to look at the adapter, besides Windows' notifications.</param>
    public EngineNetwork(
        Func<Task> suspend,
        Func<Task> resume,
        INetworkAdapters? adapters = null,
        IAdapterDns? dns = null,
        Action<string, Exception?>? log = null,
        TimeSpan? settleTime = null,
        TimeSpan? checkInterval = null)
    {
        _suspend = suspend;
        _resume = resume;
        _log = log ?? ((_, _) => { });
        _adapters = adapters ?? (OperatingSystem.IsWindows() ? new WindowsNetworkAdapters() : throw new PlatformNotSupportedException());
        _settleTime = settleTime ?? TimeSpan.FromSeconds(2);
        Gate = new NetworkGate(_adapters, dns ?? new AdapterDns());
        Factories = GatedFactories.Create(Gate);
        Gate.AdapterLost += Check;
        Gate.TunnelTrouble += CheckProxySoon;

        // Windows reports new and lost addresses, but nothing about "weak host send" and not always an adapter's state.
        TimeSpan interval = checkInterval ?? TimeSpan.FromSeconds(3);
        _timer = new Timer(_ => Check(), null, interval, interval);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    /// <summary>How long to wait before asking a proxy that did not answer again.</summary>
    public TimeSpan ProxyRetryDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How often to ask a proxy that works.</summary>
    public TimeSpan ProxyCheckInterval { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>Raised on any thread.</summary>
    public event Action<NetworkStatus>? StatusChanged;

    public NetworkGate Gate { get; }

    /// <summary>For <c>ClientEngine</c>, both its constructor and <c>RestoreStateAsync</c>.</summary>
    public Factories Factories { get; }

    public NetworkStatus Status => Volatile.Read(ref _status);

    /// <summary>
    /// Ties torrents to an adapter, or with null lets Windows choose, and to a proxy, or with null to none. Closes the current network at once. Call it
    /// before the engine exists: until the first call there is no network. Returns when the torrents run on the new
    /// network, or when it turned out that the adapter is not ready; Wintor then goes on waiting for it by itself. A
    /// proxy is never ready at once: it is asked in the background.
    /// </summary>
    public async Task ConfigureAsync(NetworkBinding? binding, ProxyOptions? proxy = null)
    {
        lock (_lock)
        {
            if (_configured && Equals(_binding, binding) && Equals(_proxy, proxy))
            {
                return;
            }

            _configured = true;
            _binding = binding;
            _proxy = proxy;
            _mustSettle = false;
            _checkingProxy = false;
            ForgetProxyAnswer();
            _reconfigured.Cancel();
            _reconfigured = new CancellationTokenSource();

            // Before anything else, and also while waiting: MonoTorrent may be a minute away from its own lookup.
            if (binding is null && proxy is null)
            {
                DhtBootstrap.Allow();
            }
            else
            {
                DhtBootstrap.Suppress();
            }

            Gate.Close();
        }

        await TransitionAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Looks at the adapter now, for example after sleep. Closes the gate right here if the adapter is gone; the rest
    /// happens in the background.
    /// </summary>
    public void Check() => Check(thorough: false);

    private void Check(bool thorough)
    {
        lock (_lock)
        {
            if (_disposing.IsCancellationRequested || !_configured || (_binding is null && _proxy is null))
            {
                return;
            }

            if (Gate.Current is { } session)
            {
                if (session.Route.Adapter is not { } adapter
                    || (StillOurs(adapter) && (!thorough || BoundAdapter.Choose(_binding!, _adapters.GetAll()).Adapter is not null)))
                {
                    if (_proxy is not null && Environment.TickCount64 >= _nextProxyCheck)
                    {
                        CheckProxy(session.Route, session);
                    }

                    return;
                }

                Gate.Close();
            }

            // Also when a socket noticed that the adapter is gone. Not while only the proxy is missing.
            _mustSettle = _settledAdapter is null;
        }

        QueueTransition();
    }

    private void QueueTransition()
    {
        // One waiting transition is enough: it looks at the adapter when its turn comes.
        if (Interlocked.Exchange(ref _queued, 1) == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await TransitionAsync().ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Wintor is closing.
                }
                catch (Exception ex)
                {
                    // The gate is closed or belongs to a ready adapter, so this is safe; the timer tries again.
                    _log("Could not follow the network adapter.", ex);
                }
            });
        }
    }

    /// <summary>Stop the engine first: its last announces still need the network.</summary>
    public async ValueTask DisposeAsync()
    {
        NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
        await _timer.DisposeAsync().ConfigureAwait(false);
        lock (_lock)
        {
            _disposing.Cancel();
            _reconfigured.Cancel();
            Gate.Dispose();
        }
    }

    // Another adapter may have got the same address, which the quick check does not see.
    private void OnNetworkChanged(object? sender, EventArgs e) => Check(thorough: true);

    private bool StillOurs(BoundAdapter adapter) =>
        (adapter.IPv4 is null || _adapters.Owns(adapter, adapter.IPv4))
        && (adapter.IPv6 is null || _adapters.Owns(adapter, adapter.IPv6));

    private async Task TransitionAsync()
    {
        await _turn.WaitAsync(_disposing.Token).ConfigureAwait(false);
        try
        {
            Volatile.Write(ref _queued, 0);

            // Another round when the network changed while the torrents were stopping or starting.
            while (Gate.Current is null)
            {
                _disposing.Token.ThrowIfCancellationRequested();
                if (_torrentsMayRun)
                {
                    SetStatus(Describe());
                    await RunAsync(_suspend, "Could not stop torrents after the network adapter went away.").ConfigureAwait(false);
                    _torrentsMayRun = false;
                }

                if (!await TryOpenAsync().ConfigureAwait(false))
                {
                    return;
                }

                _torrentsMayRun = true;
                await RunAsync(_resume, "Could not start torrents after the network adapter came back.").ConfigureAwait(false);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>What to show while torrents stop: the reason if there is one, otherwise that we are switching.</summary>
    private NetworkStatus Describe()
    {
        NetworkBinding? binding;
        NetworkWaitReason proxyReason;
        lock (_lock)
        {
            binding = _binding;
            proxyReason = _proxyReason;
            if (binding is null && _proxy is null)
            {
                return NetworkStatus.Unrestricted;
            }
        }

        NetworkWaitReason reason = binding is null ? NetworkWaitReason.None : BoundAdapter.Choose(binding, _adapters.GetAll()).Reason;
        return new NetworkStatus(NetworkState.WaitingForAdapter, binding, reason == NetworkWaitReason.None ? proxyReason : reason);
    }

    /// <summary>Opens the gate if the chosen network is ready; otherwise says why not.</summary>
    private async Task<bool> TryOpenAsync()
    {
        BoundAdapter? settled = null;
        while (true)
        {
            NetworkBinding? binding;
            ProxyOptions? proxy;
            CancellationToken reconfigured;
            bool mustSettle;
            lock (_lock)
            {
                binding = _binding;
                proxy = _proxy;
                reconfigured = _reconfigured.Token;
                mustSettle = _mustSettle;
            }

            BoundAdapter? adapter = null;
            NetworkStatus status = NetworkStatus.Unrestricted;
            if (binding is not null)
            {
                (adapter, NetworkWaitReason reason) = BoundAdapter.Choose(binding, _adapters.GetAll());
                if (adapter is null)
                {
                    lock (_lock)
                    {
                        _mustSettle = Equals(_binding, binding);
                        ForgetProxyAnswer();
                    }

                    SetStatus(new NetworkStatus(NetworkState.WaitingForAdapter, binding, reason));
                    return false;
                }

                if ((mustSettle || (_settledAdapter is { } waiting && waiting != adapter)) && adapter != settled)
                {
                    // A connecting VPN gets its adapter, addresses and routes one by one.
                    settled = adapter;
                    SetStatus(new NetworkStatus(NetworkState.WaitingForAdapter, binding, NetworkWaitReason.Settling));
                    await Task.Delay(_settleTime, reconfigured).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                    _disposing.Token.ThrowIfCancellationRequested();
                    continue;
                }

                status = new NetworkStatus(NetworkState.Bound, binding);
            }

            lock (_lock)
            {
                _disposing.Token.ThrowIfCancellationRequested();
                if (!Equals(_binding, binding) || !Equals(_proxy, proxy))
                {
                    continue; // the user chose another network meanwhile
                }

                _mustSettle = false;
                if (proxy is not null)
                {
                    if (_acceptedRoute is null || _acceptedRoute.Adapter != adapter)
                    {
                        _settledAdapter = adapter;
                        status = new NetworkStatus(NetworkState.WaitingForAdapter, binding, proxy.IsComplete ? _proxyReason : NetworkWaitReason.ProxyIncomplete);
                        if (proxy.IsComplete && Environment.TickCount64 >= _nextProxyCheck)
                        {
                            CheckProxy(new NetworkRoute(adapter, new Socks5Tunnel(proxy)), open: null);
                        }
                    }
                    else
                    {
                        Gate.Open(_acceptedRoute);
                        ForgetProxyAnswer();
                        _lastProxyCheck = Environment.TickCount64;
                        _nextProxyCheck = _lastProxyCheck + (long)ProxyCheckInterval.TotalMilliseconds;
                    }
                }
                else
                {
                    Gate.Open(adapter is null ? NetworkRoute.Unrestricted : new NetworkRoute(adapter));
                }
            }

            if (status.State == NetworkState.WaitingForAdapter)
            {
                SetStatus(status);
                return false;
            }

            SetStatus(status);
            return true;
        }
    }

    /// <summary>
    /// Asks the proxy in the background whether it takes us. Call it under the lock.
    /// </summary>
    /// <param name="route">The way to the proxy.</param>
    /// <param name="open">The session in use, or null when the gate waits for the answer.</param>
    private void CheckProxy(NetworkRoute route, GateSession? open)
    {
        if (_checkingProxy)
        {
            return;
        }

        _checkingProxy = true;
        _lastProxyCheck = Environment.TickCount64;
        CancellationToken outdated = _reconfigured.Token;
        _ = Task.Run(async () =>
        {
            NetworkWaitReason reason = NetworkWaitReason.None;
            // Before the gate opens, a session of our own: torrents cannot get at it.
            GateSession session = open ?? new GateSession(Gate, route);
            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(outdated))
            {
                limit.CancelAfter(ProxyTimeLimit);
                try
                {
                    await session.CheckTunnelAsync(limit.Token).ConfigureAwait(false);
                }
                catch (ProxyException ex)
                {
                    reason = ex.Reason;
                }
                catch (Exception)
                {
                    reason = NetworkWaitReason.ProxyUnreachable;
                }
            }

            if (open is null)
            {
                session.Close();
            }

            Answer(route, open, reason, outdated);
        });
    }

    private void Answer(NetworkRoute route, GateSession? open, NetworkWaitReason reason, CancellationToken outdated)
    {
        lock (_lock)
        {
            if (outdated.IsCancellationRequested)
            {
                return;
            }

            _checkingProxy = false;
            if (Gate.Current != open)
            {
                return; // closed meanwhile, for a reason of its own
            }

            long now = Environment.TickCount64;
            if (reason == NetworkWaitReason.None)
            {
                _proxyFailures = 0;
                if (open is not null)
                {
                    _nextProxyCheck = now + (long)ProxyCheckInterval.TotalMilliseconds;
                    return;
                }

                _acceptedRoute = route;
            }
            else
            {
                TimeSpan delay = reason == NetworkWaitReason.ProxyLoginRefused ? LoginRetryDelay : ProxyRetryDelay;
                if (open is not null && ++_proxyFailures < ProxyFailuresToClose && reason != NetworkWaitReason.ProxyLoginRefused)
                {
                    _nextProxyCheck = now + (long)delay.TotalMilliseconds / 2;
                    return;
                }

                _proxyReason = reason;
                _nextProxyCheck = now + (long)delay.TotalMilliseconds;
                if (open is not null)
                {
                    _settledAdapter = route.Adapter;
                    Gate.Close();
                }
            }
        }

        QueueTransition();
    }

    /// <summary>A connection through the proxy just failed: the next look at it comes earlier.</summary>
    private void CheckProxySoon()
    {
        lock (_lock)
        {
            _nextProxyCheck = Math.Min(_nextProxyCheck, _lastProxyCheck + (long)ProxyRetryDelay.TotalMilliseconds);
        }
    }

    private void ForgetProxyAnswer()
    {
        _settledAdapter = null;
        _acceptedRoute = null;
        _proxyReason = NetworkWaitReason.Settling;
        _proxyFailures = 0;
        _nextProxyCheck = 0;
    }

    private async Task RunAsync(Func<Task> action, string failure)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log(failure, ex);
        }
    }

    private void SetStatus(NetworkStatus status)
    {
        if (Interlocked.Exchange(ref _status, status) == status)
        {
            return;
        }

        try
        {
            StatusChanged?.Invoke(status);
        }
        catch (Exception ex)
        {
            // A mistake in the UI must not leave torrents stopped or, worse, half switched.
            _log("Could not report the network status.", ex);
        }
    }
}
