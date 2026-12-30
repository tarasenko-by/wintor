using System.Reflection;
using MonoTorrent;
using MonoTorrent.Client;

namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// Where the files of a torrent lie. MonoTorrent's own way to change that moves them itself, one by one and without a
/// way back, and forgets the torrent's own folder. So this only tells it the new places.
/// </summary>
internal static class TorrentPaths
{
    private const BindingFlags Instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

    private static readonly PropertyInfo? SavePath = typeof(TorrentManager).GetProperty(nameof(TorrentManager.SavePath), Instance);
    private static readonly PropertyInfo? Folder = typeof(TorrentManager).GetProperty(nameof(TorrentManager.ContainingDirectory), Instance);
    private static readonly MethodInfo? UpdatePaths =
        typeof(TorrentManager).Assembly.GetType("MonoTorrent.Client.TorrentFileInfo")?.GetMethod("UpdatePaths", Instance);

    /// <summary>MonoTorrent still has what this uses.</summary>
    internal static bool IsSupported => SavePath?.SetMethod is not null && Folder?.SetMethod is not null && UpdatePaths is not null;

    /// <summary>The folder of the torrent's files when it is saved to <paramref name="savePath"/>, as MonoTorrent names it.</summary>
    public static string FolderIn(TorrentManager manager, string savePath) =>
        HasOwnFolder(manager) ? Path.Combine(savePath, Escape(manager.Torrent!.Name, Path.GetInvalidPathChars(), "")) : savePath;

    /// <summary>Where a file is below that folder.</summary>
    public static string PathInFolder(ITorrentManagerFile file)
    {
        string folder = Path.GetDirectoryName(file.Path) ?? "";
        return Path.Combine(Escape(folder, Path.GetInvalidPathChars(), ""), Escape(Path.GetFileName(file.Path), Path.GetInvalidFileNameChars(), "_"));
    }

    public static bool HasOwnFolder(TorrentManager manager) => manager is { HasMetadata: true, Files.Count: > 1 };

    /// <summary>Only for a stopped torrent, by the holder of its gate.</summary>
    public static void Set(TorrentManager manager, string savePath, string folder)
    {
        if (!IsSupported)
        {
            throw new NotSupportedException("This version of MonoTorrent keeps its paths elsewhere.");
        }

        SavePath!.SetValue(manager, savePath);
        if (!manager.HasMetadata)
        {
            return;
        }

        Folder!.SetValue(manager, folder);
        foreach (ITorrentManagerFile file in manager.Files)
        {
            string path = Path.Combine(folder, PathInFolder(file));
            UpdatePaths!.Invoke(file, [(path, path, path)]);
        }
    }

    /// <summary>
    /// After a restart MonoTorrent knows where each file is, but takes the torrent's own folder for the one it would have
    /// made, although the user may have renamed it.
    /// </summary>
    public static void RestoreFolder(TorrentManager manager)
    {
        if (!HasOwnFolder(manager))
        {
            return;
        }

        string path = manager.Files[0].FullPath;
        string inside = Path.DirectorySeparatorChar + PathInFolder(manager.Files[0]);
        if (path.EndsWith(inside, StringComparison.OrdinalIgnoreCase))
        {
            string folder = path[..^inside.Length];
            if (!string.Equals(folder, manager.ContainingDirectory, StringComparison.OrdinalIgnoreCase))
            {
                Folder?.SetValue(manager, folder);
            }
        }
    }

    // The same as MonoTorrent does it.
    private static string Escape(string name, char[] invalid, string around) =>
        invalid.Aggregate(name, (n, c) => n.Contains(c) ? n.Replace($"{c}", around + Convert.ToString(c, 16) + around) : n);
}
