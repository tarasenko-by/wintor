using System.Runtime.InteropServices;
using Wintor.Core;

namespace Wintor.Core.Tests;

public class RemoteFailureTests
{
    [Theory]
    [InlineData(0x800706BA)] // RPC_S_SERVER_UNAVAILABLE: the group in Partner Center
    [InlineData(0x800706BE)] // RPC_S_CALL_FAILED
    [InlineData(0x800706BF)] // RPC_S_CALL_FAILED_DNE
    [InlineData(0x80010108)] // RPC_E_DISCONNECTED
    [InlineData(0x80010007)] // RPC_E_SERVER_DIED
    [InlineData(0x80010012)] // RPC_E_SERVER_DIED_DNE
    [InlineData(0x800401FD)] // CO_E_OBJNOTCONNECTED
    public void PeerGone_ForRpcFailures(uint hresult)
    {
        Assert.True(RemoteFailure.IsPeerGone(unchecked((int)hresult)));
        Assert.True(RemoteFailure.IsPeerGone(new COMException("gone", unchecked((int)hresult))));
    }

    [Theory]
    [InlineData(0x80004005)] // E_FAIL
    [InlineData(0x80070005)] // E_ACCESSDENIED
    [InlineData(0x80004003)] // E_POINTER: a bug of ours, not the other process
    [InlineData(0x800401D0)] // CLIPBRD_E_CANT_OPEN: busy, not gone
    public void NotPeerGone_ForOtherErrors(uint hresult)
    {
        Assert.False(RemoteFailure.IsPeerGone(new COMException("other", unchecked((int)hresult))));
    }

    [Fact]
    public void NotPeerGone_ForOrdinaryExceptions()
    {
        Assert.False(RemoteFailure.IsPeerGone(new InvalidOperationException()));
        Assert.False(RemoteFailure.IsPeerGone(new NullReferenceException()));
        Assert.False(RemoteFailure.IsPeerGone((Exception?)null));
    }

    [Fact]
    public void FindsTheFailure_InsideAWaitedTask()
    {
        // Task.Wait() in Program.Main wraps the redirect's exception.
        var waited = new AggregateException(new COMException("gone", RemoteFailure.RpcServerUnavailable));
        Assert.True(RemoteFailure.IsPeerGone(waited));
    }

    [Fact]
    public void FindsTheFailure_AsAnInnerException()
    {
        var wrapped = new InvalidOperationException("outer", new COMException("gone", RemoteFailure.RpcDisconnected));
        Assert.True(RemoteFailure.IsPeerGone(wrapped));
    }

    [Fact]
    public void ClipboardUnavailable_WhenBusyOrGone()
    {
        Assert.True(RemoteFailure.IsClipboardUnavailable(new COMException("busy", RemoteFailure.ClipboardCantOpen)));
        Assert.True(RemoteFailure.IsClipboardUnavailable(new COMException("gone", RemoteFailure.RpcServerUnavailable)));
        Assert.False(RemoteFailure.IsClipboardUnavailable(new COMException("other", unchecked((int)0x80004005))));
    }

    [Fact]
    public void Describe_UsesTheUsualHexForm()
    {
        Assert.Equal("0x800706BA", RemoteFailure.Describe(RemoteFailure.RpcServerUnavailable));
    }
}

public class DiagnosticLogTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "WintorLogTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Write_CreatesTheFolderAndAppends()
    {
        var log = new DiagnosticLog(_directory);
        log.Write("activation", "first");
        log.Write("clipboard", "second", new COMException("gone", RemoteFailure.RpcServerUnavailable));

        string text = File.ReadAllText(log.FilePath);
        Assert.Contains("[activation] first", text);
        Assert.Contains("[clipboard] second (0x800706BA)", text);
        Assert.True(text.IndexOf("first", StringComparison.Ordinal) < text.IndexOf("second", StringComparison.Ordinal));
    }

    [Fact]
    public void Write_KeepsTheFileSmall_ByStartingANewOne()
    {
        var log = new DiagnosticLog(_directory);
        string big = new('x', 100_000);
        for (int i = 0; i < 12; i++)
        {
            log.Write("test", big);
        }

        Assert.True(new FileInfo(log.FilePath).Length <= DiagnosticLog.MaxBytes);
        Assert.True(File.Exists(Path.Combine(_directory, DiagnosticLog.OldFileName)));
    }

    [Fact]
    public void Format_HasTimeAreaMessageAndCode()
    {
        var time = new DateTimeOffset(2026, 12, 21, 10, 30, 0, TimeSpan.Zero);
        string entry = DiagnosticLog.Format(time, "unhandled", "kept running",
            new COMException("gone", RemoteFailure.RpcDisconnected));
        Assert.StartsWith("2026-12-21 10:30:00.000 +00:00 [unhandled] kept running (0x80010108)", entry);
    }
}

