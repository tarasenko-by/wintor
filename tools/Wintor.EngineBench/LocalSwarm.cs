using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using MonoTorrent.BEncoding;

namespace Wintor.EngineBench;

/// <summary>
/// Seeders and a tracker on 127.0.0.0/8, one address per seeder because clients keep one connection per address. The
/// seeders are the same for every client under test and belong to neither.
/// </summary>
internal sealed class LocalSwarm : IDisposable
{
    private readonly Dictionary<string, SyntheticTorrent> _torrents = [];
    private readonly List<Socket> _listeners = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly TinyHttpServer _tracker;
    private readonly Scenario _scenario;
    private readonly int _port;
    private int _connections;
    private long _firstSent;
    private long _lastSent;

    private LocalSwarm(Scenario scenario)
    {
        _scenario = scenario;
        _tracker = new TinyHttpServer(0, Announce);
        _port = Units.FreePort();
    }

    public IReadOnlyList<SyntheticTorrent> Torrents => [.. _torrents.Values];

    public int OpenConnections => Volatile.Read(ref _connections);

    /// <summary>
    /// When the first and the latest block went out (<see cref="Stopwatch"/> timestamps; 0 = none yet). The same clock for
    /// every client, unlike what each of them says about itself.
    /// </summary>
    public (long First, long Last) Sent => (Volatile.Read(ref _firstSent), Volatile.Read(ref _lastSent));

    public void ForgetSent()
    {
        Volatile.Write(ref _firstSent, 0);
        Volatile.Write(ref _lastSent, 0);
    }

    public static LocalSwarm Start(Scenario scenario)
    {
        var swarm = new LocalSwarm(scenario);
        // libtorrent only talks to a loopback tracker whose path starts with /announce (SSRF mitigation).
        var announce = new Uri($"http://127.0.0.1:{swarm._tracker.Port}/announce");
        int address = 1;
        for (int t = 0; t < scenario.Torrents; t++)
        {
            var torrent = new SyntheticTorrent($"bench-{scenario.Name}-{t:000}.bin", scenario.TorrentSize, t + 1, announce);
            var peers = new List<IPEndPoint>();
            for (int s = 0; s < scenario.Seeders; s++)
            {
                // Torrents with their own seeders compete for the engine-wide limit; otherwise the seeders are shared.
                int host = scenario.SeedersPerTorrent ? ++address : s + 2;
                var endpoint = new IPEndPoint(Loopback(host), swarm._port);
                peers.Add(endpoint);
                if (scenario.SeedersPerTorrent || t == 0)
                {
                    swarm.Listen(endpoint);
                }
            }

            for (int d = 0; d < scenario.DeadPeers; d++)
            {
                // Nobody listens there. Windows repeats the attempt for about two seconds before it gives up.
                peers.Add(new IPEndPoint(Loopback(40_000 + t * scenario.DeadPeers + d), swarm._port));
            }

            // The same mix for every run, dead ones among the live ones.
            new Random(t).Shuffle(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(peers));
            torrent.Peers = peers;
            swarm._torrents[Convert.ToHexString(torrent.InfoHash)] = torrent;
        }

        return swarm;
    }

    public void Dispose()
    {
        _stop.Cancel();
        _tracker.Dispose();
        _listeners.ForEach(l => l.Dispose());
    }

    /// <summary>127.0.x.y, skipping .0 and .255.</summary>
    private static IPAddress Loopback(int host) => new([127, 0, (byte)(host / 254), (byte)(host % 254 + 1)]);

    private TinyResponse Announce(TinyRequest request)
    {
        byte[]? hash = null;
        foreach (string part in request.Query.Split('&'))
        {
            if (part.StartsWith("info_hash=", StringComparison.Ordinal))
            {
                hash = WebUtility.UrlDecodeToBytes(
                    System.Text.Encoding.ASCII.GetBytes(part["info_hash=".Length..]), 0, part.Length - "info_hash=".Length);
            }
        }

        if (hash is null || !_torrents.TryGetValue(Convert.ToHexString(hash), out SyntheticTorrent? torrent))
        {
            return new TinyResponse(200, new BEncodedDictionary { ["failure reason"] = new BEncodedString("unknown torrent") }.Encode());
        }

        var compact = new byte[torrent.Peers.Count * 6];
        for (int i = 0; i < torrent.Peers.Count; i++)
        {
            torrent.Peers[i].Address.TryWriteBytes(compact.AsSpan(i * 6), out _);
            BinaryPrimitives.WriteUInt16BigEndian(compact.AsSpan(i * 6 + 4), (ushort)torrent.Peers[i].Port);
        }

        return new TinyResponse(200, new BEncodedDictionary
        {
            ["complete"] = new BEncodedNumber(_scenario.Seeders),
            ["incomplete"] = new BEncodedNumber(1),
            ["interval"] = new BEncodedNumber(1800),
            ["peers"] = new BEncodedString(compact),
        }.Encode());
    }

    private void Listen(IPEndPoint endpoint)
    {
        var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(endpoint);
        listener.Listen(64);
        _listeners.Add(listener);
        _ = AcceptAsync(listener);
    }

