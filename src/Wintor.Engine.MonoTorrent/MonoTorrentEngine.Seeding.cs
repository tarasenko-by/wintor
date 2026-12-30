using System.Text.Json;
using System.Text.Json.Serialization;
using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent;

/// <summary>
/// How much and how long torrents have seeded, and the limit after which they are paused. MonoTorrent counts only from
/// one start to the next, so the totals are kept here.
/// </summary>
public sealed partial class MonoTorrentEngine
{
    private static readonly TimeSpan SeedingInterval = TimeSpan.FromSeconds(1);

    // A power cut loses at most this much.
    private static readonly TimeSpan SeedingSaveInterval = TimeSpan.FromMinutes(1);

    // Guards what follows; taken inside _idsLock, never around it.
    private readonly Lock _seedingLock = new();
    private readonly SemaphoreSlim _seedingFileLock = new(1, 1);
    private readonly CancellationTokenSource _seedingEnd = new();
    private Dictionary<string, SeedingRecord> _seeding = [];
    private SeedingLimit _generalSeedingLimit = SeedingLimit.None;
    private Task _watchingSeeding = Task.CompletedTask;
    private long _seedingCountedAt;

    private string SeedingPath => Path.Combine(_options.DataDirectory, "seeding.json");

    public Task SetSeedingLimitAsync(IReadOnlyCollection<string> ids, SeedingLimit? limit)
    {
        lock (_seedingLock)
        {
            foreach (string id in ids)
            {
                SeedingRecord record = RecordOf(id);
                record.HasOwnLimit = limit is not null;
                record.LimitRatio = limit?.Ratio;
                record.LimitSeconds = limit?.Time?.TotalSeconds;

                // The new limit is for all it has seeded, also when it was started again after an earlier one.
                record.UploadedBefore = 0;
                record.SecondsBefore = 0;
            }
        }

        return GoOnSeedingAsync(ids);
    }

    public Task SetGeneralSeedingLimitAsync(SeedingLimit limit)
    {
        List<string> ids;
        lock (_seedingLock)
        {
            _generalSeedingLimit = limit;
            ids = [.. _seeding.Where(p => !p.Value.HasOwnLimit).Select(p => p.Key)];
        }

        return _engine is null ? Task.CompletedTask : GoOnSeedingAsync(ids);
    }

    /// <summary>Starts those that stand still only because of a limit that no longer holds them, and saves.</summary>
    private async Task GoOnSeedingAsync(IReadOnlyCollection<string> ids)
    {
        var goOn = new List<string>();
        foreach (TorrentManager manager in Managers().Where(m => ids.Contains(IdOf(m))))
        {
            string id = IdOf(manager);
            bool paused = WantedOf(id) == Wanted.Paused;
            long size = DownloadedSize(manager);
            lock (_seedingLock)
            {
                SeedingRecord record = RecordOf(id);
                if (record.Stop == SeedingStop.None)
                {
                    continue;
                }

                record.Stop = Check(record, size);
                if (record.Stop == SeedingStop.None && paused)
                {
                    goOn.Add(id);
                }
            }
        }

        await SaveSeedingAsync();
        if (goOn.Count > 0)
        {
            await StartAsync(goOn);
        }
    }

    /// <summary>
    /// Started again after its limit: the user wants it to seed on, so the limit counts anew from here. Otherwise it
    /// would stop within a second.
    /// </summary>
    private void SeedAnew(string id)
    {
        lock (_seedingLock)
        {
            if (_seeding.TryGetValue(id, out SeedingRecord? record) && record.Stop != SeedingStop.None)
            {
                record.Stop = SeedingStop.None;
                record.UploadedBefore = record.Uploaded;
                record.SecondsBefore = record.Seconds;
            }
        }
    }

