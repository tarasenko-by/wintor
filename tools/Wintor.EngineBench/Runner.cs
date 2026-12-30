using System.Diagnostics;
using System.Globalization;

namespace Wintor.EngineBench;

internal sealed record RunPlan(
    string Mode, string Scenario, long Bytes, IReadOnlyList<string> TorrentPaths, int IdleSeconds, TimeSpan Timeout, int Port, long UploadLimit)
{
    /// <summary>Puts complete files in place before the torrent is added.</summary>
    public Func<string, Task>? Prepare { get; init; }

    /// <summary>The seeders' own record of the run, when they are ours.</summary>
    public LocalSwarm? Swarm { get; init; }

    /// <summary>Checks what the client wrote.</summary>
    public Func<string, Task<bool>>? Verify { get; init; }
}

/// <summary>One client, one scenario, from start to cleaned up.</summary>
internal sealed class Runner(Workspace workspace, ResultWriter results)
{
    // A quarter second is the error of the times; one line per second goes to samples.csv.
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(250);
    private const double BusyLimit = 0.10;
    private int _count;

    public List<RunResult> Runs { get; } = [];

    public async Task RunAsync(RunPlan plan, int block, IBenchClient client)
    {
        workspace.RequireSpace(plan.Bytes);
        string id = $"r{++_count:000}";
        var result = new RunResult
        {
            Run = id,
            Mode = plan.Mode,
            Scenario = plan.Scenario,
            Block = block,
            Client = client.Name,
            Started = DateTimeOffset.Now.ToString("s", CultureInfo.InvariantCulture),
            Bytes = plan.Bytes,
        };
        Console.WriteLine($"{id} {plan.Mode} {plan.Scenario}, block {block}: {client.Name}");
        string folder = workspace.Create(id);
        var samples = new List<Sample>();
        try
        {
            string save = Directory.CreateDirectory(Path.Combine(folder, "downloads")).FullName;
            if (plan.Prepare is not null)
            {
                await plan.Prepare(save);
            }

            try
            {
                await client.StartAsync(new ClientSetup(Path.Combine(folder, "data"), plan.Port, plan.Mode == "local", plan.UploadLimit));
                result.Description = client.Description;
                await MeasureAsync(plan, client, save, result, samples);
            }
            finally
            {
                await client.StopAsync();
            }

            if (result.Invalid.Length == 0 && plan.Verify is not null && !await plan.Verify(save))
            {
                result.Invalid = "the files are not what the torrent describes";
            }
        }
        catch (Exception e) when (e is not UsageException)
        {
            result.Invalid = $"failed: {e.Message}";
        }
        finally
        {
            await workspace.DeleteAsync(folder);
        }

        results.Add(samples);
        results.Add(result);
        Runs.Add(result);
        Console.WriteLine(result.Invalid.Length > 0
            ? $"  left out: {result.Invalid}"
            : string.Create(CultureInfo.InvariantCulture,
                $"  first data {result.FirstDataSeconds:0.0} s, complete {result.CompleteSeconds:0.0} s, {result.MiBPerSecond:0} MiB/s, peak {result.PeakPrivateMiB:0} MiB"));
    }

