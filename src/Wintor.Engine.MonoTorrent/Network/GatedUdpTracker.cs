using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Messages.UdpTracker;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace Wintor.Engine.MonoTorrent.Network;

/// <summary>
/// A UDP tracker (BEP 15) over one address family. MonoTorrent's own <c>UdpTrackerConnection</c> makes its socket and
/// resolves the name by itself; this one keeps its behavior and does both through the gate.
/// </summary>
internal sealed class GatedUdpTracker(NetworkGate gate, Uri uri, AddressFamily family) : ITrackerConnection
{
    private const int Attempts = 3;

    // Trackers accept a connection id for two minutes.
    private static readonly TimeSpan ConnectionLifetime = TimeSpan.FromMinutes(1);

    private readonly Lock _lock = new();
    private Connection? _connection;

    private sealed record Connection(GateSession Session, IPEndPoint Address, long Id, long Time);

    public bool CanScrape => true;

    public Uri Uri { get; } = uri;

    /// <summary>How long to wait for an answer before asking again.</summary>
    public TimeSpan RetryDelay { get; init; } = TimeSpan.FromSeconds(15);

    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest parameters, CancellationToken token)
    {
        try
        {
            Connection connection = await ConnectAsync(token).ConfigureAwait(false);
            int port = parameters.GetReportedAddress(family == AddressFamily.InterNetwork ? "ipv4" : "ipv6").port;
            AnnounceResponse? response = null;
            foreach (InfoHash infoHash in Hashes(parameters.InfoHashes))
            {
                var message = new AnnounceMessage(Random.Shared.Next(), connection.Id, parameters, infoHash, port);
                var answer = await AskAsync<AnnounceResponseMessage>(connection.Session, connection.Address, message, token).ConfigureAwait(false);
                if (response is null)
                {
                    response = new AnnounceResponse(
                        TrackerState.Ok,
                        new Dictionary<InfoHash, IList<PeerInfo>> { [infoHash] = answer.Peers },
                        minUpdateInterval: answer.Interval);
                }
                else
                {
                    response.Peers[infoHash] = answer.Peers;
                }
            }

            return response!;
        }
        catch (Exception ex)
        {
            Forget();
            return new AnnounceResponse(StateFor(ex), failureMessage: ex is TrackerException ? ex.Message : "Announce could not be completed");
        }
    }

    public async ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest parameters, CancellationToken token)
    {
        try
        {
            Connection connection = await ConnectAsync(token).ConfigureAwait(false);
            List<InfoHash> hashes = Hashes(parameters.InfoHashes).ToList();
            var message = new ScrapeMessage(Random.Shared.Next(), connection.Id, hashes);
            var answer = await AskAsync<ScrapeResponseMessage>(connection.Session, connection.Address, message, token).ConfigureAwait(false);
            var info = new Dictionary<InfoHash, ScrapeInfo>();
            for (int i = 0; i < Math.Min(hashes.Count, answer.Scrapes.Count); i++)
            {
                ScrapeDetails details = answer.Scrapes[i];
                info[hashes[i]] = new ScrapeInfo(complete: details.Seeds, downloaded: details.Complete, incomplete: details.Leeches);
            }

            return new ScrapeResponse(TrackerState.Ok, info);
        }
        catch (Exception ex)
        {
            Forget();
            return new ScrapeResponse(StateFor(ex), failureMessage: ex is TrackerException ? ex.Message : "Scrape could not be completed");
        }
    }

    private static IEnumerable<InfoHash> Hashes(InfoHashes hashes)
    {
        if (hashes.V1 is not null)
        {
            yield return hashes.V1;
        }

        if (hashes.V2 is not null)
        {
            yield return hashes.V2;
        }
    }

    // The states MonoTorrent reports: silence and a closed port are "offline", everything else an invalid answer.
    private static TrackerState StateFor(Exception exception) =>
        exception is OperationCanceledException or SocketException { SocketErrorCode: SocketError.ConnectionReset }
            ? TrackerState.Offline
            : TrackerState.InvalidResponse;

    private async Task<Connection> ConnectAsync(CancellationToken cancellationToken)
    {
        GateSession session = gate.Session;
        lock (_lock)
        {
            if (_connection is { } known && known.Session == session && Stopwatch.GetElapsedTime(known.Time) < ConnectionLifetime)
            {
                return known;
            }
        }

        IPAddress[] addresses = await session.ResolveAsync(Uri.IdnHost, family, cancellationToken).ConfigureAwait(false);
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var address = new IPEndPoint(addresses[0], Uri.Port);
        var answer = await AskAsync<ConnectResponseMessage>(session, address, new ConnectMessage(), cancellationToken).ConfigureAwait(false);
        var connection = new Connection(session, address, answer.ConnectionId, Stopwatch.GetTimestamp());
        lock (_lock)
        {
            _connection = connection;
        }

        return connection;
    }

    private void Forget()
    {
        lock (_lock)
        {
            _connection = null;
        }
    }

    private async Task<T> AskAsync<T>(GateSession session, IPEndPoint address, UdpTrackerMessage message, CancellationToken cancellationToken)
        where T : UdpTrackerMessage
    {
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, session.Closing);
        using Socket socket = session.CreateUdp(family);
        await socket.ConnectAsync(address, stopping.Token).ConfigureAwait(false);

        ReadOnlyMemory<byte> request = message.Encode();
        var buffer = new byte[ushort.MaxValue];
        for (int attempt = 0; attempt < Attempts; attempt++)
        {
            await socket.SendAsync(request, SocketFlags.None, stopping.Token).ConfigureAwait(false);
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(stopping.Token);
            waiting.CancelAfter(RetryDelay);
            try
            {
                while (true)
                {
                    int length = await socket.ReceiveAsync(buffer, SocketFlags.None, waiting.Token).ConfigureAwait(false);
                    UdpTrackerMessage answer = UdpTrackerMessage.DecodeMessage(buffer.AsSpan(0, length), MessageType.Response, family);
                    if (answer.TransactionId != message.TransactionId)
                    {
                        continue; // the answer to an earlier question
                    }

                    return answer switch
                    {
                        T expected => expected,
                        ErrorMessage error => throw new TrackerException(error.Error),
                        _ => throw new InvalidDataException("The tracker gave an answer of another kind."),
                    };
                }
            }
            catch (OperationCanceledException) when (!stopping.IsCancellationRequested)
            {
                // No answer in time: ask again.
            }
        }

        throw new OperationCanceledException("The tracker did not respond.");
    }
}
