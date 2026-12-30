using System.Runtime.ExceptionServices;

namespace Wintor.Core;

/// <summary>The actions of <see cref="ITorrentEngine"/> for one torrent. A failure is thrown as it is.</summary>
public static class TorrentEngineExtensions
{
    public static Task StartAsync(this ITorrentEngine engine, string id) => OneAsync(engine.StartAsync([id]));

    public static Task PauseAsync(this ITorrentEngine engine, string id) => OneAsync(engine.PauseAsync([id]));

    public static Task QueueAsync(this ITorrentEngine engine, string id) => OneAsync(engine.QueueAsync([id]));

    public static Task RemoveAsync(this ITorrentEngine engine, string id, bool deleteFiles) =>
        OneAsync(engine.RemoveAsync([id], deleteFiles));

    private static async Task OneAsync(Task action)
    {
        try
        {
            await action;
        }
        catch (TorrentActionException e)
        {
            ExceptionDispatchInfo.Throw(e.Failures[0].Error);
        }
    }
}
