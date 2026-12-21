using System.Globalization;
using System.Text;

namespace Wintor.Core;

/// <summary>
/// A small local text log of errors that Wintor survived or did not: the only trace of a crash whose report has no
/// Wintor method in its stack. It stays on this PC (the app's private folder) and is never sent anywhere. The file
/// is capped: past <see cref="MaxBytes"/> it becomes <c>wintor.old.log</c> and a new one starts.
/// </summary>
public sealed class DiagnosticLog
{
    public const string FileName = "wintor.log";
    public const string OldFileName = "wintor.old.log";
    public const long MaxBytes = 512 * 1024;

    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _oldPath;

    public DiagnosticLog(string directory)
    {
        Directory = directory;
        _path = Path.Combine(directory, FileName);
        _oldPath = Path.Combine(directory, OldFileName);
    }

    public string Directory { get; }

    public string FilePath => _path;

    /// <summary>One entry: time, area ("activation", "clipboard", "unhandled"…), message and the exception, if any.</summary>
    public void Write(string area, string message, Exception? exception = null)
    {
        string entry = Format(DateTimeOffset.Now, area, message, exception);
        lock (_gate)
        {
            try
            {
                System.IO.Directory.CreateDirectory(Directory);
                if (File.Exists(_path) && new FileInfo(_path).Length + entry.Length > MaxBytes)
                {
                    File.Move(_path, _oldPath, overwrite: true);
                }

                File.AppendAllText(_path, entry, Encoding.UTF8);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A log must never be the reason the app fails: a full disk or a locked file loses the entry.
            }
        }
    }

    public static string Format(DateTimeOffset time, string area, string message, Exception? exception)
    {
        var text = new StringBuilder()
            .Append(time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(area).Append("] ").Append(message);
        if (exception is not null)
        {
            text.Append(" (").Append(RemoteFailure.Describe(exception.HResult)).Append(')')
                .AppendLine().Append(exception);
        }

        return text.AppendLine().ToString();
    }
}
