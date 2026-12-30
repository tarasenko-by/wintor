using System.Globalization;
using System.Text;

namespace Wintor.EngineBench;

internal sealed record Sample(
    string Run, string Phase, double Seconds, ClientState State, ProcessUsage Usage);

/// <summary>One line of runs.csv. Seconds count from the moment the torrent is handed to the client.</summary>
internal sealed record RunResult
{
    public required string Run { get; init; }
    public required string Mode { get; init; }
    public required string Scenario { get; init; }
    public required int Block { get; init; }
    public required string Client { get; init; }
    public required string Started { get; init; }
    public string Description { get; set; } = "";
    public long Bytes { get; set; }
    public double? FirstDataSeconds { get; set; }

    /// <summary>Local runs: when the seeders sent the last block. Only hashing, writing and reporting come after it.</summary>
    public double? LastDataSeconds { get; set; }
    public double? CompleteSeconds { get; set; }
    public double? MiBPerSecond { get; set; }
    public double? CpuSecondsPerGiB { get; set; }
    public double? EmptyPrivateMiB { get; set; }
    public double? PeakPrivateMiB { get; set; }
    public double? PeakWorkingSetMiB { get; set; }
    public double? IdlePrivateMiB { get; set; }
    public double? IdleCpuPercent { get; set; }
    public double? DiskReadGiB { get; set; }
    public double? DiskWrittenGiB { get; set; }
    public double? MedianPeers { get; set; }
    public int MaxPeers { get; set; }
    public long Uploaded { get; set; }

    /// <summary>Other programs while the client has nothing to do. Decides whether the run counts.</summary>
    public double BackgroundCpuPercent { get; set; }

    /// <summary>
    /// The same during the download. Only for information: the system's network work and the antivirus scan of what the
    /// client writes are in it too.
    /// </summary>
    public double OtherCpuPercent { get; set; }

    /// <summary>Empty = counts. Otherwise why the run is left out of the summary; decided by rules, never by its speed.</summary>
    public string Invalid { get; set; } = "";
}

internal sealed class ResultWriter
{
    private static readonly System.Reflection.PropertyInfo[] Columns = typeof(RunResult).GetProperties();
    private readonly string _samples;
    private readonly string _runs;

    public ResultWriter(string directory)
    {
        Directory = directory;
        System.IO.Directory.CreateDirectory(directory);
        _samples = Path.Combine(directory, "samples.csv");
        _runs = Path.Combine(directory, "runs.csv");
        File.WriteAllText(_samples,
            "run,phase,seconds,received,done,total,shown_download_rate,shown_upload_rate,uploaded,peers,seeds,complete,"
            + "cpu_seconds,working_set,private_bytes,process_read,process_written,disk_read,disk_written,other_cpu\n");
        File.WriteAllText(_runs, string.Join(',', Columns.Select(c => c.Name)) + "\n");
    }

    public string Directory { get; }

    public void Add(IEnumerable<Sample> samples)
    {
        var text = new StringBuilder();
        foreach (Sample s in samples)
        {
            text.AppendJoin(',', new object[]
            {
                s.Run, s.Phase, Math.Round(s.Seconds, 3), s.State.Received, s.State.Done, s.State.Total, s.State.DownloadRate,
                s.State.UploadRate, s.State.Uploaded, s.State.Peers, s.State.Seeds, s.State.Complete,
                Math.Round(s.Usage.CpuSeconds, 3), s.Usage.WorkingSet, s.Usage.PrivateBytes, s.Usage.FileRead,
                s.Usage.FileWritten, s.Usage.DiskRead, s.Usage.DiskWritten, Math.Round(s.Usage.OtherCpu, 4),
            }.Select(Cell)).Append('\n');
        }

        File.AppendAllText(_samples, text.ToString());
    }

    public void Add(RunResult result) =>
        File.AppendAllText(_runs, string.Join(',', Columns.Select(c => Cell(c.GetValue(result)))) + "\n");

    /// <summary>Reads runs.csv back, so a series can be summarized again or together with others.</summary>
    public static List<RunResult> Read(string directory)
    {
        List<List<string>> rows = [.. File.ReadAllLines(Path.Combine(directory, "runs.csv")).Select(Split)];
        List<string> header = rows[0];
        return [.. rows.Skip(1).Select(row =>
        {
            string Text(string name) => row[header.IndexOf(name)];
            var result = new RunResult
            {
                Run = Text("Run"), Mode = Text("Mode"), Scenario = Text("Scenario"), Client = Text("Client"),
                Started = Text("Started"), Block = int.Parse(Text("Block"), CultureInfo.InvariantCulture),
            };
            foreach (System.Reflection.PropertyInfo column in Columns.Where(c => Text(c.Name).Length > 0))
            {
                Type type = Nullable.GetUnderlyingType(column.PropertyType) ?? column.PropertyType;
                column.SetValue(result, Convert.ChangeType(Text(column.Name), type, CultureInfo.InvariantCulture));
            }

            return result;
        })];
    }

    private static string Cell(object? value)
    {
        string text = Convert.ToString(value, CultureInfo.InvariantCulture)?.ReplaceLineEndings(" ") ?? "";
        return text.Contains(',') || text.Contains('"') ? $"\"{text.Replace("\"", "\"\"")}\"" : text;
    }

    private static List<string> Split(string line)
    {
        var cells = new List<string>();
        var cell = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            if (line[i] == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"')
                {
                    cell.Append(line[++i]);
                }
                else
                {
                    quoted = !quoted;
                }
            }
            else if (line[i] == ',' && !quoted)
            {
                cells.Add(cell.ToString());
                cell.Clear();
            }
            else
            {
                cell.Append(line[i]);
            }
        }

        cells.Add(cell.ToString());
        return cells;
    }
}
