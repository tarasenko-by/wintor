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

    // An error on every tick of a timer would push everything else out of the log.
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _oldPath;
    private readonly string _environment;
    private string _lastAction = "start";
    private string? _sessionPath;
    private string _sessionStart = "";
    private (string Area, string Message, int Code) _lastError;
    private DateTime _lastErrorTime;
    private int _repeats;

    /// <param name="directory">The folder for the log.</param>
    /// <param name="environment">The app's and Windows' version, added to every error.</param>
    public DiagnosticLog(string directory, string environment = "")
    {
        _environment = environment;
        Directory = directory;
        _path = Path.Combine(directory, FileName);
        _oldPath = Path.Combine(directory, OldFileName);
    }

    public string Directory { get; }

    public string FilePath => _path;

    /// <summary>One entry: time, area ("activation", "clipboard", "unhandled"…), message and the exception, if any.</summary>
    public void Write(string area, string message, Exception? exception = null)
    {
        lock (_gate)
        {
            if (exception is not null)
            {
                var error = (area, message, exception.HResult);
                if (error == _lastError && DateTime.UtcNow - _lastErrorTime < RepeatWindow)
                {
                    _repeats++;
                    return;
                }

                _lastError = error;
                _lastErrorTime = DateTime.UtcNow;
            }

            if (_repeats > 0)
            {
                message += $" [the error before this one came {_repeats} more times]";
                _repeats = 0;
            }

            string entry = Format(DateTimeOffset.Now, area, message, exception, $"{_environment}; last action: {_lastAction}");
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

    /// <summary>
    /// Marks this run as going on, in a small file that <see cref="EndSession"/> deletes. When the file of the last run
    /// is still there, that run ended without a chance to log (a crash inside Windows' own code, a hang, being killed):
    /// that is logged now, with its last action.
    /// </summary>
    public void BeginSession(string name)
    {
        lock (_gate)
        {
            string path = Path.Combine(Directory, $"running-{name}.txt");
            try
            {
                if (File.Exists(path))
                {
                    Write("session", "The previous run did not end normally (a crash, a hang, killed or a power loss): "
                        + File.ReadAllText(path));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            _sessionPath = path;
            _sessionStart = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
            SaveSession();
        }
    }

    /// <summary>The run ends normally.</summary>
    public void EndSession()
    {
        lock (_gate)
        {
            try
            {
                if (_sessionPath is not null)
                {
                    File.Delete(_sessionPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }

            _sessionPath = null;
        }
    }

    /// <summary>What happened last, for the next error or, through the session file, for the next run.</summary>
    public void SetLastAction(string action)
    {
        lock (_gate)
        {
            _lastAction = $"{action} ({DateTimeOffset.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)})";
            SaveSession();
        }
    }

    private void SaveSession()
    {
        if (_sessionPath is null)
        {
            return;
        }

        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(_sessionPath, $"started {_sessionStart}; {_environment}; last action: {_lastAction}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public static string Format(DateTimeOffset time, string area, string message, Exception? exception, string context = "")
    {
        var text = new StringBuilder()
            .Append(time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(area).Append("] ").Append(message);
        if (exception is not null)
        {
            text.Append(" (").Append(RemoteFailure.Describe(exception.HResult)).Append(')')
                .AppendLine();
            if (context.Length > 0)
            {
                text.AppendLine(context);
            }

            text.Append(exception); // type, message, stack and the inner exceptions
        }

        return text.AppendLine().ToString();
    }
}
