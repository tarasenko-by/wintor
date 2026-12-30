using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Wintor.EngineBench;

const string Usage = """
    Compares Wintor's engine with qBittorrent. Method, limits and safety: tools/Wintor.EngineBench/README.md

      local      seeders, tracker and client on this computer, generated data
      internet   official torrents from torrents.json; downloads gigabytes
      torrents   checks the links in torrents.json (fetches only the .torrent files)
      qbt-setup  opens the benchmark profile of qBittorrent so that the user can answer its legal notice
      summary    <results folder>...  summarizes one or more finished series
      selftest   checks the qBittorrent part against a stand-in; does not start qBittorrent

      --client <name>       wintor:<limits> or qbittorrent; repeat it. The first one is the reference.
                            <limits>: default, halfopen, connections, cache, combined, wide, or
                            connections=300,perTorrent=80,halfOpen=20,cache=32M,slots=8
      --scenario <name>     local: smoke, peak, latency, slowpeers, parallel, hundred, hash; repeat it
      --size <size>         local: smaller torrents than the scenario has, to try something quickly
      --torrent <name>      internet: a name from torrents.json; repeat it
      --repeats <n>         blocks; in each one every client runs once (local 5, internet 4)
      --upload-limit <size> internet: per second, the same for all clients (1M)
      --port <n>            internet: the same port for all clients, one after another (52500)
      --cooldown <seconds>  internet: pause between runs (120)
      --timeout <minutes>   per run (local 10, internet 60)
      --work <folder>       downloads; --out <folder>  results; --qbt-exe <path>; --qbt-profile <folder>
      --dry-run             prints the runs and their traffic and stops
      --allow-busy          starts although other torrent clients run or the processor is busy
    """;

if (args is ["engine-host", string setup])
{
    return await EngineHost.RunAsync(setup);
}

if (args is ["fake-qbt", ..])
{
    return await FakeQBittorrent.RunAsync(args[1..]);
}

try
{
    if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
    {
        Console.WriteLine(Usage);
        return 0;
    }

    var options = new Options(args[1..]);
    return args[0] switch
    {
        "local" => await LocalAsync(options),
        "internet" => await InternetAsync(options),
        "torrents" => await CheckTorrentsAsync(options),
        "qbt-setup" => await SetUpQBittorrentAsync(options),
        "summary" => Summarize(options),
        "selftest" => await SelfTestAsync(options),
        _ => throw new UsageException($"Unknown command '{args[0]}'."),
    };
}
catch (UsageException e)
{
    Console.Error.WriteLine(e.Message);
    return 2;
}

static async Task<int> LocalAsync(Options options)
{
    List<Scenario> scenarios = [.. options.All("scenario", "smoke").Select(name =>
        Scenario.All.FirstOrDefault(s => s.Name == name) ?? throw new UsageException($"Unknown scenario '{name}'."))];
    if (options.Has("size"))
    {
        // Another name, so that a trial is never summarized together with the real scenario.
        string size = options.One("size", "");
        scenarios = [.. scenarios.Select(s => s with { Name = $"{s.Name}-{size}", TorrentSize = Units.ParseSize(size), IdleSeconds = 2 })];
    }

    List<Func<IBenchClient>> clients = Clients(options);
    int repeats = options.Number("repeats", 5);
    TimeSpan timeout = TimeSpan.FromMinutes(options.Number("timeout", 10));
    Console.WriteLine($"{scenarios.Count * clients.Count * repeats} runs, no internet traffic, up to "
        + $"{Units.Size(scenarios.Max(s => s.TotalSize))} on disk at a time, {Units.Size(scenarios.Sum(s => s.TotalSize) * clients.Count * repeats)} written in all");
    if (options.Has("dry-run"))
    {
        return 0;
    }

    await RequireQuietAsync(options);
    var workspace = new Workspace(options.One("work", Workspace.DefaultRoot));
    ResultWriter results = Results(options, workspace);
    var runner = new Runner(workspace, results);
    foreach (Scenario scenario in scenarios)
    {
        using var swarm = LocalSwarm.Start(scenario);
        string torrents = workspace.Create("torrents");
        try
        {
            var paths = new List<string>();
            foreach (SyntheticTorrent torrent in swarm.Torrents)
            {
                paths.Add(Path.Combine(torrents, torrent.Name + ".torrent"));
                await File.WriteAllBytesAsync(paths[^1], torrent.TorrentFile);
            }

            await RunBlocksAsync(runner, clients, repeats, TimeSpan.FromSeconds(2), () => new RunPlan(
                "local", scenario.Name, scenario.TotalSize, paths, scenario.IdleSeconds, timeout, Units.FreePort(), 0)
            {
                Swarm = swarm,
                Prepare = scenario.Preloaded
                    ? async save =>
                    {
                        foreach (SyntheticTorrent torrent in swarm.Torrents)
                        {
                            await torrent.WriteToAsync(Path.Combine(save, torrent.Name));
                        }
                    }
                    : null,
                Verify = async save =>
                {
                    foreach (SyntheticTorrent torrent in swarm.Torrents)
                    {
                        if (!await torrent.MatchesAsync(Path.Combine(save, torrent.Name)))
                        {
                            return false;
                        }
                    }

                    return true;
                },
            });
        }
        finally
        {
            await workspace.DeleteAsync(torrents);
        }
    }

    return Finish(runner, results, clients[0]().Name);
}

