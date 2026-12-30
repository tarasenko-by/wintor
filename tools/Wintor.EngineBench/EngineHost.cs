using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using MonoTorrent.Client;
using Wintor.Core;
using Wintor.Engine.MonoTorrent;

namespace Wintor.EngineBench;

internal sealed record HostSetup(ClientSetup Client, EngineLimits Limits);

internal sealed record HostRequest(string Op, string? Torrent = null, string? Save = null);

internal sealed record HostReply(string? Error = null, string? Text = null, ClientState? State = null);

/// <summary>
/// Wintor's engine in a process of its own, so that its CPU, memory and disk use are not mixed with the seeders'.
/// Speaks one JSON object per line over stdin and stdout.
/// </summary>
internal static class EngineHost
{
    public static async Task<int> RunAsync(string setupJson)
    {
        HostSetup setup = JsonSerializer.Deserialize<HostSetup>(setupJson)!;
        await using var adapter = new MonoTorrentEngine(new EngineOptions
        {
            DataDirectory = setup.Client.DataDirectory,
            ListenPort = setup.Client.ListenPort,
            MaxUploadRate = (int)setup.Client.UploadLimit,
        });
        ITorrentEngine engine = adapter;
        await engine.InitializeAsync();
        // Before the first torrent starts the engine has not touched the network yet.
        ClientEngine inside = EngineLimits.Inside(adapter);
        await inside.UpdateSettingsAsync(setup.Limits.Apply(inside.Settings, setup.Client.LoopbackOnly));

        while (await Console.In.ReadLineAsync() is { } line)
        {
            HostRequest request = JsonSerializer.Deserialize<HostRequest>(line)!;
            HostReply reply;
            try
            {
                reply = request.Op switch
                {
                    "about" => new HostReply(Text: Describe(inside, setup.Limits)),
                    "add" => await AddAsync(engine, inside, setup.Limits, request),
                    "state" => new HostReply(State: State(engine, inside)),
                    "quit" => new HostReply(),
                    _ => new HostReply($"Unknown request '{request.Op}'."),
                };
            }
            catch (Exception e)
            {
                reply = new HostReply(e.ToString());
            }

            await Console.Out.WriteLineAsync(JsonSerializer.Serialize(reply));
            await Console.Out.FlushAsync();
            if (request.Op == "quit")
            {
                break;
            }
        }

        return 0;
    }

    private static async Task<HostReply> AddAsync(ITorrentEngine engine, ClientEngine inside, EngineLimits limits, HostRequest request)
    {
        // Held back first: the limit per torrent has to be in place before it connects to anyone.
        string id = await engine.AddTorrentFileAsync(request.Torrent!, request.Save!, addAs: AddAs.Queued);
        TorrentManager manager = inside.Torrents.Single(t => t.InfoHashes.V1OrV2.ToHex() == id);
        await manager.UpdateSettingsAsync(limits.Apply(manager.Settings));
        await engine.StartAsync(id);
        return new HostReply();
    }

    private static ClientState State(ITorrentEngine engine, ClientEngine inside)
    {
        IReadOnlyList<TorrentSnapshot> torrents = engine.GetSnapshots();
        return new ClientState(
            Received: inside.Torrents.Sum(t => t.Monitor.DataBytesReceived),
            Done: torrents.Sum(t => t.DownloadedBytes),
            Total: torrents.Sum(t => t.TotalSize),
            DownloadRate: torrents.Sum(t => t.DownloadRate),
            UploadRate: torrents.Sum(t => t.UploadRate),
            Uploaded: inside.Torrents.Sum(t => t.Monitor.DataBytesSent),
            Peers: inside.ConnectionManager.OpenConnections,
            Seeds: torrents.Sum(t => t.Seeds),
            Complete: torrents.Count(t => t.IsComplete),
            Torrents: torrents.Count,
            Error: torrents.FirstOrDefault(t => t.Status == TorrentStatus.Error)?.ErrorMessage);
    }

    private static string Describe(ClientEngine inside, EngineLimits limits)
    {
        EngineSettings engine = inside.Settings;
        TorrentSettings torrent = limits.Apply(new TorrentSettings());
        string? version = typeof(ClientEngine).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return $"MonoTorrent {version}; connections {engine.MaximumConnections}, "
            + $"per torrent {torrent.MaximumConnections}, half-open {engine.MaximumHalfOpenConnections}, "
            + $"cache {Units.Size(engine.DiskCacheBytes)}, upload slots {torrent.UploadSlots}";
    }
}

internal sealed class WintorClient(string variant, EngineLimits limits) : IBenchClient
{
    private Process? _process;

    public string Name => "wintor:" + variant;

    public Process Process => _process ?? throw new InvalidOperationException("Not started.");

    public string Description { get; private set; } = "";

    public async Task StartAsync(ClientSetup setup)
    {
        ProcessStartInfo info = ChildProcess.Self("engine-host", JsonSerializer.Serialize(new HostSetup(setup, limits)));
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.CreateNoWindow = true;
        _process = ChildProcess.Start(info);
        Description = (await AskAsync(new HostRequest("about"))).Text!;
    }

    public Task AddTorrentAsync(string torrentPath, string saveDirectory) => AskAsync(new HostRequest("add", torrentPath, saveDirectory));

    public async Task<ClientState> GetStateAsync() => (await AskAsync(new HostRequest("state"))).State!;

    public async Task StopAsync()
    {
        if (_process is null)
        {
            return;
        }

        if (!_process.HasExited)
        {
            try
            {
                await AskAsync(new HostRequest("quit"));
            }
            catch (Exception e) when (e is IOException or InvalidOperationException)
            {
                // It is going down already.
            }

            await ChildProcess.EndAsync(_process, TimeSpan.FromSeconds(30));
        }

        _process.Dispose();
        _process = null;
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task<HostReply> AskAsync(HostRequest request)
    {
        await Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request));
        await Process.StandardInput.FlushAsync();
        string line = await Process.StandardOutput.ReadLineAsync() ?? throw new InvalidOperationException("The engine host ended.");
        HostReply reply = JsonSerializer.Deserialize<HostReply>(line)!;
        return reply.Error is null ? reply : throw new InvalidOperationException(reply.Error);
    }
}
