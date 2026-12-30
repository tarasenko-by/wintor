using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>HTTP through the network of a <see cref="MonoTorrentEngine"/>: its adapter, its DNS and its proxy.</summary>
public sealed class EngineHttp : INetworkHttp
{
    private readonly MonoTorrentEngine _engine;

    public EngineHttp(MonoTorrentEngine engine)
    {
        _engine = engine;

        // The gate is open by the time the status says so.
        engine.NetworkStatusChanged += status =>
        {
            if (status.State != NetworkState.WaitingForAdapter)
            {
                Restored?.Invoke();
            }
        };
    }

    public event Action? Restored;

    public HttpClient? GetClient() => _engine.Gate?.Current?.CreateGeneralHttpClient();
}