static async Task<int> InternetAsync(Options options)
{
    IReadOnlyList<InternetTorrent> known = Manifest(options);
    List<InternetTorrent> chosen = [.. options.All("torrent", [.. known.Select(t => t.Name)]).Select(name =>
        known.FirstOrDefault(t => t.Name == name) ?? throw new UsageException($"'{name}' is not in torrents.json."))];
    List<Func<IBenchClient>> clients = Clients(options);
    int repeats = options.Number("repeats", 4);
    int port = options.Number("port", 52500);
    long upload = Units.ParseSize(options.One("upload-limit", "1M"));
    TimeSpan timeout = TimeSpan.FromMinutes(options.Number("timeout", 60));
    TimeSpan cooldown = TimeSpan.FromSeconds(options.Number("cooldown", 120));
    if (upload is <= 0 or > int.MaxValue)
    {
        throw new UsageException("--upload-limit must be above 0: it bounds the traffic.");
    }

    var workspace = new Workspace(options.One("work", Workspace.DefaultRoot));
    string folder = workspace.Create("torrents");
    try
    {
        IReadOnlyList<FetchedTorrent> torrents = await InternetTorrents.FetchAsync(chosen, folder);
        PrintTorrents(torrents);
        int runs = torrents.Count * clients.Count * repeats;
        Console.WriteLine($"{runs} runs, {Units.Size((double)torrents.Sum(t => t.Size) * clients.Count * repeats)} down, at most "
            + $"{Units.Size(upload)}/s up while running, {runs * cooldown.TotalMinutes:0} min of pauses");
        if (options.Has("dry-run"))
        {
            return 0;
        }

        await RequireQuietAsync(options);
        if (!Units.IsFree(port))
        {
            throw new UsageException($"Port {port} is taken by another program.");
        }

        ResultWriter results = Results(options, workspace);
        var runner = new Runner(workspace, results);
        foreach (FetchedTorrent torrent in torrents)
        {
            await RunBlocksAsync(runner, clients, repeats, cooldown, () => new RunPlan(
                "internet", torrent.Source.Name, torrent.Size, [torrent.Path], 5, timeout, port, upload));
        }

        return Finish(runner, results, clients[0]().Name);
    }
    finally
    {
        await workspace.DeleteAsync(folder);
    }
}

