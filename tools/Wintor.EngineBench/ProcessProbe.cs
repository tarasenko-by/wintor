using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Wintor.EngineBench;

/// <param name="CpuSeconds">Kernel and user time of the process since it started.</param>
/// <param name="FileRead">Bytes read with ReadFile; memory-mapped files do not count, so see <paramref name="DiskRead"/>.</param>
/// <param name="DiskRead">Bytes the whole volume read, whoever asked.</param>
/// <param name="OtherCpu">Share of all processors used by neither the client nor this tool: is the computer quiet?</param>
internal readonly record struct ProcessUsage(
    double CpuSeconds, long WorkingSet, long PrivateBytes, long FileRead, long FileWritten, long DiskRead, long DiskWritten, double OtherCpu);

internal sealed partial class ProcessProbe : IDisposable
{
    private readonly Process _process;
    private readonly SafeFileHandle _volume;
    private (double Busy, double Total, double Known) _last;

    public ProcessProbe(Process process, string folder)
    {
        _process = process;
        // Access 0 is enough to ask a volume for its counters, without administrator rights.
        _volume = CreateFile(@"\\.\" + Path.GetPathRoot(Path.GetFullPath(folder))!.TrimEnd('\\'), 0, 3, 0, 3, 0, 0);
        _last = Times();
    }

    public ProcessUsage Read()
    {
        _process.Refresh();
        if (!GetProcessIoCounters(_process.Handle, out IoCounters io))
        {
            throw new Win32Exception();
        }

        DiskPerformance disk = default;
        if (!_volume.IsInvalid)
        {
            DeviceIoControl(_volume, 0x70020, 0, 0, out disk, Marshal.SizeOf<DiskPerformance>(), out _, 0);
        }

        (double Busy, double Total, double Known) now = Times();
        double total = now.Total - _last.Total;
        double other = total > 0 ? Math.Clamp((now.Busy - _last.Busy - (now.Known - _last.Known)) / total, 0, 1) : 0;
        _last = now;
        return new ProcessUsage(
            _process.TotalProcessorTime.TotalSeconds, _process.WorkingSet64, _process.PrivateMemorySize64,
            (long)io.ReadBytes, (long)io.WriteBytes, disk.BytesRead, disk.BytesWritten, other);
    }

    public void Dispose() => _volume.Dispose();

    /// <summary>How busy all processors are over a moment, 0 to 1.</summary>
    public static async Task<double> SystemLoadAsync(TimeSpan time)
    {
        GetSystemTimes(out long idle0, out long kernel0, out long user0);
        await Task.Delay(time);
        GetSystemTimes(out long idle1, out long kernel1, out long user1);
        double total = kernel1 - kernel0 + (user1 - user0);
        return total > 0 ? 1 - (idle1 - idle0) / total : 0;
    }

    private (double Busy, double Total, double Known) Times()
    {
        // Kernel time includes idle time.
        GetSystemTimes(out long idle, out long kernel, out long user);
        using var self = Process.GetCurrentProcess();
        double known = _process.TotalProcessorTime.TotalSeconds + self.TotalProcessorTime.TotalSeconds;
        return ((kernel + user - idle) / 1e7, (kernel + user) / 1e7, known);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DiskPerformance
    {
        public long BytesRead, BytesWritten, ReadTime, WriteTime, IdleTime;
        public uint ReadCount, WriteCount, QueueDepth, SplitCount;
        public long QueryTime;
        public uint StorageDeviceNumber;
        public ulong ManagerName0, ManagerName1;
    }

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetProcessIoCounters(nint process, out IoCounters counters);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out long idle, out long kernel, out long user);

    [LibraryImport("kernel32", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(
        string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(
        SafeFileHandle device, uint code, nint input, int inputSize, out DiskPerformance output, int outputSize, out int returned, nint overlapped);
}

/// <summary>Ends the clients this tool started if the tool itself is killed. Nothing else is ever put in the job.</summary>
internal static partial class ChildJob
{
    private static readonly nint Job = Create();

    public static void Add(Process process)
    {
        if (!AssignProcessToJobObject(Job, process.Handle))
        {
            throw new Win32Exception();
        }
    }

    private static nint Create()
    {
        nint job = CreateJobObject(0, null);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION on 64 bit: 144 bytes, LimitFlags at 16; 0x2000 = kill on job close.
        nint info = Marshal.AllocHGlobal(144);
        try
        {
            Marshal.Copy(new byte[144], 0, info, 144);
            Marshal.WriteInt32(info, 16, 0x2000);
            if (job == 0 || !SetInformationJobObject(job, 9, info, 144))
            {
                throw new Win32Exception();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(info);
        }

        return job;
    }

    [LibraryImport("kernel32", EntryPoint = "CreateJobObjectW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint CreateJobObject(nint security, string? name);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetInformationJobObject(nint job, int infoClass, nint info, int length);

    [LibraryImport("kernel32", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AssignProcessToJobObject(nint job, nint process);
}
