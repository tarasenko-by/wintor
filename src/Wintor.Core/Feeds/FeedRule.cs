using System.Text.RegularExpressions;

namespace Wintor.Core.Feeds;

/// <summary>What to download from feeds by itself, and how to add it.</summary>
public sealed record FeedRule
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");

    public string Name { get; init; } = "";

    public bool IsEnabled { get; init; } = true;

    /// <summary>
    /// Every one of these words, in any order. Whole words, without case and accents: "one" is not in "phone". A star
    /// stands for the rest of a word ("1080*"), quotes keep words together ("pioneer one"). Empty: anything.
    /// </summary>
    public string Contains { get; init; } = "";

    /// <summary>None of these words.</summary>
    public string Excludes { get; init; } = "";

    /// <summary><see cref="Contains"/> and <see cref="Excludes"/> are regular expressions.</summary>
    public bool UseRegex { get; init; }

    /// <summary>In bytes. With a limit, items of an unknown size do not match.</summary>
    public long? MinSize { get; init; }

    public long? MaxSize { get; init; }

    /// <summary>
    /// Every feed, also ones added later. Its own switch and not an empty list: removing the only feed of a rule must
    /// not let the rule loose on all the others.
    /// </summary>
    public bool AllFeeds { get; init; }

    public IReadOnlyList<string> FeedIds { get; init; } = [];

    /// <summary>Null: the default folder.</summary>
    public string? SaveDirectory { get; init; }

    public string? Label { get; init; }

    public bool AddPaused { get; init; }

    /// <summary>Each episode of a show once, whoever released it. Does nothing for names without an episode number.</summary>
    public bool OncePerEpisode { get; init; } = true;

    /// <summary>With <see cref="OncePerEpisode"/>: a PROPER or REPACK is still downloaded after the first release.</summary>
    public bool ReplaceWithProper { get; init; }

    public bool AppliesTo(string feedId) => AllFeeds || FeedIds.Contains(feedId);
}

/// <summary>Whether a rule takes an item, and if not, why: the preview shows it.</summary>
public enum FeedMatch
{
    Matches,
    MissingWord,
    HasExcludedWord,
    TooSmall,
    TooLarge,
    SizeUnknown,
    NothingToDownload,

    /// <summary>The rule's regular expression has a mistake.</summary>
    InvalidPattern,

    /// <summary>The rule's regular expression takes too long; it was stopped.</summary>
    PatternTooSlow,

    /// <summary>Added before, maybe from another feed.</summary>
    AlreadyAdded,
    EpisodeAlreadyAdded,

    /// <summary>The same torrent as another item that matches, usually from another feed.</summary>
    SameTorrent,

    /// <summary>A rule higher in the list takes it.</summary>
    TakenByAnotherRule,
}

/// <summary>A rule made ready to look at many items. Not for several threads at once.</summary>
public sealed class FeedRuleMatcher
{
    /// <summary>For one item.</summary>
    public static readonly TimeSpan PatternTimeout = TimeSpan.FromMilliseconds(250);

    private readonly FeedRule _rule;
    private readonly List<Term> _contains = [];
    private readonly List<Term> _excludes = [];
    private readonly Regex? _containsPattern;
    private readonly Regex? _excludesPattern;
    private FeedMatch? _broken;

    public FeedRuleMatcher(FeedRule rule)
    {
        _rule = rule;
        if (!rule.UseRegex)
        {
            _contains = Term.Parse(rule.Contains);
            _excludes = Term.Parse(rule.Excludes);
        }
        else if (!TryCreate(rule.Contains, out _containsPattern) || !TryCreate(rule.Excludes, out _excludesPattern))
        {
            _broken = FeedMatch.InvalidPattern;
        }
    }

    /// <summary>For checking the field while the user types.</summary>
    public static bool IsValidPattern(string pattern) => TryCreate(pattern, out _);

    public FeedMatch Match(FeedItem item)
    {
        if (_broken is { } broken)
        {
            return broken;
        }

        FeedMatch words = _rule.UseRegex ? MatchPattern(item.Title) : MatchWords(item.Title);
        if (words != FeedMatch.Matches)
        {
            return words;
        }

        if (!item.CanDownload)
        {
            return FeedMatch.NothingToDownload;
        }

        bool hasMin = _rule.MinSize > 0, hasMax = _rule.MaxSize > 0;
        if (item.Size is not { } size)
        {
            return hasMin || hasMax ? FeedMatch.SizeUnknown : FeedMatch.Matches;
        }

        return hasMin && size < _rule.MinSize ? FeedMatch.TooSmall
            : hasMax && size > _rule.MaxSize ? FeedMatch.TooLarge
            : FeedMatch.Matches;
    }

    private FeedMatch MatchWords(string title)
    {
        List<string> words = FeedText.Words(title);
        return !_contains.TrueForAll(term => term.IsIn(words)) ? FeedMatch.MissingWord
            : _excludes.Exists(term => term.IsIn(words)) ? FeedMatch.HasExcludedWord
            : FeedMatch.Matches;
    }

    private FeedMatch MatchPattern(string title)
    {
        try
        {
            return _containsPattern?.IsMatch(title) == false ? FeedMatch.MissingWord
                : _excludesPattern?.IsMatch(title) == true ? FeedMatch.HasExcludedWord
                : FeedMatch.Matches;
        }
        catch (RegexMatchTimeoutException)
        {
            // Not tried on the rest: a feed of a thousand items would take minutes.
            _broken = FeedMatch.PatternTooSlow;
            return FeedMatch.PatternTooSlow;
        }
    }

    private static bool TryCreate(string pattern, out Regex? regex)
    {
        regex = null;
        if (string.IsNullOrWhiteSpace(pattern))
        {
            return true;
        }

        try
        {
            regex = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, PatternTimeout);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Words that stand next to each other; the last one may be only a beginning.</summary>
    private sealed record Term(List<string> Words, bool IsPrefix)
    {
        public static List<Term> Parse(string text)
        {
            var terms = new List<Term>();
            string[] parts = text.Split('"');
            for (int i = 0; i < parts.Length; i++)
            {
                // Every second part was between quotes.
                string[] pieces = i % 2 == 1 ? [parts[i]] : parts[i].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                foreach (string piece in pieces)
                {
                    List<string> words = FeedText.Words(piece);
                    if (words.Count > 0)
                    {
                        terms.Add(new Term(words, piece.TrimEnd().EndsWith('*')));
                    }
                }
            }

            return terms;
        }

        public bool IsIn(List<string> title)
        {
            for (int start = 0; start + Words.Count <= title.Count; start++)
            {
                int i = 0;
                while (i < Words.Count && (title[start + i] == Words[i]
                    || (IsPrefix && i == Words.Count - 1 && title[start + i].StartsWith(Words[i], StringComparison.Ordinal))))
                {
                    i++;
                }

                if (i == Words.Count)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
