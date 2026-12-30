namespace Wintor.EngineBench;

/// <summary>
/// The folder downloads go to. Only folders made by this process are deleted, one by one after each run, never the
/// work folder itself or anything found in it.
/// </summary>
internal sealed class Workspace
{
    private const long Reserve = 10L << 30;
    private readonly HashSet<string> _own = [];

    public Workspace(string root)
    {
        Root = Path.GetFullPath(root);
        Directory.CreateDirectory(Root);
    }

    public static string DefaultRoot => Path.Combine(Path.GetTempPath(), "wintor-enginebench");

    public string Root { get; }

    public string Create(string name)
    {
        string path = Path.Combine(Root, $"{name}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        _own.Add(path);
        return path;
    }

    public async Task DeleteAsync(string path)
    {
        if (!_own.Remove(path))
        {
            throw new InvalidOperationException($"{path} was not made by this run.");
        }

        for (int attempt = 0; Directory.Exists(path); attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 20)
            {
                // An antivirus scan may still hold a file.
                await Task.Delay(250);
            }
        }
    }

    public void RequireSpace(long bytes)
    {
        var drive = new DriveInfo(Path.GetPathRoot(Root)!);
        if (drive.AvailableFreeSpace < bytes + Reserve)
        {
            throw new UsageException(
                $"{drive.Name} has {Units.Size(drive.AvailableFreeSpace)} free; {Units.Size(bytes)} and a reserve of {Units.Size(Reserve)} are needed.");
        }
    }
}