// Neighbouring runs meet the same conditions, and turning every other block around (A B, B A) cancels a steady drift
// and any advantage of going second.
static async Task RunBlocksAsync(Runner runner, List<Func<IBenchClient>> clients, int repeats, TimeSpan pause, Func<RunPlan> plan)
{
    for (int block = 0; block < repeats; block++)
    {
        // Pairs of blocks start with another client each, so with three or more nobody is always in the middle.
        int turn = block / 2 % clients.Count;
        List<Func<IBenchClient>> order = [.. clients.Skip(turn), .. clients.Take(turn)];
        if (block % 2 == 1)
        {
            order.Reverse();
        }

        foreach (Func<IBenchClient> create in order)
        {
            if (runner.Runs.Count > 0)
            {
                await Task.Delay(pause);
            }

            await using IBenchClient client = create();
            await runner.RunAsync(plan(), block + 1, client);
        }
    }
}

static async Task<int> CheckTorrentsAsync(Options options)
{
    var workspace = new Workspace(options.One("work", Workspace.DefaultRoot));
    string folder = workspace.Create("torrents");
    try
    {
        PrintTorrents(await InternetTorrents.FetchAsync(Manifest(options), folder));
        return 0;
    }
    finally
    {
        await workspace.DeleteAsync(folder);
    }
}

static async Task<int> SetUpQBittorrentAsync(Options options)
{
    if (!options.Has("user-is-present"))
    {
        throw new UsageException(
            "qBittorrent will show its legal notice. Only the user may answer it: run this with the user at the computer "
            + "and add --user-is-present.");
    }

    var workspace = new Workspace(options.One("work", Workspace.DefaultRoot));
    string folder = workspace.Create("setup");
    try
    {
        await using var client = new QBittorrentClient(Profile(options, workspace), QBittorrentCommand(options));
        Console.WriteLine("Waiting up to 10 minutes for the user to answer the window of qBittorrent…");
        bool accepted = await client.SetUpAsync(new ClientSetup(folder, Units.FreePort(), LoopbackOnly: true, 0));
        Console.WriteLine(accepted ? "Answered; the profile is ready." : "The profile does not have the answer.");
        return accepted ? 0 : 1;
    }
    finally
    {
        await workspace.DeleteAsync(folder);
    }
}

static int Summarize(Options options)
{
    if (options.Plain.Count == 0)
    {
        throw new UsageException("summary <results folder>...");
    }

    // Every series counts its blocks from 1; only runs of the same series are neighbours.
    IEnumerable<RunResult> runs = options.Plain.SelectMany((folder, i) =>
        ResultWriter.Read(folder).Select(r => r with { Run = $"s{i + 1}-{r.Run}", Block = r.Block + 1000 * i }));
    Console.WriteLine(Summary.Write([.. runs], options.One("reference", "wintor:default")));
    return 0;
}

