using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Wintor.EngineBench;

internal sealed record TinyRequest(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, byte[] Body);

internal sealed record TinyResponse(int Status, byte[] Body, string ContentType = "text/plain", string? SetCookie = null)
{
    public static TinyResponse Text(string text, int status = 200) => new(status, Encoding.UTF8.GetBytes(text));
}

/// <summary>Just enough HTTP for a local tracker and a stand-in WebUI; loopback only, one request per connection.</summary>
internal sealed class TinyHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<TinyRequest, TinyResponse> _handler;

    public TinyHttpServer(int port, Func<TinyRequest, TinyResponse> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptAsync();
    }

    public int Port { get; }

    public void Dispose() => _listener.Dispose();

    private async Task AcceptAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = ServeAsync(client);
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                NetworkStream stream = client.GetStream();
                var data = new List<byte>();
                var buffer = new byte[8192];
                int end;
                while ((end = HeaderEnd(data)) < 0)
                {
                    int read = await stream.ReadAsync(buffer);
                    if (read == 0)
                    {
                        return;
                    }

                    data.AddRange(buffer.AsSpan(0, read));
                }

                string[] lines = Encoding.Latin1.GetString([.. data.Take(end)]).Split("\r\n");
                string[] first = lines[0].Split(' ');
                Dictionary<string, string> headers = lines.Skip(1).Select(l => l.Split(':', 2)).Where(p => p.Length == 2)
                    .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => string.Join(", ", g.Select(p => p[1].Trim())), StringComparer.OrdinalIgnoreCase);
                int length = headers.TryGetValue("Content-Length", out string? text) ? int.Parse(text) : 0;
                while (data.Count < end + 4 + length)
                {
                    int read = await stream.ReadAsync(buffer);
                    if (read == 0)
                    {
                        return;
                    }

                    data.AddRange(buffer.AsSpan(0, read));
                }

                string[] target = first[1].Split('?', 2);
                TinyResponse response = _handler(new TinyRequest(
                    first[0], target[0], target.Length > 1 ? target[1] : "", headers, [.. data.Skip(end + 4).Take(length)]));
                string cookie = response.SetCookie is null ? "" : $"Set-Cookie: {response.SetCookie}\r\n";
                await stream.WriteAsync(Encoding.Latin1.GetBytes(
                    $"HTTP/1.1 {response.Status} -\r\nContent-Type: {response.ContentType}\r\n{cookie}Content-Length: {response.Body.Length}\r\nConnection: close\r\n\r\n"));
                await stream.WriteAsync(response.Body);
            }
            catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
            {
                // The other side went away.
            }
        }
    }

    private static int HeaderEnd(List<byte> data)
    {
        for (int i = 0; i + 3 < data.Count; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
            {
                return i;
            }
        }

        return -1;
    }
}
