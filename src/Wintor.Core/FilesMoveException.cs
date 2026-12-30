namespace Wintor.Core;

/// <summary>Why files could not be moved, or not be used from where they are said to be.</summary>
public enum FilesMoveProblem
{
    /// <summary>The new folder has files of these names already. They are never replaced.</summary>
    AlreadyThere,

    /// <summary>The drive of the new folder has too little space.</summary>
    NotEnoughSpace,

    /// <summary>Another program (a player, say) has a file open.</summary>
    InUse,

    /// <summary>Windows denied access to a file or folder.</summary>
    NoAccess,

    /// <summary>None of the torrent's files are in the folder they are said to be in.</summary>
    NotFound,

    /// <summary>The folder has a file of the right name that cannot be the torrent's: its size is another one.</summary>
    Different,

    /// <summary>Any other failure.</summary>
    Other,
}

/// <summary>Files stay where they were, all of them, and the torrent goes on with them.</summary>
/// <param name="path">The file or folder it is about.</param>
public sealed class FilesMoveException(FilesMoveProblem problem, string path, Exception? inner = null)
    : IOException(inner?.Message ?? $"{problem}: {path}", inner)
{
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorFileExists = 80;
    private const int ErrorAlreadyExists = 183;

    public FilesMoveProblem Problem { get; } = problem;

    public string Path { get; } = path;

    /// <summary>With <see cref="FilesMoveProblem.NotEnoughSpace"/>, in bytes.</summary>
    public long Needed { get; init; }

    public long Free { get; init; }

    public static FilesMoveException From(Exception exception, string path)
    {
        if (exception is FilesMoveException already)
        {
            return already;
        }

        int code = exception is IOException ? exception.HResult & 0xFFFF : 0;
        FilesMoveProblem problem = code switch
        {
            ErrorSharingViolation or ErrorLockViolation => FilesMoveProblem.InUse,
            ErrorFileExists or ErrorAlreadyExists => FilesMoveProblem.AlreadyThere,
            _ => TorrentProblems.Classify(exception) switch
            {
                TorrentProblem.DiskFull => FilesMoveProblem.NotEnoughSpace,
                TorrentProblem.NoAccess => FilesMoveProblem.NoAccess,
                _ => FilesMoveProblem.Other,
            },
        };
        return new FilesMoveException(problem, path, exception);
    }
}
