using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>Resolves names through one adapter and no other; replaced in tests.</summary>
internal interface IAdapterDns
{
    /// <summary>Addresses of one family; empty when the name has none.</summary>
    Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, int interfaceIndex, CancellationToken cancellationToken);
}

/// <summary>
/// DNS through a chosen adapter. The usual resolver runs in a Windows service, which asks through whatever adapter it
/// likes and which our sockets cannot tie down; <c>DnsQueryEx</c> is the documented way to tell it the adapter.
/// </summary>
internal sealed class AdapterDns : IAdapterDns
{
    private const int RequestPending = 9506; // DNS_REQUEST_PENDING
    private const int NameError = 9003; // DNS_ERROR_RCODE_NAME_ERROR
    private const int NoRecords = 9501; // DNS_INFO_NO_RECORDS
    private const ushort TypeA = 1;
    private const ushort TypeAaaa = 28;

    // Past the cache, which holds answers other adapters got: a provider that blocks a tracker answers with its own
    // page. No multicast or NetBIOS, which ask the local network, and no DNS suffix added to the name.
    private const ulong Options = 0x8 /* BYPASS_CACHE */ | 0x80 /* NO_NETBT */ | 0x800 /* NO_MULTICAST */ | 0x1000 /* TREAT_AS_FQDN */;

    // Kept in a field: native code holds only the pointer.
    private static readonly CompletionRoutine Completed = OnCompleted;

    public async Task<IPAddress[]> ResolveAsync(string host, AddressFamily family, int interfaceIndex, CancellationToken cancellationToken)
    {
        // For DnsQueryEx index 0 means every adapter, the opposite of what this class is for.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(interfaceIndex);
        cancellationToken.ThrowIfCancellationRequested();

        using var query = new Query(host, family == AddressFamily.InterNetwork ? TypeA : TypeAaaa, (uint)interfaceIndex);
        query.Start();
        await using CancellationTokenRegistration registration = cancellationToken.Register(query.Cancel);
        (int status, IPAddress[] addresses) = await query.Result.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        return status switch
        {
            0 or NoRecords => addresses,
            NameError => throw new SocketException((int)SocketError.HostNotFound),
            _ => throw new Win32Exception(status),
        };
    }

    private static void OnCompleted(IntPtr context, IntPtr result) =>
        ((Query)GCHandle.FromIntPtr(context).Target!).Complete(Marshal.ReadInt32(result, Marshal.OffsetOf<QueryResult>(nameof(QueryResult.Status)).ToInt32()));

    /// <summary>
    /// The native memory of one query. As a <see cref="SafeHandle"/> it outlives a <see cref="Cancel"/> that races
    /// with the end of the query.
    /// </summary>
    private sealed class Query : SafeHandle
    {
        private static readonly int ResultOffset = Marshal.SizeOf<QueryRequest>();
        private static readonly int CancelOffset = ResultOffset + Marshal.SizeOf<QueryResult>();
        private const int CancelSize = 32;

        private readonly TaskCompletionSource<(int, IPAddress[])> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ushort _type;
        private IntPtr _name;
        private GCHandle _self;

        public Query(string host, ushort type, uint interfaceIndex)
            : base(IntPtr.Zero, ownsHandle: true)
        {
            _type = type;
            _name = Marshal.StringToHGlobalUni(host);
            SetHandle(Marshal.AllocHGlobal(CancelOffset + CancelSize));
            Marshal.Copy(new byte[CancelOffset + CancelSize], 0, handle, CancelOffset + CancelSize);
            Marshal.StructureToPtr(new QueryResult { Version = 1 }, handle + ResultOffset, fDeleteOld: false);
            _self = GCHandle.Alloc(this);
            Marshal.StructureToPtr(
                new QueryRequest
                {
                    Version = 1,
                    Name = _name,
                    Type = type,
                    Options = AdapterDns.Options,
                    InterfaceIndex = interfaceIndex,
                    Callback = Marshal.GetFunctionPointerForDelegate(Completed),
                    Context = GCHandle.ToIntPtr(_self),
                },
                handle,
                fDeleteOld: false);
        }

        public Task<(int Status, IPAddress[] Addresses)> Result => _done.Task;

        public override bool IsInvalid => handle == IntPtr.Zero;

        public void Start()
        {
            int status = DnsQueryEx(handle, handle + ResultOffset, handle + CancelOffset);
            if (status != RequestPending)
            {
                // Finished at once; the callback is not called.
                Complete(status);
            }
        }

        public void Cancel()
        {
            bool added = false;
            try
            {
                DangerousAddRef(ref added);
                if (!_done.Task.IsCompleted)
                {
                    // Returns at once; the query then ends through the callback.
                    _ = DnsCancelQuery(handle + CancelOffset);
                }
            }
            catch (ObjectDisposedException)
            {
                // It ended first.
            }
            finally
            {
                if (added)
                {
                    DangerousRelease();
                }
            }
        }

        public void Complete(int status)
        {
            var addresses = new List<IPAddress>();
            IntPtr records = Marshal.PtrToStructure<QueryResult>(handle + ResultOffset).Records;
            if (records != IntPtr.Zero)
            {
                // The list also has the CNAMEs on the way to the addresses.
                for (IntPtr record = records; record != IntPtr.Zero; record = Marshal.ReadIntPtr(record))
                {
                    if ((ushort)Marshal.ReadInt16(record, 16) == _type)
                    {
                        var bytes = new byte[_type == TypeA ? 4 : 16];
                        Marshal.Copy(record + 32, bytes, 0, bytes.Length);
                        addresses.Add(new IPAddress(bytes));
                    }
                }

                DnsFree(records, 1 /* DnsFreeRecordList */);
            }

            _done.TrySetResult((status, addresses.ToArray()));
        }

        protected override bool ReleaseHandle()
        {
            Marshal.FreeHGlobal(handle);
            Marshal.FreeHGlobal(_name);
            _name = IntPtr.Zero;
            _self.Free();
            return true;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void CompletionRoutine(IntPtr context, IntPtr result);

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryRequest
    {
        public uint Version;
        public IntPtr Name;
        public ushort Type;
        public ulong Options;
        public IntPtr Servers;
        public uint InterfaceIndex;
        public IntPtr Callback;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryResult
    {
        public uint Version;
        public int Status;
        public ulong Options;
        public IntPtr Records;
        public IntPtr Reserved;
    }

    [DllImport("dnsapi.dll")]
    private static extern int DnsQueryEx(IntPtr request, IntPtr result, IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern int DnsCancelQuery(IntPtr cancel);

    [DllImport("dnsapi.dll")]
    private static extern void DnsFree(IntPtr data, int freeType);
}
