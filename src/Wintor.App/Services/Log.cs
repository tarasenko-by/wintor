using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// The app's <see cref="DiagnosticLog"/> in its private folder (LocalState\Logs\wintor.log). Errors Wintor survives —
/// a call into another process that went away, a busy clipboard — are written here instead of being swallowed, and
/// so is the error that ends the app, so a crash report without a Wintor method has a counterpart on the PC.
/// </summary>
public static class Log
{
    private static DiagnosticLog? _log;

    public static string? FilePath => _log?.FilePath;

    /// <summary>Once, first thing in Program.Main; until then (or unpackaged) entries are dropped.</summary>
    public static void Initialize(string dataDirectory) => _log = new DiagnosticLog(Path.Combine(dataDirectory, "Logs"));

    public static void Write(string area, string message, Exception? exception = null) => _log?.Write(area, message, exception);
}
