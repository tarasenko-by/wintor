using System.Net;
using System.Net.NetworkInformation;
using MonoTorrent;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// Ties the engine to the chosen adapter: watches the adapter, closes the <see cref="NetworkGate"/> the moment it
/// goes away, and opens it again, with the new address, when it is back.
/// </summary>
/// <remarks>
/// <para>Closing: gate and sockets at once, then <c>suspend</c> stops the torrents. In the other order each of them
/// would tell its trackers "stopped" through a network that is no longer the chosen one.</para>
/// <para>Opening: the adapter is ready and stays so for a moment, the gate opens, then <c>resume</c> starts the
/// torrents. MonoTorrent opens its listeners when the first torrent starts, so they get the new address by
/// themselves; the engine's settings keep <see cref="IPAddress.Any"/> and only the port of them counts.</para>
/// </remarks>
internal sealed class EngineNetwork : IAsyncDisposable
{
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

        // Windows reports new and lost addresses, but nothing about "weak host send" and not always an adapter's state.
        TimeSpan interval = checkInterval ?? TimeSpan.FromSeconds(3);
        _timer = new Timer(_ => Check(), null, interval, interval);
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
    }

    /// <summary>Raised on any thread.</summary>
    public event Action<NetworkStatus>? StatusChanged;

    public NetworkGate Gate { get; }

    /// <summary>For <c>ClientEngine</c>, both its constructor and <c>RestoreStateAsync</c>.</summary>
    public Factories Factories { get; }

    public NetworkStatus Status => Volatile.Read(ref _status);

    /// <summary>
    /// Ties torrents to an adapter, or with null lets Windows choose. Closes the current network at once. Call it
    /// before the engine exists: until the first call there is no network. Returns when the torrents run on the new
    /// network, or when it turned out that the adapter is not ready; Wintor then goes on waiting for it by itself.
    /// </summary>
    public async Task ConfigureAsync(NetworkBinding? binding)
    {
        lock (_lock)
        {
            if (_configured && Equals(_binding, binding))
            {
                return;
            }

            _configured = true;
            _binding = binding;
            _mustSettle = false;
            _reconfigured.Cancel();
            _reconfigured = new CancellationTokenSource();

            // Before anything else, and also while waiting: MonoTorrent may be a minute away from its own lookup.
            if (binding is null)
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
            if (_disposing.IsCancellationRequested || !_configured || _binding is null)
            {
                return;
            }

            if (Gate.Current?.Route.Adapter is { } adapter)
            {
                if (StillOurs(adapter) && (!thorough || BoundAdapter.Choose(_binding, _adapters.GetAll()).Adapter is not null))
                {
                    return;
                }

                Gate.Close();
            }

            _mustSettle = true;
        }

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
        lock (_lock)
        {
            binding = _binding;
        }

        if (binding is null)
        {
            return NetworkStatus.Unrestricted;
        }

        NetworkWaitReason reason = BoundAdapter.Choose(binding, _adapters.GetAll()).Reason;
        return new NetworkStatus(NetworkState.WaitingForAdapter, binding, reason == NetworkWaitReason.None ? NetworkWaitReason.Settling : reason);
    }

    /// <summary>Opens the gate if the chosen network is ready; otherwise says why not.</summary>
    private async Task<bool> TryOpenAsync()
    {
        BoundAdapter? settled = null;
        while (true)
        {
            NetworkBinding? binding;
            CancellationToken reconfigured;
            bool mustSettle;
            lock (_lock)
            {
                binding = _binding;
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
                    }

                    SetStatus(new NetworkStatus(NetworkState.WaitingForAdapter, binding, reason));
                    return false;
                }

                if (mustSettle && adapter != settled)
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
                if (!Equals(_binding, binding))
                {
                    continue; // the user chose another adapter meanwhile
                }

                Gate.Open(adapter is null ? NetworkRoute.Unrestricted : new NetworkRoute(adapter));
                _mustSettle = false;
            }

            SetStatus(status);
            return true;
        }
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
