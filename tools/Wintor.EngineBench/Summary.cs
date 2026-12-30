using System.Globalization;
using System.Text;

namespace Wintor.EngineBench;

/// <summary>
/// Medians, spread and a verdict by rules fixed before the measurement (README.md, "What counts as a difference"): the
/// medians differ by the threshold or more, and chance alone would do that in less than 5 % of series.
/// </summary>
internal static class Summary
{
    // Lower is better for all of them. The internet is noisier, so only a larger difference in time counts there.
    private static readonly (string Title, Func<RunResult, double?> Value, double Local, double Internet)[] Metrics =
    [
        ("Time to 100 %, s", r => r.CompleteSeconds, 0.10, 0.20),
        ("Time to first data, s", r => r.FirstDataSeconds, 0.20, 0.30),
        ("CPU, s per GiB", r => r.CpuSecondsPerGiB, 0.15, 0.20),
        ("Peak private memory, MiB", r => r.PeakPrivateMiB, 0.20, 0.20),
        ("Peak private memory above the empty client, MiB", r => r.PeakPrivateMiB - r.EmptyPrivateMiB, 0.20, 0.20),
        ("Private memory when idle, MiB", r => r.IdlePrivateMiB, 0.20, 0.20),
    ];

    public static string Write(IReadOnlyList<RunResult> runs, string? reference)
    {
        var text = new StringBuilder("# Engine benchmark\n\n");
        List<RunResult> valid = [.. runs.Where(r => r.Invalid.Length == 0)];
        text.AppendLine($"{runs.Count} runs, {runs.Count - valid.Count} left out. Median [lowest – highest]; the ratio is to the reference client.");
        if (valid.Any(r => r.Client == "qbittorrent" && r.Description.Contains("-fake")))
        {
            text.AppendLine("\n**Contains runs of the stand-in qBittorrent: a test of the tool, not a measurement.**");
        }

        foreach (IGrouping<string, RunResult> scenario in valid.GroupBy(r => $"{r.Mode}: {r.Scenario}"))
        {
            List<string> clients = [.. scenario.Select(r => r.Client).Distinct()];
            string first = reference is not null && clients.Contains(reference) ? reference : clients[0];
            text.AppendLine($"\n## {scenario.Key}\n");
            text.AppendLine(reference is null || first == reference
                ? $"Reference: {first}\n"
                : $"Reference: {first}, because no run of {reference} counts here\n");
            text.AppendLine("| Metric | Client | Runs | Result | Ratio | p | Verdict |\n|---|---|---|---|---|---|---|");
            foreach (var metric in Metrics)
            {
                foreach (string client in clients.OrderBy(c => c != first))
                {
                    List<RunResult> own = [.. scenario.Where(r => r.Client == client && metric.Value(r) is not null)];
                    if (own.Count == 0)
                    {
                        continue;
                    }

                    double[] values = [.. own.Select(r => metric.Value(r)!.Value)];
                    string cells = "| | | ";
                    if (client != first)
                    {
                        double[] others = [.. scenario.Where(r => r.Client == first).Select(metric.Value).OfType<double>()];
                        if (others.Length > 0)
                        {
                            double threshold = own[0].Mode == "internet" ? metric.Internet : metric.Local;
                            cells = Verdict(
                                Statistics.Median(values) / Statistics.Median(others), Statistics.RankTest(values, others), threshold);
                        }
                    }

                    text.AppendLine(Invariant($"| {metric.Title} | {client} | {values.Length} | {Statistics.Median(values):0.##} [{values.Min():0.##} – {values.Max():0.##}] | {cells}|"));
                }
            }
        }

        AddInternetPairs(text, valid, reference);
        if (valid.Count < runs.Count)
        {
            text.AppendLine("\n## Left out\n");
            foreach (RunResult run in runs.Where(r => r.Invalid.Length > 0))
            {
                text.AppendLine($"- {run.Run}, {run.Scenario}, {run.Client}: {run.Invalid}");
            }
        }

        text.AppendLine("\n## Clients\n");
        foreach (var client in runs.Select(r => (r.Client, r.Description)).Distinct())
        {
            text.AppendLine($"- `{client.Client}`: {client.Description}");
        }

        return text.ToString();
    }

    /// <summary>All torrents together, each block's runs compared only with each other.</summary>
    private static void AddInternetPairs(StringBuilder text, List<RunResult> valid, string? reference)
    {
        List<RunResult> runs = [.. valid.Where(r => r.Mode == "internet" && r.CompleteSeconds is not null)];
        List<string> clients = [.. runs.Select(r => r.Client).Distinct()];
        if (clients.Count < 2)
        {
            return;
        }

        string first = reference is not null && clients.Contains(reference) ? reference : clients[0];
        text.AppendLine($"\n## internet: all torrents, pairs within a block\n\nTime to 100 %, reference: {first}\n");
        text.AppendLine("| Client | Pairs | Median ratio | p | Verdict |\n|---|---|---|---|---|");
        foreach (string client in clients.Where(c => c != first))
        {
            double[] ratios = [.. from a in runs
                                  where a.Client == client
                                  from b in runs
                                  where b.Client == first && b.Scenario == a.Scenario && b.Block == a.Block
                                  select a.CompleteSeconds!.Value / b.CompleteSeconds!.Value];
            if (ratios.Length > 0)
            {
                text.AppendLine($"| {client} | {ratios.Length} | {Verdict(Statistics.Median(ratios), Statistics.PairTest(ratios), 0.20)}|");
            }
        }
    }

    private static string Verdict(double ratio, double p, double threshold)
    {
        // 20 % slower and 20 % faster are the same distance: 1.2 and 1 / 1.2.
        bool large = ratio >= 1 + threshold || ratio <= 1 / (1 + threshold);
        string verdict = large && p < 0.05 ? ratio > 1 ? "worse" : "better"
            : large ? "unclear, more runs needed"
            : "no difference that matters";
        return Invariant($"{ratio:0.00} | {p:0.000} | {verdict} ");
    }

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