    private async Task WatchSeedingAsync()
    {
        using var timer = new PeriodicTimer(SeedingInterval);
        long savedAt = Environment.TickCount64;
        try
        {
            while (await timer.WaitForNextTickAsync(_seedingEnd.Token))
            {
                try
                {
                    List<string> done = CountSeeding();
                    if (done.Count > 0 || Environment.TickCount64 - savedAt >= SeedingSaveInterval.TotalMilliseconds)
                    {
                        // Before they stop: a crash in between must not lose why.
                        savedAt = Environment.TickCount64;
                        await SaveSeedingAsync();
                    }

                    if (done.Count > 0)
                    {
                        await PauseAsync(done);
                    }
                }
                catch (Exception e) when (!_seedingEnd.IsCancellationRequested)
                {
                    // Tried again with the next tick.
                    Log?.Invoke("Seeding limits could not be applied.", e);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Adds what was seeded since the last time. Returns the torrents that have reached their limit.</summary>
    private List<string> CountSeeding()
    {
        // Not the time the PC was asleep.
        long now = Environment.TickCount64;
        double seconds = Math.Min((now - _seedingCountedAt) / 1000.0, 5 * SeedingInterval.TotalSeconds);
        _seedingCountedAt = now;

        var done = new List<string>();
        foreach (TorrentManager manager in Managers())
        {
            string id = IdOf(manager);
            bool seeding = manager.State == TorrentState.Seeding && SelectedProgress(manager) >= 100 && !MustStandStill(id);
            bool wantsToRun = WantedOf(id) == Wanted.Running;
            long sent = manager.Monitor.DataBytesSent;
            long size = seeding ? DownloadedSize(manager) : 0;
            lock (_seedingLock)
            {
                if (!seeding && sent == 0 && !_seeding.ContainsKey(id))
                {
                    continue;
                }

                SeedingRecord record = RecordOf(id);

                // Less than before: MonoTorrent began to count anew.
                record.Uploaded += sent >= record.Sent ? sent - record.Sent : sent;
                record.Sent = sent;
                if (!seeding)
                {
                    continue;
                }

                record.Seconds += seconds;
                if (wantsToRun && Check(record, size) is var stop and not SeedingStop.None)
                {
                    record.Stop = stop;
                    done.Add(id);
                }
            }
        }

        return done;
    }

    private SeedingStop Check(SeedingRecord record, long size) =>
        LimitOf(record).Check(
            size > 0 ? (double)(record.Uploaded - record.UploadedBefore) / size : 0,
            TimeSpan.FromSeconds(record.Seconds - record.SecondsBefore));

    private SeedingLimit LimitOf(SeedingRecord record) => record.HasOwnLimit ? OwnLimitOf(record) : _generalSeedingLimit;

    private static SeedingLimit OwnLimitOf(SeedingRecord record) =>
        new(record.LimitRatio, record.LimitSeconds is { } s ? TimeSpan.FromSeconds(s) : null);

    private static long DownloadedSize(TorrentManager manager) =>
        manager.Torrent is { } torrent ? (long)(SelectedSize(manager, torrent) * SelectedProgress(manager) / 100) : 0;

    /// <summary>For the holder of the lock.</summary>
    private SeedingRecord RecordOf(string id)
    {
        if (!_seeding.TryGetValue(id, out SeedingRecord? record))
        {
            _seeding[id] = record = new SeedingRecord();
        }

        return record;
    }

    private SeedingInfo SeedingOf(string id, bool standsStill)
    {
        lock (_seedingLock)
        {
            return _seeding.TryGetValue(id, out SeedingRecord? record)
                ? new SeedingInfo(
                    record.Uploaded,
                    TimeSpan.FromSeconds(record.Seconds),
                    record.HasOwnLimit ? OwnLimitOf(record) : null,
                    LimitOf(record),
                    standsStill ? record.Stop : SeedingStop.None)
                : SeedingInfo.Empty with { Limit = _generalSeedingLimit };
        }
    }

    private async Task StartWatchingSeedingAsync()
    {
        if (File.Exists(SeedingPath))
        {
            try
            {
                await using FileStream file = File.OpenRead(SeedingPath);
                Dictionary<string, SeedingRecord> saved =
                    await JsonSerializer.DeserializeAsync(file, SeedingJsonContext.Default.DictionaryStringSeedingRecord) ?? [];
                HashSet<string> ids = Managers().Select(IdOf).ToHashSet();
                lock (_seedingLock)
                {
                    _seeding = saved.Where(p => p.Value is not null && ids.Contains(p.Key)).ToDictionary();
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                Log?.Invoke("What was seeded so far could not be read.", e);
            }
        }

        _seedingCountedAt = Environment.TickCount64;
        _watchingSeeding = Task.Run(WatchSeedingAsync);
    }

    private async Task StopWatchingSeedingAsync()
    {
        await _seedingEnd.CancelAsync();
        await _watchingSeeding;
        CountSeeding();
        try
        {
            await SaveSeedingAsync();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Log?.Invoke("What was seeded could not be saved.", e);
        }
    }

    private async Task ForgetSeedingAsync(Func<string, bool> isGone)
    {
        lock (_seedingLock)
        {
            if (_seeding.Keys.Where(isGone).ToList() is not { Count: > 0 } gone)
            {
                return;
            }

            gone.ForEach(id => _seeding.Remove(id));
        }

        await SaveSeedingAsync();
    }

    /// <summary>Writes the file whole: a crash leaves the earlier one or this one.</summary>
    private async Task SaveSeedingAsync()
    {
        await _seedingFileLock.WaitAsync();
        try
        {
            byte[] json;
            lock (_seedingLock)
            {
                json = JsonSerializer.SerializeToUtf8Bytes(_seeding, SeedingJsonContext.Default.DictionaryStringSeedingRecord);
            }

            string path = SeedingPath + ".new";
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await file.WriteAsync(json);
                file.Flush(flushToDisk: true);
            }

            File.Move(path, SeedingPath, overwrite: true);
        }
        finally
        {
            _seedingFileLock.Release();
        }
    }
}

/// <summary>What a torrent has seeded, and its own limit.</summary>
internal sealed class SeedingRecord
{
    public long Uploaded { get; set; }

    public double Seconds { get; set; }

    /// <summary>What it had when it was started again after a limit; that limit counts from here.</summary>
    public long UploadedBefore { get; set; }

    public double SecondsBefore { get; set; }

    /// <summary>False: the general limit applies. An own one of nothing means that it seeds without end.</summary>
    public bool HasOwnLimit { get; set; }

    public double? LimitRatio { get; set; }

    public double? LimitSeconds { get; set; }

    public SeedingStop Stop { get; set; }

    /// <summary>MonoTorrent's counter when it was last looked at.</summary>
    [JsonIgnore]
    public long Sent { get; set; }
}

[JsonSerializable(typeof(Dictionary<string, SeedingRecord>))]
[JsonSourceGenerationOptions(WriteIndented = true, UseStringEnumConverter = true)]
internal sealed partial class SeedingJsonContext : JsonSerializerContext;