    private static async Task MeasureAsync(RunPlan plan, IBenchClient client, string save, RunResult result, List<Sample> samples)
    {
        using var probe = new ProcessProbe(client.Process, save);
        var clock = Stopwatch.StartNew();
        double nextSample = 0;

        // What the empty client takes; qBittorrent's window is part of that, so memory is also reported above this.
        async Task<ClientState> LookAsync(string phase)
        {
            ClientState state = await client.GetStateAsync();
            double now = clock.Elapsed.TotalSeconds;
            if (now >= nextSample || (phase == "download" && state.IsComplete))
            {
                nextSample = Math.Floor(now) + 1;
                samples.Add(new Sample(result.Run, phase, now, state, probe.Read()));
            }

            return state;
        }

        async Task WatchAsync(string phase, double seconds)
        {
            clock.Restart();
            nextSample = 0;
            while (clock.Elapsed.TotalSeconds < seconds)
            {
                await LookAsync(phase);
                await Task.Delay(PollEvery);
            }
        }

        await WatchAsync("empty", 5);
        result.EmptyPrivateMiB = Mib(samples[^1].Usage.PrivateBytes);

        ProcessUsage start = probe.Read();
        plan.Swarm?.ForgetSent();
        clock.Restart();
        nextSample = 0;
        long started = Stopwatch.GetTimestamp();
        foreach (string torrent in plan.TorrentPaths)
        {
            await client.AddTorrentAsync(torrent, save);
        }

        ClientState state;
        while (true)
        {
            state = await LookAsync("download");
            if (state.Received > 0)
            {
                result.FirstDataSeconds ??= clock.Elapsed.TotalSeconds;
            }

            // Compared with what was added: a client that lists only some of the torrents yet is not done.
            if (state.IsComplete && state.Torrents == plan.TorrentPaths.Count)
            {
                result.CompleteSeconds = clock.Elapsed.TotalSeconds;
                break;
            }

            if (state.Error is not null || clock.Elapsed > plan.Timeout)
            {
                result.Invalid = state.Error is null
                    ? string.Create(CultureInfo.InvariantCulture, $"{100.0 * state.Done / Math.Max(1, state.Total):0} % after the time limit")
                    : $"client error: {state.Error}";
                return;
            }

            await Task.Delay(PollEvery);
        }

        // qBittorrent tells about its first data more than a second late; the seeders know better.
        if (plan.Swarm is not null)
        {
            (long first, long last) = plan.Swarm.Sent;
            result.FirstDataSeconds = first == 0 ? null : Stopwatch.GetElapsedTime(started, first).TotalSeconds;
            result.LastDataSeconds = last == 0 ? null : Stopwatch.GetElapsedTime(started, last).TotalSeconds;
        }

        List<Sample> download = [.. samples.Where(s => s.Phase == "download")];
        ProcessUsage end = download[^1].Usage;
        double gib = (double)plan.Bytes / (1L << 30);
        result.MiBPerSecond = Mib(plan.Bytes) / result.CompleteSeconds;
        result.CpuSecondsPerGiB = (end.CpuSeconds - start.CpuSeconds) / gib;
        result.PeakPrivateMiB = Mib(download.Max(s => s.Usage.PrivateBytes));
        result.PeakWorkingSetMiB = Mib(download.Max(s => s.Usage.WorkingSet));
        result.DiskReadGiB = (double)(end.DiskRead - start.DiskRead) / (1L << 30);
        result.DiskWrittenGiB = (double)(end.DiskWritten - start.DiskWritten) / (1L << 30);
        result.MedianPeers = Statistics.Median([.. download.Select(s => (double)s.State.Peers)]);
        result.MaxPeers = download.Max(s => s.State.Peers);
        result.OtherCpuPercent = 100 * Statistics.Median([.. download.Select(s => s.Usage.OtherCpu)]);
        await WatchAsync("idle", plan.IdleSeconds);
        List<Sample> idle = [.. samples.Where(s => s.Phase == "idle")];
        // The second half: what is left once the caches have been written out.
        result.IdlePrivateMiB = Mib(Statistics.Median([.. idle.Skip(idle.Count / 2).Select(s => (double)s.Usage.PrivateBytes)]));
        if (idle.Count > 1)
        {
            result.IdleCpuPercent = 100 * (idle[^1].Usage.CpuSeconds - idle[0].Usage.CpuSeconds) / (idle[^1].Seconds - idle[0].Seconds);
        }

        result.Uploaded = idle[^1].State.Uploaded;
        result.BackgroundCpuPercent = 100 * Statistics.Median(
            [.. samples.Where(s => s.Phase == "empty").Concat(idle.Skip(idle.Count / 2)).Select(s => s.Usage.OtherCpu)]);
        if (result.BackgroundCpuPercent > 100 * BusyLimit)
        {
            result.Invalid = string.Create(CultureInfo.InvariantCulture, $"other programs used {result.BackgroundCpuPercent:0} % of the processor");
        }
    }

    private static double Mib(double bytes) => bytes / (1 << 20);
}
