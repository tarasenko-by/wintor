using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using MonoTorrent.BEncoding;

namespace Wintor.EngineBench;

/// <summary>
/// A one-file torrent whose content is computed, not stored: any part can be produced at memory speed, so the seeders
/// need neither disk nor a real client, and neither measured engine is limited by the other one's upload.
/// </summary>
internal sealed class SyntheticTorrent
{
    public const int Block = 16 * 1024;

    // Incompressible, so a compressing or deduplicating drive has no advantage.
    private static readonly byte[] Pool = CreatePool();

    private readonly int _seed;

    public SyntheticTorrent(string name, long size, int seed, Uri announce)
    {
        Name = name;
        Size = size;
        _seed = seed;
        PieceLength = size >= 1L << 30 ? 1 << 20 : 1 << 18;
        PieceCount = (int)((size + PieceLength - 1) / PieceLength);

        var hashes = new byte[PieceCount * 20];
        Parallel.For(0, PieceCount, () => new byte[PieceLength], (i, _, buffer) =>
        {
            long offset = (long)i * PieceLength;
            Span<byte> piece = buffer.AsSpan(0, (int)Math.Min(PieceLength, size - offset));
            Fill(piece, offset);
            SHA1.HashData(piece, hashes.AsSpan(i * 20, 20));
            return buffer;
        }, _ => { });

        var info = new BEncodedDictionary
        {
            ["length"] = new BEncodedNumber(size),
            ["name"] = new BEncodedString(name),
            ["piece length"] = new BEncodedNumber(PieceLength),
            ["pieces"] = new BEncodedString(hashes),
            // No DHT, peer exchange or local discovery: the only peers are ours.
            ["private"] = new BEncodedNumber(1),
        };
        InfoHash = SHA1.HashData(info.Encode());
        TorrentFile = new BEncodedDictionary
        {
            ["announce"] = new BEncodedString(announce.ToString()),
            ["info"] = info,
        }.Encode();
    }

    public string Name { get; }

    public long Size { get; }

    public int PieceLength { get; }

    public int PieceCount { get; }

    public byte[] InfoHash { get; }

    public byte[] TorrentFile { get; }

    /// <summary>What the tracker answers: the seeders of this torrent and, for realism, addresses nobody answers at.</summary>
    public IReadOnlyList<IPEndPoint> Peers { get; set; } = [];

    public void Fill(Span<byte> target, long offset)
    {
        Span<byte> stamp = stackalloc byte[16];
        while (!target.IsEmpty)
        {
            long block = offset / Block;
            int within = (int)(offset % Block);
            int count = Math.Min(Block - within, target.Length);
            int slot = (int)((ulong)(block * 2654435761 + _seed * 40503L) % (ulong)(Pool.Length / Block));
            Pool.AsSpan(slot * Block + within, count).CopyTo(target);
            if (within < stamp.Length)
            {
                // Makes every block of every torrent different.
                BinaryPrimitives.WriteInt64LittleEndian(stamp, block);
                BinaryPrimitives.WriteInt64LittleEndian(stamp[8..], _seed);
                stamp[within..Math.Min(stamp.Length, within + count)].CopyTo(target);
            }

            target = target[count..];
            offset += count;
        }
    }

    public async Task WriteToAsync(string path)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        var buffer = new byte[1 << 20];
        for (long offset = 0; offset < Size; offset += buffer.Length)
        {
            Memory<byte> part = buffer.AsMemory(0, (int)Math.Min(buffer.Length, Size - offset));
            Fill(part.Span, offset);
            await file.WriteAsync(part);
        }
    }

    /// <summary>Whether the client really wrote what it says it has.</summary>
    public async Task<bool> MatchesAsync(string path)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != Size)
        {
            return false;
        }

        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1);
        var actual = new byte[1 << 20];
        var expected = new byte[actual.Length];
        for (long offset = 0; offset < Size; offset += actual.Length)
        {
            int count = (int)Math.Min(actual.Length, Size - offset);
            await file.ReadExactlyAsync(actual.AsMemory(0, count));
            Fill(expected.AsSpan(0, count), offset);
            if (!actual.AsSpan(0, count).SequenceEqual(expected.AsSpan(0, count)))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] CreatePool()
    {
        var pool = new byte[16 << 20];
        new Random(20261230).NextBytes(pool);
        return pool;
    }
}
