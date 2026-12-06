namespace Wintor.Core;

/// <summary>
/// When to ask once for a Microsoft Store rating. Wintor asks at a happy moment — a torrent just finished while the
/// user is looking at the window — and only after it has proved itself: a few finished torrents and a few days of
/// use. It never asks twice, whatever the user answered.
/// </summary>
public static class ReviewPrompt
{
    /// <summary>Finished torrents before the question, the one that just finished included.</summary>
    public const int CompletionsNeeded = 3;

    /// <summary>Time since the first launch before the question.</summary>
    public static readonly TimeSpan MinimumUse = TimeSpan.FromDays(3);

    /// <summary>
    /// Call when a torrent finishes, after counting it in <paramref name="completedTorrents"/>. True means: ask now
    /// (and remember that it was asked before asking).
    /// </summary>
    /// <param name="alreadyAsked">The question was asked before (on any answer, or if it failed to open).</param>
    /// <param name="completedTorrents">Torrents finished since the first launch, this one included.</param>
    /// <param name="firstLaunch">When Wintor first ran, or null if unknown (then it does not ask yet).</param>
    /// <param name="now">The current time.</param>
    /// <param name="windowInForeground">The window is on screen and active, not hidden in the tray.</param>
    public static bool ShouldAsk(bool alreadyAsked, int completedTorrents, DateTimeOffset? firstLaunch,
        DateTimeOffset now, bool windowInForeground) =>
        !alreadyAsked
        && windowInForeground
        && completedTorrents >= CompletionsNeeded
        && firstLaunch is { } first
        && now - first >= MinimumUse;
}
