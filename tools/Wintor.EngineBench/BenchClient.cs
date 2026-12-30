using System.Diagnostics;

namespace Wintor.EngineBench;

/// <param name="Received">Payload bytes from peers, including what was not checked yet.</param>
/// <param name="Done">Bytes that passed the hash check.</param>
/// <param name="DownloadRate">What the client itself shows; the results use <paramref name="Done"/> over time instead.</param>
internal sealed record ClientState(
    long Received, long Done, long Total, long DownloadRate, long UploadRate, long Uploaded,
    int Peers, int Seeds, int Complete, int Torrents, string? Error)
{
    public bool IsComplete => Torrents > 0 && Complete == Torrents;
}

internal sealed record ClientSetup(string DataDirectory, int ListenPort, bool LoopbackOnly, long UploadLimit);

/// <summary>A client under test: a process of its own, started here and stopped here.</summary>
internal interface IBenchClient : IAsyncDisposable
{
    string Name { get; }

    Process Process { get; }

    /// <summary>Version and the limits in force, read back from the running client.</summary>
    string Description { get; }

    Task StartAsync(ClientSetup setup);

    Task AddTorrentAsync(string torrentPath, string saveDirectory);

    Task<ClientState> GetStateAsync();

    /// <summary>Asks the client to quit; ends its process (only the one started here) when it does not.</summary>
    Task StopAsync();
}

internal static class ChildProcess
{
    public static Process Start(ProcessStartInfo info)
    {
        info.UseShellExecute = false;
        Process process = Process.Start(info) ?? throw new InvalidOperationException($"{info.FileName} did not start.");
        ChildJob.Add(process);
        return process;
    }

    public static async Task EndAsync(Process process, TimeSpan patience)
    {
        using var timeout = new CancellationTokenSource(patience);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"  process {process.Id} did not quit in time and is ended");
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    /// <summary>This program itself, for the engine host and the stand-in qBittorrent.</summary>
    public static ProcessStartInfo Self(params string[] arguments)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!);
        if (Path.GetFileNameWithoutExtension(info.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            info.ArgumentList.Add(typeof(ChildProcess).Assembly.Location);
        }

        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return info;
    }
}