    private async Task AcceptAsync(Socket listener)
    {
        try
        {
            while (true)
            {
                _ = SeedAsync(await listener.AcceptAsync(_stop.Token));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Closed.
        }
    }

    private async Task SeedAsync(Socket socket)
    {
        Interlocked.Increment(ref _connections);
        using var gone = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        try
        {
            using (socket)
            {
                socket.NoDelay = true;
                await using var stream = new NetworkStream(socket);
                var reader = new BufferedStream(stream, 64 * 1024);
                var handshake = new byte[68];
                await reader.ReadExactlyAsync(handshake, gone.Token);
                if (handshake[0] != 19 || !_torrents.TryGetValue(Convert.ToHexString(handshake.AsSpan(28, 20)), out SyntheticTorrent? torrent))
                {
                    return; // An encrypted handshake, or somebody else's.
                }

                await stream.WriteAsync(Greeting(torrent), gone.Token);
                var requests = Channel.CreateUnbounded<(long Due, long Offset, int Length)>();
                Task sending = SendAsync(stream, torrent, requests.Reader, gone.Token);
                try
                {
                    await ReadRequestsAsync(reader, torrent, requests.Writer, gone.Token);
                }
                finally
                {
                    await gone.CancelAsync();
                    await sending;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client hung up, as it does once it is complete.
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
        }
    }

    /// <summary>Handshake, "I have everything" and unchoke in one packet.</summary>
    private static byte[] Greeting(SyntheticTorrent torrent)
    {
        int bits = (torrent.PieceCount + 7) / 8;
        var data = new byte[68 + 5 + bits + 5];
        data[0] = 19;
        "BitTorrent protocol"u8.CopyTo(data.AsSpan(1));
        torrent.InfoHash.CopyTo(data, 28);
        "-WB0001-"u8.CopyTo(data.AsSpan(48));
        Random.Shared.NextBytes(data.AsSpan(56, 12));
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(68), 1 + bits);
        data[72] = 5;
        for (int i = 0; i < torrent.PieceCount; i++)
        {
            data[73 + i / 8] |= (byte)(0x80 >> (i % 8));
        }

        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(73 + bits), 1);
        data[77 + bits] = 1;
        return data;
    }

    private async Task ReadRequestsAsync(
        Stream reader, SyntheticTorrent torrent, ChannelWriter<(long, long, int)> requests, CancellationToken stop)
    {
        long latency = _scenario.LatencyMs * Stopwatch.Frequency / 1000;
        var message = new byte[128 * 1024];
        while (true)
        {
            await reader.ReadExactlyAsync(message.AsMemory(0, 4), stop);
            int length = BinaryPrimitives.ReadInt32BigEndian(message);
            if (length < 0 || length > message.Length)
            {
                return;
            }

            await reader.ReadExactlyAsync(message.AsMemory(0, length), stop);
            if (length == 13 && message[0] == 6)
            {
                long offset = (long)BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(1)) * torrent.PieceLength
                    + BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(5));
                int count = BinaryPrimitives.ReadInt32BigEndian(message.AsSpan(9));
                if (count is <= 0 or > 128 * 1024 || offset < 0 || offset + count > torrent.Size)
                {
                    return;
                }

                requests.TryWrite((Stopwatch.GetTimestamp() + latency, offset, count));
            }
        }
    }

    private async Task SendAsync(
        Stream stream, SyntheticTorrent torrent, ChannelReader<(long Due, long Offset, int Length)> requests, CancellationToken stop)
    {
        // A limited seeder sends in small steps, or its rate would come in bursts.
        var buffer = new byte[_scenario.SeederRate > 0 ? 2 * (SyntheticTorrent.Block + 13) : 16 * (SyntheticTorrent.Block + 13)];
        long free = 0;
        try
        {
            while (await requests.WaitToReadAsync(stop))
            {
                int used = 0;
                while (requests.TryPeek(out (long Due, long Offset, int Length) next))
                {
                    if (buffer.Length < next.Length + 13)
                    {
                        buffer = new byte[next.Length + 13];
                    }

                    if (used + next.Length + 13 > buffer.Length || (used > 0 && next.Due > Stopwatch.GetTimestamp()))
                    {
                        break;
                    }

                    await WaitUntilAsync(next.Due, stop);
                    requests.TryRead(out next);
                    Span<byte> target = buffer.AsSpan(used);
                    BinaryPrimitives.WriteInt32BigEndian(target, 9 + next.Length);
                    target[4] = 7;
                    BinaryPrimitives.WriteInt32BigEndian(target[5..], (int)(next.Offset / torrent.PieceLength));
                    BinaryPrimitives.WriteInt32BigEndian(target[9..], (int)(next.Offset % torrent.PieceLength));
                    torrent.Fill(target.Slice(13, next.Length), next.Offset);
                    used += 13 + next.Length;
                }

                await WaitUntilAsync(free, stop);
                await stream.WriteAsync(buffer.AsMemory(0, used), stop);
                long now = Stopwatch.GetTimestamp();
                Interlocked.CompareExchange(ref _firstSent, now, 0);
                Volatile.Write(ref _lastSent, now);
                if (_scenario.SeederRate > 0)
                {
                    free = Math.Max(free, Stopwatch.GetTimestamp() - Stopwatch.Frequency / 10) + used * Stopwatch.Frequency / _scenario.SeederRate;
                }
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The client hung up.
        }
    }

    private static async Task WaitUntilAsync(long timestamp, CancellationToken stop)
    {
        long left = timestamp - Stopwatch.GetTimestamp();
        if (left > 0)
        {
            await Task.Delay(TimeSpan.FromSeconds((double)left / Stopwatch.Frequency), stop);
        }
    }
}
