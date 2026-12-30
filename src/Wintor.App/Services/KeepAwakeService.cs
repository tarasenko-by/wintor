using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Wintor.Core;

namespace Wintor.App.Services;

/// <summary>
/// Keeps the PC from going to sleep by itself while torrents download (the rules: <see cref="KeepAwakeWatch"/>). Only
/// the system is kept on; the screen turns off as usual. On battery it does nothing: an empty battery in a bag is worse
/// than a download that goes on tomorrow. Windows drops the request by itself when the process ends.
/// </summary>
public sealed class KeepAwakeService : IDisposable
{
    private readonly AppSettings _settings;
    private readonly ITorrentEngine _engine;
    private readonly WhenDoneService _whenDone;
    private readonly KeepAwakeWatch _watch = new();
    private SafeFileHandle? _request;
    private bool _failed;

    public KeepAwakeService(AppSettings settings, ITorrentEngine engine, WhenDoneService whenDone)
    {
        _settings = settings;
        _engine = engine;
        _whenDone = whenDone;
        // Created on the UI thread, so the timer ticks there too.
        new UiTimer("keepawake", TimeSpan.FromSeconds(5), Check).Start();
    }

    // Unlike Stopwatch and the wall clock: runs on while the PC sleeps and never jumps back.
    private static TimeSpan Now => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>The "When done" countdown is on screen. Set when it starts, cleared when it is over.</summary>
    public bool IsCountingDown
    {
        get => _watch.IsCountingDown;
        set
        {
            _watch.IsCountingDown = value;
            Check();
        }
    }

    /// <summary>Right before Wintor puts the PC to sleep: on Modern Standby a held request would keep it on.</summary>
    public void LetSleep()
    {
        _watch.LetSleep(Now);
        Check();
    }

    /// <summary>Asks again now rather than at the next tick: the setting was changed.</summary>
    public void Check()
    {
        if (UiThread.IsClosing)
        {
            return; // the engine is going away; the window lets go once the torrents are saved
        }

        bool needed = _watch.Check(_engine.GetSnapshots(), _whenDone.Rule, Now);
        if (needed && _settings.KeepAwake && !IsOnBattery())
        {
            Hold();
        }
        else
        {
            Dispose();
        }
    }

    /// <summary>Lets the PC sleep again. The next <see cref="Check"/> may hold it again.</summary>
    public void Dispose()
    {
        _request?.Dispose();
        _request = null;
    }

    private void Hold()
    {
        if (_request is not null || _failed)
        {
            return;
        }

        // The reason shows in "powercfg /requests".
        var reason = new ReasonContext { Flags = PowerRequestContextSimpleString, Reason = Strings.Get("KeepAwake_Reason") };
        SafeFileHandle request = PowerCreateRequest(ref reason);
        if (request.IsInvalid || !PowerSetRequest(request, PowerRequestSystemRequired))
        {
            Log.Write("keepawake", "Windows did not take the request to stay awake", new Win32Exception(Marshal.GetLastPInvokeError()));
            request.Dispose();
            _failed = true; // it will not next time either
            return;
        }

        _request = request;
    }

    /// <summary>No battery, or Windows cannot tell: counts as plugged in.</summary>
    private static bool IsOnBattery() => GetSystemPowerStatus(out SystemPowerStatus status) && status.AcLineStatus == 0;

    private const uint PowerRequestContextSimpleString = 1;
    private const int PowerRequestSystemRequired = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;

        // A union in winbase.h; the string is its first member and the detailed variant is larger.
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Reason;
        public nint Padding1;
        public nint Padding2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte AcLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle PowerCreateRequest(ref ReasonContext context);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PowerSetRequest(SafeFileHandle request, int type);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}
