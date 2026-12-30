using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Wintor.Core.Feeds;

/// <summary>What became of a file with the user's data at startup.</summary>
public enum FeedLoadResult
{
    /// <summary>Read, or there is none yet.</summary>
    Ok,

    /// <summary>It was damaged; its copy is used.</summary>
    Restored,

    /// <summary>It was damaged and there is no good copy: starting empty.</summary>
    Lost,

    /// <summary>
    /// It is there but cannot be read now (locked, no access, or written by a newer Wintor). Nothing is saved over it.
    /// </summary>
    Unavailable,
}

/// <summary>
/// The files of the feeds, in a folder of their own: <c>feeds.json</c> (feeds and rules), <c>history.json</c> and the
/// last known items of each feed. A file is replaced as a whole, and then its copy, so a crash or a power cut leaves
/// one of the two.
/// </summary>
public sealed class FeedStore(string directory)
{
    internal const string ConfigName = "feeds.json";
    internal const string HistoryName = "history.json";
    private const int CurrentVersion = 1;

    // Both may be read once at startup, then saving starts from any thread.
    private readonly Lock _lock = new();
    private readonly HashSet<string> _readOnly = [];

    internal (FeedConfig Config, FeedLoadResult Result) LoadConfig()
    {
        (FeedConfig? config, FeedLoadResult result) = Load(ConfigName, FeedJsonContext.Default.FeedConfig, c => c.Version);
        config ??= new FeedConfig();

        // Ids become file names, and addresses are requested: a file edited by hand must not get past the checks.
        config.Feeds.RemoveAll(f => f is null || !Guid.TryParseExact(f.Id, "N", out _) || !FeedAddress.IsWeb(f.Address));
        config.Rules.RemoveAll(r => r is null || string.IsNullOrEmpty(r.Id));
        return (config, result);
    }

    internal (FeedHistory History, FeedLoadResult Result) LoadHistory()
    {
        (FeedHistory? history, FeedLoadResult result) = Load(HistoryName, FeedJsonContext.Default.FeedHistory, h => h.Version);
        history ??= new FeedHistory();
        history.Added.RemoveAll(a => a is null);
        history.Pending.RemoveAll(p => p?.Item is null || p.Item.Keys.Count == 0);
        foreach (string id in history.Feeds.Where(f => f.Value is null).Select(f => f.Key).ToList())
        {
            history.Feeds.Remove(id);
        }

        if (result == FeedLoadResult.Restored)
        {
            // The copy may miss the last items. Better to skip a new one than to bring back removed ones.
            foreach (FeedState state in history.Feeds.Values)
            {
                state.IsPrimed = false;
                state.ETag = state.LastModified = null;
            }
        }

        return (history, result);
    }

    /// <summary>Null when they are not known: then the feed has to be downloaded in full.</summary>
    internal List<FeedItem>? LoadItems(string feedId)
    {
        try
        {
            using FileStream file = File.OpenRead(GetItemsPath(feedId));
            List<FeedItem>? items = JsonSerializer.Deserialize(file, FeedJsonContext.Default.ListFeedItem);
            return items?.TrueForAll(i => i is not null && i.Keys.Count > 0) == true ? items : null;
        }
        catch (Exception e) when (IsFileOrJson(e))
        {
            return null;
        }
    }

    internal bool SaveConfig(FeedConfig config) => Save(ConfigName, config, FeedJsonContext.Default.FeedConfig);

    internal bool SaveHistory(FeedHistory history) => Save(HistoryName, history, FeedJsonContext.Default.FeedHistory);

    internal bool SaveItems(string feedId, List<FeedItem> items) =>
        Save(Path.GetFileName(GetItemsPath(feedId)), items, FeedJsonContext.Default.ListFeedItem, keepCopy: false);

    internal void DeleteItems(string feedId)
    {
        try
        {
            File.Delete(GetItemsPath(feedId));
        }
        catch (Exception e) when (IsFileOrJson(e))
        {
        }
    }

    private string GetItemsPath(string feedId) => Path.Combine(directory, $"items-{feedId}.json");

    private (T? Value, FeedLoadResult Result) Load<T>(string name, JsonTypeInfo<T> type, Func<T, int> getVersion)
        where T : class
    {
        string path = Path.Combine(directory, name);
        bool isDamaged = false;
        foreach (string candidate in new[] { path, path + ".bak" })
        {
            try
            {
                using FileStream file = File.OpenRead(candidate);
                T value = JsonSerializer.Deserialize(file, type) ?? throw new JsonException();
                if (getVersion(value) > CurrentVersion)
                {
                    return Unavailable<T>(name);
                }

                return (value, isDamaged ? FeedLoadResult.Restored : FeedLoadResult.Ok);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                // Only the copy is left: somebody deleted the file itself.
                isDamaged |= candidate == path && File.Exists(path + ".bak");
            }
            catch (Exception e) when (e is JsonException or NotSupportedException or ArgumentException)
            {
                isDamaged = true;
                KeepDamaged(candidate);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return Unavailable<T>(name);
            }
        }

        return (null, isDamaged ? FeedLoadResult.Lost : FeedLoadResult.Ok);
    }

    private (T?, FeedLoadResult) Unavailable<T>(string name)
        where T : class
    {
        lock (_lock)
        {
            _readOnly.Add(name);
        }

        return (null, FeedLoadResult.Unavailable);
    }

    // Kept for a look at what went wrong.
    private static void KeepDamaged(string path)
    {
        try
        {
            File.Move(path, path + ".corrupt", overwrite: true);
        }
        catch (Exception e) when (IsFileOrJson(e))
        {
        }
    }

    private bool Save<T>(string name, T value, JsonTypeInfo<T> type, bool keepCopy = true)
    {
        lock (_lock)
        {
            if (_readOnly.Contains(name))
            {
                return false;
            }

            string path = Path.Combine(directory, name);
            string temporary = path + ".tmp";
            try
            {
                Directory.CreateDirectory(directory);
                using (FileStream file = File.Create(temporary))
                {
                    JsonSerializer.Serialize(file, value, type);
                    file.Flush(flushToDisk: true); // or the rename may reach the disk before the content
                }

                File.Move(temporary, path, overwrite: true);
                if (keepCopy)
                {
                    // Only now, when the file itself is safe: at any moment at least one of the two is whole.
                    File.Copy(path, path + ".bak", overwrite: true);
                }

                return true;
            }
            catch (Exception e) when (IsFileOrJson(e))
            {
                // Disk full or a locked file: goes on in memory, the next save tries again.
                return false;
            }
        }
    }

    private static bool IsFileOrJson(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException or ArgumentException;
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    UseStringEnumConverter = true,
    RespectNullableAnnotations = true,
    IgnoreReadOnlyProperties = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(FeedConfig))]
[JsonSerializable(typeof(FeedHistory))]
[JsonSerializable(typeof(List<FeedItem>))]
internal sealed partial class FeedJsonContext : JsonSerializerContext;
