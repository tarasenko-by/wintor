namespace Wintor.Core;

/// <summary>
/// A small file that must not get lost: a crash or a power cut while it is written leaves the old one, and the version
/// before the last is kept next to it (<c>.bak</c>).
/// </summary>
public static class SafeFile
{
    public static bool Exists(string path) => File.Exists(path) || File.Exists(path + ".bak");

    /// <exception cref="IOException">The file could not be written; the old one is still there.</exception>
    /// <exception cref="UnauthorizedAccessException">Likewise.</exception>
    public static void Write(string path, string text)
    {
        string incoming = path + ".new";
        using (var stream = new FileStream(incoming, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream))
        {
            writer.Write(text);
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(path))
        {
            File.Replace(incoming, path, path + ".bak", ignoreMetadataErrors: true);
        }
        else
        {
            File.Move(incoming, path);
        }
    }

    /// <summary>
    /// What <paramref name="parse"/> makes of the file or, if it cannot be read, of the version before; null when neither
    /// works.
    /// </summary>
    public static T? Read<T>(string path, Func<string, T?> parse)
        where T : class
    {
        foreach (string candidate in new[] { path, path + ".bak" })
        {
            try
            {
                if (File.Exists(candidate) && parse(File.ReadAllText(candidate)) is { } value)
                {
                    return value;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                // Damaged or locked: try the older one.
            }
        }

        return null;
    }
}
