using System.Security.Cryptography;
using System.Text.Json;
using MonoTorrent.BEncoding;

namespace Wintor.EngineBench;

internal sealed record InternetTorrent(string Name, string Page, string Torrent);

internal sealed record FetchedTorrent(InternetTorrent Source, string Path, long Size, string InfoHash, int WebSeeds);

/// <summary>The official torrents in torrents.json. Only the small .torrent files are fetched here.</summary>
internal static class InternetTorrents
{
    public static IReadOnlyList<InternetTorrent> Load(string path) =>
        JsonSerializer.Deserialize<List<InternetTorrent>>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    public static async Task<IReadOnlyList<FetchedTorrent>> FetchAsync(IEnumerable<InternetTorrent> torrents, string folder)
    {
        Directory.CreateDirectory(folder);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        return await Task.WhenAll(torrents.Select(t => FetchAsync(http, t, folder)));
    }

    private static async Task<FetchedTorrent> FetchAsync(HttpClient http, InternetTorrent torrent, string folder)
    {
        if (!torrent.Torrent.StartsWith("https://", StringComparison.Ordinal))
        {
            throw new UsageException($"{torrent.Name}: only https links.");
        }

        byte[]? data = null;
        for (int attempt = 1; data is null; attempt++)
        {
            try
            {
                data = await http.GetByteArrayAsync(torrent.Torrent);
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                if (attempt == 3)
                {
                    throw new UsageException($"{torrent.Name}: {torrent.Torrent} cannot be fetched ({e.Message}). A new release? See {torrent.Page}.");
                }

                await Task.Delay(1000 * attempt);
            }
        }

        var root = (BEncodedDictionary)BEncodedValue.Decode(data);
        var info = (BEncodedDictionary)root["info"];
        long size = info.TryGetValue("length", out BEncodedValue? length)
            ? ((BEncodedNumber)length).Number
            : ((BEncodedList)info["files"]).Sum(f => ((BEncodedNumber)((BEncodedDictionary)f)["length"]).Number);
        int webSeeds = root.TryGetValue("url-list", out BEncodedValue? urls) ? urls is BEncodedList list ? list.Count : 1 : 0;
        string path = Path.Combine(folder, torrent.Name + ".torrent");
        await File.WriteAllBytesAsync(path, data);
        return new FetchedTorrent(torrent, path, size, Convert.ToHexString(SHA1.HashData(info.Encode())), webSeeds);
    }
}