public class DiagnosticLogSessionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "WintorLogTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    [Fact]
    public void Write_AddsVersionsLastActionAndInnerException()
    {
        var log = new DiagnosticLog(_directory, "Wintor 1.2.3.0, Windows 10.0.1");
        log.SetLastAction("dialog: AddTorrentDialog");
        log.Write("unhandled", "closing", new InvalidOperationException("outer", new COMException("inner", RemoteFailure.RpcCallFailed)));

        string text = File.ReadAllText(log.FilePath);
        Assert.Contains("Wintor 1.2.3.0, Windows 10.0.1; last action: dialog: AddTorrentDialog (", text);
        Assert.Contains("System.InvalidOperationException: outer", text);
        Assert.Contains("(0x800706BE): inner", text);
    }

    [Fact]
    public void Write_CountsARepeatedErrorInsteadOfRepeatingIt()
    {
        var log = new DiagnosticLog(_directory);
        for (int i = 0; i < 5; i++)
        {
            log.Write("refresh", "failed", new COMException("gone", RemoteFailure.RpcCallFailed));
        }

        log.Write("refresh", "failed", new COMException("other", RemoteFailure.RpcServerUnavailable));

        string text = File.ReadAllText(log.FilePath);
        Assert.Equal(2, text.Split("[refresh] failed").Length - 1);
        Assert.Contains("came 4 more times", text);
    }

    [Fact]
    public void BeginSession_ReportsARunThatNeverEnded_WithItsLastAction()
    {
        var crashed = new DiagnosticLog(_directory, "Wintor 1.0.0.0");
        crashed.BeginSession("main");
        crashed.SetLastAction("folder picker");

        var next = new DiagnosticLog(_directory);
        next.BeginSession("main");

        string text = File.ReadAllText(next.FilePath);
        Assert.Contains("[session] The previous run did not end normally", text);
        Assert.Contains("Wintor 1.0.0.0; last action: folder picker", text);
    }

    [Fact]
    public void BeginSession_SaysNothing_AfterANormalEndOrForAnotherInstance()
    {
        var first = new DiagnosticLog(_directory);
        first.BeginSession("main");
        first.EndSession();
        first.SetLastAction("too late to count");
        new DiagnosticLog(_directory).BeginSession("demo");
        new DiagnosticLog(_directory).BeginSession("main");

        Assert.False(File.Exists(first.FilePath));
    }
}

public class CallbackGuardTests
{
    private readonly List<(string Area, Exception Exception)> _log = [];

    private void Run(Action callback) => CallbackGuard.Run("test", callback, (area, _, ex) => _log.Add((area, ex)));

    [Theory]
    [InlineData(RemoteFailure.RpcServerUnavailable)]
    [InlineData(RemoteFailure.RpcCallFailed)]
    public void Run_LogsAndSwallows_AFailedCallIntoAnotherProcess(int hresult)
    {
        var gone = new COMException("gone", hresult);
        Run(() => throw gone);
        Assert.Equal(("test", gone), Assert.Single(_log));
    }

    [Fact]
    public void Run_LogsAndThrowsOn_AnythingElse()
    {
        Assert.Throws<COMException>(() => Run(() => throw new COMException("wrong thread", unchecked((int)0x8001010E))));
        Assert.Throws<InvalidOperationException>(() => Run(() => throw new InvalidOperationException()));
        Assert.Equal(2, _log.Count);
    }

    [Fact]
    public void Run_LogsNothing_WhenAllIsWell()
    {
        bool ran = false;
        Run(() => ran = true);
        Assert.True(ran);
        Assert.Empty(_log);
    }
}

public class LaunchArgumentsTests
{
    [Theory]
    [InlineData("--quit", true)]
    [InlineData("  --quit  ", true)]
    [InlineData("--demo --quit", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("--quitter", false)]
    public void IsQuit(string? arguments, bool expected) => Assert.Equal(expected, LaunchArguments.IsQuit(arguments));
}
