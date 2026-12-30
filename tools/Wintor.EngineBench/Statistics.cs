namespace Wintor.EngineBench;

internal static class Statistics
{
    public static double Median(IReadOnlyCollection<double> values)
    {
        double[] sorted = [.. values.Order()];
        int half = sorted.Length / 2;
        return sorted.Length == 0 ? double.NaN : sorted.Length % 2 == 1 ? sorted[half] : (sorted[half - 1] + sorted[half]) / 2;
    }

    /// <summary>
    /// How likely a rank difference at least this large is when both sides are the same (exact Mann-Whitney test, two
    /// sided). Needs no assumption about how the times are distributed. Five runs each reach 0.008 at best.
    /// </summary>
    public static double RankTest(IReadOnlyList<double> a, IReadOnlyList<double> b)
    {
        double[] all = [.. a, .. b];
        double[] ranks = [.. all.Select(v => all.Count(o => o < v) + (all.Count(o => o == v) + 1) / 2.0)];
        double expected = a.Count * (all.Length + 1) / 2.0;
        double observed = Math.Abs(ranks.Take(a.Count).Sum() - expected);
        long total = 0, extreme = 0;
        Choose(0, a.Count, 0);
        return total == 0 ? 1 : (double)extreme / total;

        void Choose(int from, int left, double sum)
        {
            if (left == 0)
            {
                total++;
                extreme += Math.Abs(sum - expected) >= observed - 1e-9 ? 1 : 0;
                return;
            }

            for (int i = from; i <= ranks.Length - left; i++)
            {
                Choose(i + 1, left - 1, sum + ranks[i]);
            }
        }
    }

    /// <summary>
    /// The same question for pairs of neighbouring runs (exact sign-flip test on the logarithm of their ratios): only
    /// the difference within a pair counts, not that one torrent or hour is faster than another.
    /// </summary>
    public static double PairTest(IReadOnlyList<double> ratios)
    {
        double[] logs = [.. ratios.Select(r => Math.Log(r)).Take(20)];
        if (logs.Length == 0)
        {
            return 1;
        }

        double observed = Math.Abs(logs.Sum());
        int extreme = 0;
        for (int signs = 0; signs < 1 << logs.Length; signs++)
        {
            double sum = 0;
            for (int i = 0; i < logs.Length; i++)
            {
                sum += (signs >> i & 1) == 0 ? logs[i] : -logs[i];
            }

            extreme += Math.Abs(sum) >= observed - 1e-9 ? 1 : 0;
        }

        return (double)extreme / (1 << logs.Length);
    }
}
