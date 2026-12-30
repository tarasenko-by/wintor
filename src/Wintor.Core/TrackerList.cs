namespace Wintor.Core;

/// <summary>
/// Trackers as people paste them: one address per line. A blank line starts the next tier, which clients turn to when no
/// tracker of the one above answers.
/// </summary>
public static class TrackerList
{
    /// <summary>The tiers; <paramref name="bad"/> is the first line that is no tracker address, or null.</summary>
    public static IReadOnlyList<IReadOnlyList<string>> Parse(string text, out string? bad)
    {
        bad = null;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tiers = new List<IReadOnlyList<string>>();
        var tier = new List<string>();
        // A TextBox separates its lines with \r alone.
        foreach (string line in text.ReplaceLineEndings("\n").Replace('\r', '\n').Split('\n').Select(l => l.Trim()).Append(""))
        {
            if (line.Length == 0)
            {
                if (tier.Count > 0)
                {
                    tiers.Add(tier);
                    tier = [];
                }
            }
            else if (!IsTracker(line))
            {
                bad ??= line;
            }
            else if (seen.Add(line))
            {
                tier.Add(line);
            }
        }

        return tiers;
    }

    private static bool IsTracker(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out Uri? uri) && uri.Scheme is ("http" or "https" or "udp") && uri.Host.Length > 0
        && !text.Any(char.IsWhiteSpace);
}
