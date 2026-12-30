namespace Wintor.Core;

/// <summary>Makes .torrent files. Apart from <see cref="ITorrentEngine"/>: it needs no running engine and changes no torrent.</summary>
public interface ITorrentCreator
{
    /// <summary>
    /// Reads the files and writes the .torrent. Nothing is left behind when it fails or is cancelled, and a file it was to
    /// replace is still the old one then.
    /// </summary>
    /// <param name="progress">How much is read, 0.0 to 1.0; called often, from any thread and not always in order.</param>
    /// <returns>
    /// The folder to give <see cref="ITorrentEngine.AddTorrentFileAsync"/> to seed it: there the engine finds the very
    /// files the torrent was made of and downloads nothing.
    /// </returns>
    /// <exception cref="TorrentCreateException">For what the user can put right.</exception>
    Task<string> CreateAsync(TorrentCreateRequest request, Action<double>? progress = null, CancellationToken cancellationToken = default);
}

/// <param name="SourcePath">The file or folder to share. A folder is taken with its subfolders, without hidden files.</param>
/// <param name="TorrentPath">Where to write the .torrent; an existing file is replaced.</param>
public sealed record TorrentCreateRequest(string SourcePath, string TorrentPath)
{
    /// <summary>Tiers of tracker addresses (<see cref="TrackerList"/>); none is fine, peers then meet through DHT.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Trackers { get; init; } = [];

    /// <summary>Peers only from the trackers: no DHT, no peer exchange.</summary>
    public bool IsPrivate { get; init; }

    public string Comment { get; init; } = "";

    /// <summary>Where the .torrent goes unless the user says otherwise: next to what it describes. Null for a whole drive.</summary>
    public static string? DefaultTorrentPath(string sourcePath)
    {
        string path = Path.TrimEndingDirectorySeparator(sourcePath);
        string name = Path.GetFileName(path);
        return name.Length > 0 && Path.GetDirectoryName(path) is { Length: > 0 } folder ? Path.Combine(folder, name + ".torrent") : null;
    }

    /// <summary>"film.torrent", or "film (2).torrent" when that is taken.</summary>
    public static string FreePath(string path, Func<string, bool> exists)
    {
        string free = path;
        for (int i = 2; exists(free); i++)
        {
            free = Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)} ({i}){Path.GetExtension(path)}");
        }

        return free;
    }
}

public enum TorrentCreateProblem
{
    /// <summary>No such file or folder, or a whole drive: a torrent needs a name.</summary>
    NoSource,

    /// <summary>No files, or only empty ones.</summary>
    NothingToShare,

    /// <summary>The .torrent would lie in the very folder it describes and become a part of it.</summary>
    SavedInsideSource,
}

public sealed class TorrentCreateException(TorrentCreateProblem problem) : Exception(problem.ToString())
{
    public TorrentCreateProblem Problem => problem;
}
