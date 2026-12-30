using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Wintor.Core.Feeds;

/// <summary>
/// What identifies a torrent whatever site it came from. Reads just enough of a magnet link or a .torrent file to
/// recognize one Wintor has already added; the engine does the full parse.
/// </summary>
public static class InfoHash
{
    private const int MaxDepth = 32;
    private const string Base32 = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    /// <summary>Upper-case hex for a v1 (hex or base32) or v2 hash; null for anything else.</summary>
    public static string? Normalize(string? text)
    {
        string value = text?.Trim().ToUpperInvariant() ?? "";
        if (value.Length is 40 or 64)
        {
            return value.All(char.IsAsciiHexDigit) ? value : null;
        }

        // The v2 hash in a magnet link has a two-byte prefix: SHA-256, 32 bytes.
        if (value.Length == 68 && value.StartsWith("1220", StringComparison.Ordinal))
        {
            return Normalize(value[4..]);
        }

        if (value.Length != 32 || value.Any(c => !Base32.Contains(c, StringComparison.Ordinal)))
        {
            return null;
        }

        byte[] bytes = new byte[20];
        for (int i = 0; i < 160; i++)
        {
            int bit = (Base32.IndexOf(value[i / 5], StringComparison.Ordinal) >> (4 - (i % 5))) & 1;
            bytes[i / 8] |= (byte)(bit << (7 - (i % 8)));
        }

        return Convert.ToHexString(bytes);
    }

    public static string? FromMagnet(string? magnetLink) =>
        GetParameters(magnetLink)
            .Where(p => p.Name == "xt" && p.Value.StartsWith("urn:bt", StringComparison.OrdinalIgnoreCase))
            .Select(p => Normalize(p.Value[(p.Value.LastIndexOf(':') + 1)..]))
            .FirstOrDefault(hash => hash is not null);

    /// <summary>The name a magnet link carries.</summary>
    internal static string? NameFromMagnet(string? magnetLink) =>
        GetParameters(magnetLink).FirstOrDefault(p => p.Name == "dn").Value;

    /// <summary>
    /// False when the bytes are not a .torrent file. Sites answer with a login or error page and status 200, so this
    /// is the only way to tell.
    /// </summary>
    public static bool TryFromTorrentFile(ReadOnlySpan<byte> file, [NotNullWhen(true)] out string? infoHash)
    {
        infoHash = null;
        int position = 0;
        if (!Enter(file, ref position))
        {
            return false;
        }

        while (position < file.Length && file[position] != 'e')
        {
            if (!TryReadString(file, ref position, out ReadOnlySpan<byte> key))
            {
                return false;
            }

            int start = position;
            if (!TrySkip(file, ref position, 0))
            {
                return false;
            }

            if (key.SequenceEqual("info"u8))
            {
                infoHash = HashInfo(file[start..position]);
            }
        }

        if (position >= file.Length)
        {
            infoHash = null; // cut off
        }

        return infoHash is not null;
    }

    private static string? HashInfo(ReadOnlySpan<byte> info)
    {
        int position = 0;
        bool hasPieces = false, hasTree = false;
        if (!Enter(info, ref position))
        {
            return null;
        }

        while (info[position] != 'e')
        {
            if (!TryReadString(info, ref position, out ReadOnlySpan<byte> key) || !TrySkip(info, ref position, 0))
            {
                return null;
            }

            hasPieces |= key.SequenceEqual("pieces"u8);
            hasTree |= key.SequenceEqual("file tree"u8);
        }

        return hasPieces ? Convert.ToHexString(SHA1.HashData(info))
            : hasTree ? Convert.ToHexString(SHA256.HashData(info))
            : null;
    }

    private static bool Enter(ReadOnlySpan<byte> data, ref int position)
    {
        if (data.IsEmpty || data[0] != 'd')
        {
            return false;
        }

        position = 1;
        return true;
    }

    private static bool TrySkip(ReadOnlySpan<byte> data, ref int position, int depth)
    {
        if (position >= data.Length || depth > MaxDepth)
        {
            return false;
        }

        byte type = data[position];
        if (type == 'i')
        {
            int length = data[position..].IndexOf((byte)'e');
            position += length + 1;
            return length > 1;
        }

        if (type is not ((byte)'l' or (byte)'d'))
        {
            return TryReadString(data, ref position, out _);
        }

        position++;
        while (position < data.Length && data[position] != 'e')
        {
            if ((type == 'd' && !TryReadString(data, ref position, out _)) || !TrySkip(data, ref position, depth + 1))
            {
                return false;
            }
        }

        return position++ < data.Length;
    }

    private static bool TryReadString(ReadOnlySpan<byte> data, ref int position, out ReadOnlySpan<byte> value)
    {
        value = default;
        long length = 0;
        int start = position;
        while (position < data.Length && char.IsAsciiDigit((char)data[position]) && length <= data.Length)
        {
            length = (length * 10) + (data[position++] - '0');
        }

        if (position == start || position >= data.Length || data[position] != ':' || length > data.Length - position - 1)
        {
            return false;
        }

        value = data.Slice(position + 1, (int)length);
        position += 1 + (int)length;
        return true;
    }

    private static IEnumerable<(string Name, string Value)> GetParameters(string? magnetLink)
    {
        if (!TorrentInput.IsMagnetLink(magnetLink))
        {
            yield break;
        }

        string link = magnetLink!.Trim();
        foreach (string pair in link[(link.IndexOf('?', StringComparison.Ordinal) + 1)..].Split('&'))
        {
            int equals = pair.IndexOf('=', StringComparison.Ordinal);
            if (equals > 0)
            {
                yield return (pair[..equals].ToLowerInvariant(), Uri.UnescapeDataString(pair[(equals + 1)..].Replace('+', ' ')));
            }
        }
    }
}
