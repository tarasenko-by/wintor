using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Wintor.Core;

/// <summary>How far a move is. Whoever runs it writes this down before each step, so that it can be picked up after a crash.</summary>
public enum FilesMoveStep
{
    /// <summary>Nothing has happened to the files.</summary>
    Waiting,

    /// <summary>Copies are made beside their future places. The files themselves are untouched.</summary>
    Copying,

    /// <summary>The files get their new places. From here on it only goes forward, or all the way back.</summary>
    Placing,

    /// <summary>The torrent uses the new files; what is left of the old ones is deleted.</summary>
    Cleaning,
}

/// <param name="Length">Of the old file when the move began.</param>
/// <param name="Changed">When the old file was last changed, then.</param>
public sealed record MovedFile(string From, string To, long Length, DateTime Changed);

/// <summary>
/// Moves the files of a torrent so that at no moment, a power cut included, any of them is missing in both places: on
/// one drive they are renamed; to another they are copied under temporary names, and the old ones are deleted only when
/// the torrent uses the new ones. Nothing that was in the new folder is ever replaced.
/// </summary>
public sealed class FilesMove
{
    private const string CopySuffix = ".wintor-moving";
    private const int BufferSize = 1024 * 1024;

    public required string Id { get; init; }

    /// <summary>The folder the user chose.</summary>
    public required string SavePath { get; init; }

    public FilesMoveStep Step { get; set; }

    public List<MovedFile> Files { get; set; } = [];

    /// <summary>To another drive: copied and then deleted, not renamed.</summary>
    public bool Copies { get; set; }

    /// <summary>The torrent's own folder in the old place, deleted when it ends up empty; null for a single file.</summary>
    public string? OldFolder { get; set; }

    /// <summary>The same in the new place, if the move made it; deleted when the move is given up.</summary>
    public string? MadeFolder { get; set; }

    [JsonIgnore]
    public long Total => Files.Sum(f => f.Length);

    /// <summary>
    /// Whether a file can go from one folder to the other without being copied. When Windows cannot tell, it is copied,
    /// which is right in any case.
    /// </summary>
    public static bool IsSameDrive(string from, string to) =>
        DriveOf(from) is { } drive && string.Equals(drive, DriveOf(to), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Finds what stands in the way, before anything is touched. Copies of an earlier run count as done.
    /// </summary>
    public void Check(Func<string, long?>? freeSpace = null)
    {
        foreach (MovedFile file in Files)
        {
            if (File.Exists(file.To) || Directory.Exists(file.To))
            {
                throw new FilesMoveException(FilesMoveProblem.AlreadyThere, file.To);
            }
        }

        if (Copies)
        {
            long needed = Files.Where(f => !IsCopied(f)).Sum(f => f.Length);
            if ((freeSpace ?? FreeSpace)(SavePath) is { } free && free < needed)
            {
                throw new FilesMoveException(FilesMoveProblem.NotEnoughSpace, SavePath) { Needed = needed, Free = free };
            }
        }
        else
        {
            // Better now than when half of them are in the new place.
            foreach (MovedFile file in Files)
            {
                Try(file.From, () => File.Open(file.From, FileMode.Open, FileAccess.Read, FileShare.None).Dispose());
            }
        }
    }

    /// <summary>
    /// Makes the copies. Called off or failed, they stay for the next time, or for <see cref="GiveUp"/>.
    /// </summary>
    public async Task CopyAsync(Action<double> progress, CancellationToken cancellationToken)
    {
        if (!Copies)
        {
            return;
        }

        long total = Math.Max(Total, 1);
        long done = 0;
        var buffer = new byte[BufferSize];
        foreach (MovedFile file in Files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCopied(file))
            {
                string path = file.From;
                try
                {
                    await using (FileStream from = await OpenAsync(file.From, cancellationToken))
                    {
                        path = file.To;
                        Directory.CreateDirectory(Path.GetDirectoryName(file.To)!);
                        await using var to = new FileStream(CopyOf(file), FileMode.Create, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous);
                        long copied = 0;
                        for (int read; (read = await from.ReadAsync(buffer, cancellationToken)) > 0;)
                        {
                            await to.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            copied += read;
                            progress((double)Math.Min(done + copied, total) / total);
                        }

                        if (copied != file.Length)
                        {
                            throw new IOException($"{file.From} changed while it was copied.");
                        }

                        // Past the cache of Windows: the old file is deleted on the strength of this one.
                        to.Flush(flushToDisk: true);
                    }

                    // Last, and thereby the sign that the copy is whole.
                    File.SetLastWriteTimeUtc(CopyOf(file), file.Changed);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw FilesMoveException.From(e, path);
                }
            }

            done += file.Length;
            progress((double)done / total);
        }
    }