static async Task<int> SelfTestAsync(Options options)
{
    var workspace = new Workspace(options.One("work", Workspace.DefaultRoot));
    string folder = workspace.Create("selftest");
    int failed = 0;
    void Check(string what, bool passed)
    {
        failed += passed ? 0 : 1;
        Console.WriteLine($"{(passed ? "ok    " : "FAILED")} {what}");
    }

    try
    {
        Check("rank test: 5 against 5, fully apart", Math.Abs(Statistics.RankTest([1, 2, 3, 4, 5], [6, 7, 8, 9, 10]) - 2.0 / 252) < 1e-9);
        Check("rank test: the same values", Statistics.RankTest([1, 2, 3], [1, 2, 3]) == 1);
        Check("pair test: 6 of 6 the same way", Math.Abs(Statistics.PairTest([1.2, 1.3, 1.1, 1.4, 1.2, 1.5]) - 2.0 / 64) < 1e-9);

        string own = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "qBittorrent");
        bool refused = false;
        try
        {
            _ = new QBittorrentProfile(own);
        }
        catch (UsageException)
        {
            refused = true;
        }

        Check("the user's own profile is refused", refused);

        var profile = new QBittorrentProfile(Path.Combine(folder, "profile"));
        ProcessStartInfo fake = ChildProcess.Self("fake-qbt");
        var setup = new ClientSetup(Path.Combine(folder, "data"), Units.FreePort(), true, 0);
        await using (var client = new QBittorrentClient(profile, fake))
        {
            refused = false;
            try
            {
                await client.StartAsync(setup);
            }
            catch (UsageException)
            {
                refused = true;
            }

            Check("no start before the legal notice was answered", refused && !profile.LegalNoticeAccepted);
            Check("set-up waits for the answer and finds it", await client.SetUpAsync(setup));
        }

        // Both kinds of run, through the same code as a real series.
        using var swarm = LocalSwarm.Start(new Scenario("fake", 2, 16L << 20, 2));
        var paths = new List<string>();
        foreach (SyntheticTorrent torrent in swarm.Torrents)
        {
            paths.Add(Path.Combine(folder, torrent.Name + ".torrent"));
            await File.WriteAllBytesAsync(paths[^1], torrent.TorrentFile);
        }

        var results = new ResultWriter(Path.Combine(folder, "results"));
        var runner = new Runner(workspace, results);
        foreach (string mode in new[] { "local", "internet" })
        {
            await using var client = new QBittorrentClient(profile, fake);
            await runner.RunAsync(new RunPlan(mode, "fake", 32L << 20, paths, 2, TimeSpan.FromMinutes(1), Units.FreePort(), 1 << 20), 1, client);
            RunResult run = runner.Runs[^1];
            Check($"{mode} settings, start, add, progress, shutdown {run.Invalid}",
                run.CompleteSeconds is > 0.5 and < 5 && !run.Invalid.StartsWith("failed", StringComparison.Ordinal));
        }

        Check("the answer survives the clean-up between runs", profile.LegalNoticeAccepted);
        List<RunResult> read = ResultWriter.Read(results.Directory);
        Check("runs.csv reads back", read.SequenceEqual(runner.Runs));
        Check("the summary says it is a test", Summary.Write([.. read.Select(r => r with { Invalid = "" })], null).Contains("not a measurement"));
    }
    finally
    {
        await workspace.DeleteAsync(folder);
    }

    Console.WriteLine(failed == 0 ? "All passed." : $"{failed} failed.");
    return failed == 0 ? 0 : 1;
}

static int Finish(Runner runner, ResultWriter results, string reference)
{
    string summary = Summary.Write(runner.Runs, reference);
    File.WriteAllText(Path.Combine(results.Directory, "summary.md"), summary);
    Console.WriteLine();
    Console.WriteLine(summary);
    Console.WriteLine($"Results: {results.Directory}");
    return runner.Runs.All(r => r.Invalid.Length == 0) ? 0 : 1;
}

static async Task RequireQuietAsync(Options options)
{
    // Only looks at the list of processes; other clients are never touched.
    string[] others = [.. Process.GetProcesses().Select(p => p.ProcessName).Where(n =>
        n.Equals("qbittorrent", StringComparison.OrdinalIgnoreCase) || n.Equals("Wintor", StringComparison.OrdinalIgnoreCase))];
    double load = await ProcessProbe.SystemLoadAsync(TimeSpan.FromSeconds(5));
    string problem = string.Create(CultureInfo.InvariantCulture,
        $"{(others.Length > 0 ? $"Running: {string.Join(", ", others)}. " : "")}{(load > 0.10 ? $"The processor is {load:P0} busy. " : "")}");
    if (problem.Length == 0)
    {
        return;
    }

    if (!options.Has("allow-busy"))
    {
        throw new UsageException(problem + "The numbers would be worthless. Close them yourself, or pass --allow-busy to only try the tool.");
    }

    Console.WriteLine($"NOT A MEASUREMENT: {problem}");
}

static ResultWriter Results(Options options, Workspace workspace)
{
    string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    var results = new ResultWriter(Path.GetFullPath(options.One("out", Path.Combine(workspace.Root, "results", stamp))));
    File.WriteAllText(Path.Combine(results.Directory, "environment.json"), JsonSerializer.Serialize(new
    {
        started = DateTimeOffset.Now,
        arguments = Environment.GetCommandLineArgs().Skip(1),
        system = Environment.OSVersion.VersionString,
        runtime = Environment.Version.ToString(),
        processors = Environment.ProcessorCount,
        memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
        workDrive = Path.GetPathRoot(workspace.Root),
    }, new JsonSerializerOptions { WriteIndented = true }));
    return results;
}

