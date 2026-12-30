using System.Reflection;
using MonoTorrent;
using MonoTorrent.Client;

namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// Keeps torrents with both v1 and v2 hashes from waiting for peers they do not need. Without the v2 hashes of its
/// pieces MonoTorrent neither downloads nor seeds a torrent until a peer that speaks BEP 52 sends them, although a
/// hybrid can be checked with its v1 hashes alone, as every v1 client does. They are missing after a magnet link, and
/// after a restart in torrents added by older versions of Wintor.
/// </summary>
internal static class HybridTorrents
{
    private static readonly PropertyInfo? MissingHashes =
        typeof(TorrentManager).GetProperty("PendingV2PieceHashes", BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>For every torrent, before it starts for the first time.</summary>
    public static void DoWithoutV2Hashes(TorrentManager manager)
    {
        if (!manager.HasMetadata)
        {
            // At once, on the thread that has just set the metadata: right after that the torrent starts and looks which
            // hashes are missing.
            _ = manager.WaitForMetadataAsync().ContinueWith(
                _ => DoWithoutV2Hashes(manager), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously | TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }
        else if (manager.InfoHashes.IsHybrid)
        {
            (MissingHashes?.GetValue(manager) as BitField)?.SetAll(false);
        }
    }

    /// <summary>
    /// Loads what a restored torrent already has. MonoTorrent saves that with one of the two hashes of a hybrid and then
    /// takes it for another torrent's, so it would check all files at every launch.
    /// </summary>
    public static async Task LoadFastResumeAsync(TorrentManager manager, EngineSettings settings)
    {
        if (manager.HashChecked || !manager.HasMetadata || !manager.InfoHashes.IsHybrid
            || !FastResume.TryLoad(settings.GetFastResumePath(manager.InfoHashes), out FastResume? saved)
            || saved.InfoHashes.V1OrV2 != manager.InfoHashes.V1OrV2
            || saved.Bitfield.Length != manager.Bitfield.Length)
        {
            return;
        }

        await manager.LoadFastResumeAsync(new FastResume(manager.InfoHashes, saved.Bitfield, saved.UnhashedPieces));
    }
}
