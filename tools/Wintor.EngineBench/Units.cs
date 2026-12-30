using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Wintor.EngineBench;

internal sealed class UsageException(string message) : Exception(message);

internal static class Units
{
    /// <summary>"64M" = 64 MiB; plain numbers are bytes (or a plain count).</summary>
    public static long ParseSize(string text)
    {
        text = text.Trim();
        long unit = text.Length == 0 ? 0 : char.ToUpperInvariant(text[^1]) switch
        {
            'K' => 1L << 10,
            'M' => 1L << 20,
            'G' => 1L << 30,
            _ => 1,
        };
        string digits = unit > 1 ? text[..^1] : text;
        return double.TryParse(digits, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value)
            ? (long)(value * unit)
            : throw new UsageException($"'{text}' is not a size.");
    }

    public static string Size(double bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (1L << 30):0.00} GiB",
        >= 1L << 20 => $"{bytes / (1L << 20):0.0} MiB",
        _ => $"{bytes / 1024:0} KiB",
    };

    /// <summary>
    /// A port free for TCP and UDP right now, on every address. Below 49152, where Windows takes the ports of outgoing
    /// connections from: with hundreds of loopback addresses one of those would soon be in the way.
    /// </summary>
    public static int FreePort()
    {
        for (int i = 0; i < 100; i++)
        {
            int port = Random.Shared.Next(20_000, 45_000);
            try
            {
                // Windows also reserves ranges that show up in no list of listeners.
                using var tcp = new TcpListener(IPAddress.Loopback, port);
                tcp.Start();
            }
            catch (SocketException)
            {
                continue;
            }

            if (IsFree(port))
            {
                return port;
            }
        }

        throw new InvalidOperationException("No free port.");
    }

    public static bool IsFree(int port)
    {
        var used = System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties();
        return used.GetActiveTcpListeners().All(e => e.Port != port) && used.GetActiveUdpListeners().All(e => e.Port != port);
    }
}
