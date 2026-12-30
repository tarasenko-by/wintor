namespace Wintor.Core.Feeds;

/// <summary>A first guess at a rule's words, for "download ones like this". The user sees and changes it.</summary>
public static class FeedRuleSuggestion
{
    private const int MaxWords = 5;

    /// <summary>
    /// The show for an episode, else the words before the first number: "Ubuntu-24.04-desktop" is "ubuntu", and the
    /// next version is found too.
    /// </summary>
    public static string GetWords(string title)
    {
        List<string> words = FeedText.Words(EpisodeInfo.Parse(title) is { Show.Length: > 0 } episode ? episode.Show : title);
        List<string> name = words.TakeWhile(word => !word.Any(char.IsDigit)).Take(MaxWords).ToList();
        return string.Join(' ', name.Count > 0 ? name : words.Take(1));
    }
}