    /// <summary>
    /// Gives the files their new places. Can be called again after a crash in the middle. When it fails, everything is
    /// back in the old place.
    /// </summary>
    public void Place()
    {
        try
        {
            foreach (MovedFile file in Files)
            {
                string from = Copies ? CopyOf(file) : file.From;
                if (File.Exists(from))
                {
                    Try(file.To, () =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file.To)!);
                        File.Move(from, file.To);
                    });
                }
                else if (!File.Exists(file.To))
                {
                    throw new FilesMoveException(FilesMoveProblem.Other, file.To, new FileNotFoundException(null, file.To));
                }
            }
        }
        catch
        {
            GiveUp();
            throw;
        }
    }

    /// <summary>
    /// Takes the move back, as long as the torrent does not use the new files. Only undoes what this move did.
    /// </summary>
    public void GiveUp()
    {
        foreach (MovedFile file in Files)
        {
            if (!Copies)
            {
                if (Step == FilesMoveStep.Placing && !File.Exists(file.From) && File.Exists(file.To))
                {
                    Try(file.From, () =>
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(file.From)!);
                        File.Move(file.To, file.From);
                    });
                }

                continue;
            }

            if (File.Exists(CopyOf(file)))
            {
                Try(CopyOf(file), () => File.Delete(CopyOf(file)));
            }
            else if (Step == FilesMoveStep.Placing && IsUnchanged(file.From, file) && IsUnchanged(file.To, file))
            {
                Try(file.To, () => File.Delete(file.To));
            }
        }

        if (MadeFolder is not null)
        {
            DeleteEmptyFolders(Files.Select(f => f.To), MadeFolder);
        }
    }

    /// <summary>
    /// Deletes the old files. False when some are still there, because another program has them open: try again later.
    /// One that changed since it was copied, or whose new file is gone, is left alone.
    /// </summary>
    public bool Clean()
    {
        bool all = true;
        foreach (MovedFile file in Files.Where(f => Copies && IsUnchanged(f.From, f) && File.Exists(f.To)))
        {
            try
            {
                File.SetAttributes(file.From, FileAttributes.Normal);
                File.Delete(file.From);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                all = false;
            }
        }

        if (OldFolder is not null)
        {
            DeleteEmptyFolders(Files.Select(f => f.From), OldFolder);
        }

        return all;
    }

    private static string CopyOf(MovedFile file) => file.To + CopySuffix;

    private static bool IsCopied(MovedFile file) => IsUnchanged(CopyOf(file), file);

    private static bool IsUnchanged(string path, MovedFile file)
    {
        var info = new FileInfo(path);

        // FAT keeps times to two seconds.
        return info.Exists && info.Length == file.Length && (info.LastWriteTimeUtc - file.Changed).Duration() <= TimeSpan.FromSeconds(2);
    }

    /// <summary>Virus scanners and the search index hold files for moments, right after they were closed.</summary>
    private static void Try(string path, Action action)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                FilesMoveException failure = FilesMoveException.From(e, path);
                if (failure.Problem is not (FilesMoveProblem.InUse or FilesMoveProblem.NoAccess) || attempt == 5)
                {
                    throw failure;
                }

                Thread.Sleep(100);
            }
        }
    }

    private static async Task<FileStream> OpenAsync(string path, CancellationToken cancellationToken)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 0, FileOptions.Asynchronous | FileOptions.SequentialScan);
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(100, cancellationToken);
            }
        }
    }

    /// <summary>The folders these files were in, up to <paramref name="top"/>, as far as they are empty.</summary>
    private static void DeleteEmptyFolders(IEnumerable<string> files, string top)
    {
        IEnumerable<string> folders = files.SelectMany(file => FoldersUpTo(file, top)).Append(top)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(f => f.Length);
        foreach (string folder in folders)
        {
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any())
                {
                    Directory.Delete(folder);
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Open in Explorer, say. An empty folder does no harm.
            }
        }
    }

    private static IEnumerable<string> FoldersUpTo(string file, string top)
    {
        string inside = Path.TrimEndingDirectorySeparator(top) + Path.DirectorySeparatorChar;
        for (string? folder = Path.GetDirectoryName(file);
             folder is not null && folder.StartsWith(inside, StringComparison.OrdinalIgnoreCase);
             folder = Path.GetDirectoryName(folder))
        {
            yield return folder;
        }
    }

    private static long? FreeSpace(string folder)
    {
        // Also for folders on the network and drives mounted in a folder, which DriveInfo does not know.
        return GetDiskFreeSpaceEx(folder, out ulong free, out _, out _) ? (long)Math.Min(free, long.MaxValue) : null;
    }

    private static string? DriveOf(string path)
    {
        var drive = new char[Math.Max(path.Length + 2, 260)];
        return GetVolumePathName(path, drive, (uint)drive.Length)
            ? new string(drive, 0, Array.IndexOf(drive, '\0'))
            : null;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetVolumePathNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetVolumePathName(string path, [Out] char[] volume, uint length);

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string folder, out ulong free, out ulong total, out ulong totalFree);
}
