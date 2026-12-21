namespace Wintor.Core;

/// <summary>
/// Recognizes failures of a call into another process that went away or stopped answering: the other side of a
/// redirected launch, a drag source, the clipboard owner, the Store or notification broker. Such a failure says
/// nothing about Wintor's own state, so the feature that made the call gives up (or tries again later) instead of
/// ending the app. Anything else is a real bug and is left alone.
/// </summary>
public static class RemoteFailure
{
    public const int RpcServerUnavailable = unchecked((int)0x800706BA); // RPC_S_SERVER_UNAVAILABLE
    public const int RpcCallFailed = unchecked((int)0x800706BE);        // RPC_S_CALL_FAILED
    public const int RpcCallFailedDne = unchecked((int)0x800706BF);     // RPC_S_CALL_FAILED_DNE
    public const int RpcDisconnected = unchecked((int)0x80010108);      // RPC_E_DISCONNECTED
    public const int RpcServerDied = unchecked((int)0x80010007);        // RPC_E_SERVER_DIED
    public const int RpcServerDiedDne = unchecked((int)0x80010012);     // RPC_E_SERVER_DIED_DNE
    public const int RpcCallRejected = unchecked((int)0x80010001);      // RPC_E_CALL_REJECTED
    public const int RpcServerCallRetryLater = unchecked((int)0x8001010A); // RPC_E_SERVERCALL_RETRYLATER
    public const int ObjectNotConnected = unchecked((int)0x800401FD);   // CO_E_OBJNOTCONNECTED
    public const int ClipboardCantOpen = unchecked((int)0x800401D0);    // CLIPBRD_E_CANT_OPEN

    private static readonly HashSet<int> PeerGone =
    [
        RpcServerUnavailable, RpcCallFailed, RpcCallFailedDne, RpcDisconnected, RpcServerDied, RpcServerDiedDne,
        RpcCallRejected, RpcServerCallRetryLater, ObjectNotConnected,
    ];

    /// <summary>The HRESULT means the process on the other end of a COM/WinRT call is gone or not answering.</summary>
    public static bool IsPeerGone(int hresult) => PeerGone.Contains(hresult);

    /// <summary>
    /// The exception, or one it wraps (an <see cref="AggregateException"/> from a waited task, an inner exception),
    /// is such a failure.
    /// </summary>
    public static bool IsPeerGone(Exception? exception) => Find(exception, IsPeerGone);

    /// <summary>A peer gone, or the clipboard held open by another app: try again later, nothing is broken.</summary>
    public static bool IsClipboardUnavailable(Exception? exception) =>
        Find(exception, h => h == ClipboardCantOpen || IsPeerGone(h));

    /// <summary>"0x800706BA" for logs: the form Partner Center and the Windows docs use.</summary>
    public static string Describe(int hresult) => $"0x{unchecked((uint)hresult):X8}";

    private static bool Find(Exception? exception, Func<int, bool> match)
    {
        // Bounded: a wrapped exception chain is short, and a cycle must not hang a crash handler.
        for (int depth = 0; exception is not null && depth < 16; depth++)
        {
            if (match(exception.HResult))
            {
                return true;
            }

            if (exception is AggregateException aggregate)
            {
                foreach (Exception inner in aggregate.InnerExceptions)
                {
                    if (Find(inner, match))
                    {
                        return true;
                    }
                }

                return false;
            }

            exception = exception.InnerException;
        }

        return false;
    }
}
