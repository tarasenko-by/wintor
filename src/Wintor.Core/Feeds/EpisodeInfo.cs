using System.Globalization;
using System.Text.RegularExpressions;

namespace Wintor.Core.Feeds;

/// <summary>
/// Which episode of which show a release is, from names like "Pioneer.One.S01E02.720p" or "Pioneer One 1x02". A
/// whole season ("S01") or an episode without a season is not one.
/// </summary>
/// <param name="Show">The words before the number, in lower case; empty when the name starts with the number.</param>
/// <param name="Revision">0 for the first release, 1 for PROPER, REPACK or v2, and up.</param>
public sealed partial record EpisodeInfo(string Show, int Season, int FirstEpisode, int LastEpisode, int Revision)
{
    // "S01E01-E03" is three episodes; a bigger span is a number that only looks like one.
    private const int MaxSpan = 50;

    /// <summary>One key for each episode of the release.</summary>
    public IReadOnlyList<string> Keys => Enumerable.Range(FirstEpisode, LastEpisode - FirstEpisode + 1)
        .Select(episode => string.Create(CultureInfo.InvariantCulture, $"{Show}|{Season}|{episode}"))
        .ToList();

    public static EpisodeInfo? Parse(string title)
    {
        Match match = Standard().Match(title);
        if (!match.Success)
        {
            match = Cross().Match(title);
        }

        if (!match.Success)
        {
            return null;
        }

        int first = Number(match.Groups["episode"].Value);
        int last = first;
        foreach (Capture capture in match.Groups["last"].Captures)
        {
            int next = Number(capture.Value);
            if (next > last && next - first <= MaxSpan)
            {
                last = next;
            }
        }

        string show = string.Join(' ', FeedText.Words(LeadingGroup().Replace(title[..match.Index], "")));
        return new EpisodeInfo(show, Number(match.Groups["season"].Value), first, last,
            GetRevision(title[(match.Index + match.Length)..], match.Groups["version"].Value));
    }

    private static int GetRevision(string rest, string version)
    {
        int revision = version.Length > 0 ? Math.Max(Number(version) - 1, 0) : 0;
        List<string> words = FeedText.Words(rest);
        foreach (string word in words)
        {
            foreach (string mark in new[] { "proper", "repack", "rerip" })
            {
                if (word == mark)
                {
                    revision = Math.Max(revision, words.Contains("real") ? 2 : 1);
                }
                else if (word.Length == mark.Length + 1 && word.StartsWith(mark, StringComparison.Ordinal) && char.IsAsciiDigit(word[^1]))
                {
                    revision = Math.Max(revision, word[^1] - '0');
                }
            }
        }

        return revision;
    }

    private static int Number(string digits) => int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);

    [GeneratedRegex(@"(?<![\p{L}\p{N}])S(?<season>[0-9]{1,4})[ ._-]?E(?<episode>[0-9]{1,4})(?:(?:[ ._]?-?[ ._]?E|-)(?<last>[0-9]{1,4}))*(?:v(?<version>[0-9]))?(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Standard();

    // Two digits at least after the "x", which is Cyrillic in some names: "16x9" is not an episode.
    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?<season>[0-9]{1,2})[xх×](?<episode>[0-9]{2,3})(?:-(?:[0-9]{1,2}[xх×])?(?<last>[0-9]{2,3}))?(?:v(?<version>[0-9]))?(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Cross();

    [GeneratedRegex(@"^(?:\s*\[[^\]]*\])+")]
    private static partial Regex LeadingGroup();
}
