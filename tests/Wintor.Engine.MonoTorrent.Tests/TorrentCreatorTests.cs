using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

public sealed class TorrentCreatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));
    private readonly MonoTorrentCreator _creator = new();

    public TorrentCreatorTests() => Directory.CreateDirectory(_root);

    private string At(params string[] parts) => Path.Combine([_root, .. parts]);

    [Fact]
    public async Task File_WithEverythingFilledIn()
    {
        string source = Write(At("film.bin"), 300_000);
        var progress = new List<double>();
        await _creator.CreateAsync(
            new TorrentCreateRequest(source, At("film.torrent"))
            {
                Trackers = [["udp://a.example:1337", "http://b.example/announce"], ["udp://c.example:80"]],
                IsPrivate = true,
                Comment = " Привет ",
            },
            p => { lock (progress) { progress.Add(p); } });

        Torrent torrent = await Torrent.LoadAsync(At("film.torrent"));
        Assert.Equal("film.bin", torrent.Name);
        Assert.Equal(300_000, torrent.Size);
        Assert.True(torrent.IsPrivate);
        Assert.Equal("Привет", torrent.Comment);
        Assert.Equal("Wintor", torrent.CreatedBy);
        Assert.Equal([["udp://a.example:1337", "http://b.example/announce"], ["udp://c.example:80"]], torrent.AnnounceUrls.Select(t => t.ToArray()));
        Assert.All(progress, p => Assert.InRange(p, 0, 1));
        Assert.Contains(1, progress);
    }

    [Fact]
    public async Task ByDefault_NoTrackersAndNotPrivate()
    {
        await _creator.CreateAsync(new TorrentCreateRequest(Write(At("a.bin"), 10), At("a.torrent")));
        Torrent torrent = await Torrent.LoadAsync(At("a.torrent"));
        Assert.Empty(torrent.AnnounceUrls);
        Assert.False(torrent.IsPrivate);
        Assert.DoesNotContain(_root, System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(At("a.torrent"))));
    }

    [Fact]
    public async Task Folder_TakesSubfolders_LeavesHiddenFiles()
    {
        Write(At("show", "1.bin"), 100);
        Write(At("show", "extras", "2.bin"), 200);
        File.SetAttributes(Write(At("show", "Thumbs.db"), 5), FileAttributes.Hidden);
        await _creator.CreateAsync(new TorrentCreateRequest(At("show") + Path.DirectorySeparatorChar, At("show.torrent")));
        Torrent torrent = await Torrent.LoadAsync(At("show.torrent"));
        Assert.Equal("show", torrent.Name);
        Assert.Equal(["1.bin", Path.Combine("extras", "2.bin")], torrent.Files.Select(f => f.Path).Order());
    }

    [Theory]
    [InlineData("missing", "a.torrent", TorrentCreateProblem.NoSource)]
    [InlineData("empty", "a.torrent", TorrentCreateProblem.NothingToShare)]
    [InlineData("zero", "a.torrent", TorrentCreateProblem.NothingToShare)]
    [InlineData("full", @"full\a.torrent", TorrentCreateProblem.SavedInsideSource)]
    public async Task WhatCannotWork_IsNamed_AndLeavesNothing(string source, string target, TorrentCreateProblem expected)
    {
        Directory.CreateDirectory(At("empty"));
        Write(At("zero", "0.bin"), 0);
        Write(At("full", "1.bin"), 10);
        var failure = await Assert.ThrowsAsync<TorrentCreateException>(() => _creator.CreateAsync(new TorrentCreateRequest(At(source), At(target))));
        Assert.Equal(expected, failure.Problem);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task Cancel_LeavesNothing_AndKeepsTheOldFile()
    {
        string source = Write(At("big.bin"), 64 << 20);
        File.WriteAllText(At("big.torrent"), "old");
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _creator.CreateAsync(new TorrentCreateRequest(source, At("big.torrent")), _ => cancel.Cancel(), cancel.Token));
        Assert.Equal("old", File.ReadAllText(At("big.torrent")));
        Assert.Equal([At("big.torrent")], Leftovers());
        File.Delete(source); // no one holds it any more
    }

    /// <summary>The files are where the torrent expects them: the engine checks them and seeds, without a byte downloaded.</summary>
    [Theory]
    [InlineData("one.bin")]
    [InlineData("folder with one")]
    [InlineData("folder")]
    public async Task Seeding_StartsFromTheSameFiles(string name)
    {
        Write(At("share", "one.bin"), 100_000);
        Write(At("share", "folder with one", "1.bin"), 100_000);
        Write(At("share", "folder", "1.bin"), 100_000);
        Write(At("share", "folder", "sub", "2.bin"), 50_000);
        DateTime[] before = [.. Directory.GetFiles(At("share"), "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc)];
        string folder = await _creator.CreateAsync(new TorrentCreateRequest(At("share", name), At("x.torrent")));

        await using var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = At("engine"), ListenPort = FreePort() });
        await engine.InitializeAsync();
        await engine.AddTorrentFileAsync(At("x.torrent"), folder);

        TorrentSnapshot torrent = engine.GetSnapshots().Single();
        for (int i = 0; i < 100 && torrent.Status != TorrentStatus.Seeding; i++)
        {
            await Task.Delay(100);
            torrent = engine.GetSnapshots().Single();
        }

        Assert.Equal(TorrentStatus.Seeding, torrent.Status);
        Assert.True(torrent.IsComplete);
        Assert.Equal(before, Directory.GetFiles(At("share"), "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc));
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string[] Leftovers() => Directory.GetFiles(_root, "*.torrent*").Concat(Directory.GetFiles(_root, "*.tmp")).Distinct().ToArray();

    private static string Write(string path, int size)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