static List<Func<IBenchClient>> Clients(Options options)
{
    var clients = new List<Func<IBenchClient>>();
    foreach (string name in options.All("client", "wintor:default"))
    {
        if (name == "qbittorrent")
        {
            QBittorrentProfile profile = Profile(options, new Workspace(options.One("work", Workspace.DefaultRoot)));
            if (!profile.LegalNoticeAccepted && !options.Has("dry-run"))
            {
                throw new UsageException("qBittorrent's legal notice has not been answered in the benchmark profile: the user has to do that, see qbt-setup.");
            }

            ProcessStartInfo command = QBittorrentCommand(options);
            clients.Add(() => new QBittorrentClient(profile, command));
        }
        else if (name.StartsWith("wintor:", StringComparison.Ordinal))
        {
            string variant = name["wintor:".Length..];
            EngineLimits limits = EngineLimits.Parse(variant);
            clients.Add(() => new WintorClient(variant, limits));
        }
        else
        {
            throw new UsageException($"Unknown client '{name}'.");
        }
    }

    return clients;
}

static QBittorrentProfile Profile(Options options, Workspace workspace) =>
    new(options.One("qbt-profile", Path.Combine(workspace.Root, "qbt-profile")));

static ProcessStartInfo QBittorrentCommand(Options options)
{
    string exe = options.One("qbt-exe", @"C:\Program Files\qBittorrent\qbittorrent.exe");
    return File.Exists(exe) ? new ProcessStartInfo(exe) : throw new UsageException($"{exe} does not exist.");
}

static IReadOnlyList<InternetTorrent> Manifest(Options options) =>
    InternetTorrents.Load(options.One("manifest", Path.Combine(AppContext.BaseDirectory, "torrents.json")));

static void PrintTorrents(IEnumerable<FetchedTorrent> torrents)
{
    foreach (FetchedTorrent t in torrents)
    {
        Console.WriteLine($"{t.Source.Name,-16} {Units.Size(t.Size),10}  {t.InfoHash}  web seeds: {t.WebSeeds}  {t.Source.Torrent}");
    }
}

/// <summary><c>--name value</c>, <c>--flag</c> and plain arguments.</summary>
internal sealed class Options
{
    private static readonly HashSet<string> Flags = ["dry-run", "allow-busy", "user-is-present"];

    private static readonly HashSet<string> Values =
    [
        "client", "scenario", "size", "torrent", "repeats", "upload-limit", "port", "cooldown", "timeout", "work", "out",
        "qbt-exe", "qbt-profile", "manifest", "reference",
    ];

    private readonly List<(string Name, string Value)> _options = [];

    public Options(string[] arguments)
    {
        for (int i = 0; i < arguments.Length; i++)
        {
            if (!arguments[i].StartsWith("--", StringComparison.Ordinal))
            {
                Plain.Add(arguments[i]);
                continue;
            }

            string name = arguments[i][2..];
            if (Flags.Contains(name))
            {
                _options.Add((name, ""));
            }
            else if (Values.Contains(name) && i + 1 < arguments.Length)
            {
                _options.Add((name, arguments[++i]));
            }
            else
            {
                throw new UsageException(Values.Contains(name) ? $"--{name} needs a value." : $"Unknown option --{name}.");
            }
        }
    }

    public List<string> Plain { get; } = [];

    public bool Has(string name) => _options.Any(o => o.Name == name);

    public string One(string name, string fallback) => _options.LastOrDefault(o => o.Name == name) is { Name: not null } found ? found.Value : fallback;

    public IReadOnlyList<string> All(string name, params string[] fallback)
    {
        List<string> values = [.. _options.Where(o => o.Name == name).Select(o => o.Value)];
        return values.Count > 0 ? values : fallback;
    }

    public int Number(string name, int fallback) =>
        !Has(name) ? fallback
        : int.TryParse(One(name, ""), CultureInfo.InvariantCulture, out int value) && value > 0 ? value
        : throw new UsageException($"--{name} needs a number above 0.");
}
