using MonoTorrent;
using MonoTorrent.BEncoding;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent;

/// <summary><see cref="ITorrentCreator"/> on MonoTorrent's TorrentCreator.</summary>
public sealed class MonoTorrentCreator : ITorrentCreator
{
    // Listing the folder and starting to read can take a while: never on the caller's thread.
    public Task<string> CreateAsync(TorrentCreateRequest request, Action<double>? progress = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => CreateCoreAsync(request, progress, cancellationToken), cancellationToken);

    private static async Task<string> CreateCoreAsync(TorrentCreateRequest request, Action<double>? progress, CancellationToken cancellationToken)
    {
        string source = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.SourcePath));
        string target = Path.GetFullPath(request.TorrentPath);
        bool isFolder = Directory.Exists(source);
        if (Path.GetFileName(source).Length == 0 || (!isFolder && !File.Exists(source)))
        {
            throw new TorrentCreateException(TorrentCreateProblem.NoSource);
        }

        if (string.Equals(target, source, StringComparison.OrdinalIgnoreCase)
            || (isFolder && target.StartsWith(source + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
        {
            throw new TorrentCreateException(TorrentCreateProblem.SavedInsideSource);
        }

        TorrentFileSource files;
        try
        {
            files = new TorrentFileSource(source, ignoreHidden: isFolder);
        }
        catch (ArgumentException)
        {
            throw new TorrentCreateException(TorrentCreateProblem.NothingToShare); // MonoTorrent refuses a folder without files
        }

        if (files.Files.Sum(f => f.Length) == 0)
        {
            throw new TorrentCreateException(TorrentCreateProblem.NothingToShare);
        }

        // Version 1 only: every client reads it, and so do Wintor's magnet links and info hashes.
        var creator = new TorrentCreator(TorrentType.V1Only)
        {
            CreatedBy = "Wintor",
            Private = request.IsPrivate,
            PieceLength = TorrentCreator.RecommendedPieceSize(files.Files),
        };
        if (request.Comment.Trim() is { Length: > 0 } comment)
        {
            creator.Comment = comment;
        }

        if (request.Trackers.FirstOrDefault()?.FirstOrDefault() is { } first)
        {
            // Old clients read only the single address, the others the list of tiers.
            creator.Announce = first;
            creator.Announces.AddRange(request.Trackers.Select(tier => tier.ToList()));
        }

        if (progress is not null)
        {
            creator.Hashed += (_, e) => progress(e.OverallCompletion);
        }

        BEncodedDictionary torrent = await creator.CreateAsync(files, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        string temporary = target + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            await File.WriteAllBytesAsync(temporary, torrent.Encode(), cancellationToken);
            File.Move(temporary, target, overwrite: true);
        }
        finally
        {
            File.Delete(temporary); // does nothing when it was moved
        }

        // MonoTorrent makes a folder of the torrent's name only for more than one file: a folder with a single file is
        // looked for right in the save folder.
        return isFolder && files.Files.Count() == 1 ? source : Path.GetDirectoryName(source)!;
    }
}
