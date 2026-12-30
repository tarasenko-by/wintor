namespace Wintor.Core;

/// <summary>
/// Wintor's own copy of the block list the user chose. The original may lie in Downloads and be gone, half written or
/// replaced with something else by the next start; the copy is always the last list that could be read.
/// </summary>
public sealed class IpFilterFile(string directory)
{
    private readonly string _path = Path.Combine(directory, "ipfilter.txt");

    /// <summary>Reads the copy. Takes a while for large lists, so not on the UI thread.</summary>
    /// <exception cref="IOException">There is no copy, or it cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">It cannot be read.</exception>
    /// <exception cref="InvalidDataException">It has no addresses.</exception>
    public IpFilterResult Load() => Parse(_path);

    /// <summary>Reads another list and makes it the copy. If that fails, the copy is still the old one.</summary>
    /// <inheritdoc cref="Load" path="/exception"/>
    public IpFilterResult Import(string sourcePath)
    {
        Directory.CreateDirectory(directory);
        string incoming = _path + ".new";
        try
        {
            // Copied first and read from the copy: what is kept is then exactly what was checked.
            using (var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (FileStream copy = File.Create(incoming))
            {
                source.CopyTo(copy);
            }

            IpFilterResult result = Parse(incoming);
            File.Move(incoming, _path, overwrite: true);
            return result;
        }
        finally
        {
            TryDelete(incoming);
        }
    }

    private static IpFilterResult Parse(string path)
    {
        using var reader = new StreamReader(path);
        IpFilterResult result = IpFilterParser.Parse(reader);

        // A web page or an archive saved under the name of a list: "0 lines loaded" would look like a working filter.
        return result.Loaded > 0 ? result : throw new InvalidDataException("The file has no addresses.");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next import overwrites it.
        }
    }
}
