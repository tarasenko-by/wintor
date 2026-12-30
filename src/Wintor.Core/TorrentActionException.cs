namespace Wintor.Core;

/// <summary>
/// An action on several torrents failed for some of them. The others were done: one torrent never stops the rest.
/// </summary>
public sealed class TorrentActionException(IReadOnlyList<TorrentFailure> failures)
    : Exception(string.Join(Environment.NewLine, failures.Select(f => f.Error.Message)), failures[0].Error)
{
    public IReadOnlyList<TorrentFailure> Failures { get; } = failures;

    /// <summary>Waits for all the actions and reports the failures of all of them together, not only the first.</summary>
    public static async Task WhenAllAsync(params Task[] actions)
    {
        try
        {
            await Task.WhenAll(actions);
        }
        catch (TorrentActionException)
        {
            List<Exception> errors = actions.Where(a => a.Exception is not null).SelectMany(a => a.Exception!.InnerExceptions).ToList();
            if (errors.FirstOrDefault(e => e is not TorrentActionException) is { } other)
            {
                throw other;
            }

            throw new TorrentActionException(errors.Cast<TorrentActionException>().SelectMany(e => e.Failures).ToList());
        }
    }
}

public sealed record TorrentFailure(string Id, Exception Error);
