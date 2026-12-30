using System.Linq.Expressions;
using System.Reflection;
using MonoTorrent.Client;
using MonoTorrent.Connections.Peer;
using ReusableTasks;

namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// Keeps torrents with a speed limit out of each other's way. What a limit holds back waits in one queue for sending
/// and one for receiving, shared by everything in the process, and MonoTorrent looks only at the first in line: when
/// that one belongs to a torrent that has stopped, nobody refills its limit and all others wait for good; when it
/// belongs to a slow torrent, the fast ones get its speed. So those that may go now are moved to the front, and what
/// belongs to a closed connection is taken out.
/// </summary>
internal sealed class LimitedTraffic : IAsyncDisposable
{
    // MonoTorrent looks at the queues as often.
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(100);

    private static readonly Action[] Queues = [.. new[] { "sendQueue", "receiveQueue" }.Select(FindQueue).OfType<Action>()];

    private readonly CancellationTokenSource _closing = new();
    private readonly Action<string, Exception?>? _log;
    private readonly Task _running;

    public LimitedTraffic(Action<string, Exception?>? log)
    {
        _log = log;
        _running = Queues.Length < 2 ? Task.CompletedTask : Task.Run(RunAsync);
    }

    /// <summary>MonoTorrent's queues are where this expects them.</summary>
    internal static bool IsSupported => Queues.Length == 2;

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_closing.Token))
            {
                Tidy();
            }
        }
        catch (OperationCanceledException)
        {
            // The engine is closed.
        }
        catch (Exception e)
        {
            _log?.Invoke("Torrents with speed limits may hold each other up from now on.", e);
        }
    }

    private static void Tidy()
    {
        foreach (Action tidy in Queues)
        {
            tidy();
        }
    }

    private static Action? FindQueue(string name)
    {
        object? queue = typeof(ClientEngine).Assembly.GetType("MonoTorrent.Client.NetworkIO")
            ?.GetField(name, BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);
        return queue?.GetType().GetGenericArguments() is [{ } entry]
            && entry.GetField("connection") is { } connection
            && entry.GetField("tcs") is { } result
            && entry.GetField("rateLimiter") is { } limiter
            && limiter.FieldType.GetMethod("TryProcess", [typeof(long)]) is { } tryProcess
            ? (Action?)typeof(LimitedTraffic).GetMethod(nameof(CreateTidy), BindingFlags.NonPublic | BindingFlags.Static)!
                .MakeGenericMethod(entry).Invoke(null, [queue, connection, result, limiter, tryProcess])
            : null;
    }

    private static Action CreateTidy<T>(Queue<T> queue, FieldInfo connection, FieldInfo result, FieldInfo limiter, MethodInfo tryProcess)
    {
        ParameterExpression entry = Expression.Parameter(typeof(T));
        var connectionOf = Expression.Lambda<Func<T, IPeerConnection>>(Expression.Field(entry, connection), entry).Compile();
        var resultOf = Expression.Lambda<Func<T, ReusableTaskCompletionSource<int>>>(Expression.Field(entry, result), entry).Compile();

        // Asking for nothing tells whether the limit has anything left, and takes nothing from it.
        var mayGo = Expression.Lambda<Func<T, bool>>(
            Expression.Call(Expression.Field(entry, limiter), tryProcess, Expression.Constant(0L)), entry).Compile();

        return () =>
        {
            var closed = new List<T>();
            lock (queue)
            {
                if (queue.Count == 0)
                {
                    return;
                }

                var ready = new List<T>();
                var waiting = new List<T>();
                bool changed = false;
                foreach (T waiter in queue)
                {
                    if (connectionOf(waiter).Disposed)
                    {
                        closed.Add(waiter);
                        changed = true;
                    }
                    else if (mayGo(waiter))
                    {
                        // A connection has at most one entry, so its data stays in order.
                        ready.Add(waiter);
                        changed |= waiting.Count > 0;
                    }
                    else
                    {
                        waiting.Add(waiter);
                    }
                }

                if (!changed)
                {
                    return;
                }

                queue.Clear();
                ready.ForEach(queue.Enqueue);
                waiting.ForEach(queue.Enqueue);
            }

            // Outside the lock: whoever waits goes on at once, and may use the queue.
            foreach (T waiter in closed)
            {
                resultOf(waiter).SetException(new ObjectDisposedException(nameof(IPeerConnection)));
            }
        };
    }

    public async ValueTask DisposeAsync()
    {
        await _closing.CancelAsync();
        await _running;
        _closing.Dispose();

        // Nothing of this engine's stays behind for another one.
        Tidy();
    }
}
