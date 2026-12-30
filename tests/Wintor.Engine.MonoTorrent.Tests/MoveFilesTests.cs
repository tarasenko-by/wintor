using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Client;
using Wintor.Core;

namespace Wintor.Engine.MonoTorrent.Tests;

/// <summary>
/// Moving files to another folder (<see cref="ITorrentEngine.MoveAsync"/>) and finding files the user moved, with made-up
/// files and no peers. "Copies" is a move to another drive; there is only one here, so the engine is told.
/// </summary>
public sealed class MoveFilesTests : IDisposable
{
    private const int Piece = 16 * 1024;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    private string Old => Path.Combine(_root, "old");

    private string New => Path.Combine(_root, "new");

    [Theory]
    [InlineData(TorrentStatus.Seeding, false, true)]
    [InlineData(TorrentStatus.Seeding, true, true)]
    [InlineData(TorrentStatus.Paused, true, true)]
    [InlineData(TorrentStatus.Queued, false, false)]
    [InlineData(TorrentStatus.Seeding, true, false)]
    public async Task GoesOnFromTheNewFolder_AlsoAfterARestart(TorrentStatus before, bool copies, bool ownFolder)
    {
        string id;
        await using (MonoTorrentEngine engine = await CreateEngineAsync(copies))
        {
            id = await SeedAsync(engine, "Film", ownFolder);
            await (before switch
            {
                TorrentStatus.Paused => engine.PauseAsync(id),
                TorrentStatus.Queued => engine.QueueAsync(id),
                _ => Task.CompletedTask,
            });

            Task moving = engine.MoveAsync([id], New);
            Assert.Equal(TorrentStatus.Moving, engine.GetSnapshots().Single().Status);
            await moving;
            await AssertMovedAsync(engine, before, ownFolder);

            // Not only the names: what is there is the torrent.
            await engine.RecheckAsync([id]);
            await AssertMovedAsync(engine, before, ownFolder);
        }

        await using MonoTorrentEngine restarted = await CreateEngineAsync(copies);
        await AssertMovedAsync(restarted, before, ownFolder);
        Assert.False(File.Exists(MovesPath));
    }

    [Fact]
    public async Task Several_OneCannotBeMoved_TheOthersAre()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string[] ids = [await SeedAsync(engine, "a"), await SeedAsync(engine, "b"), await SeedAsync(engine, "c")];
        Directory.CreateDirectory(Path.Combine(New, "b"));
        string theirs = Path.Combine(New, "b", "one.bin");
        await File.WriteAllTextAsync(theirs, "theirs");

        var error = await Assert.ThrowsAsync<TorrentActionException>(() => engine.MoveAsync(ids, New));

        TorrentFailure failure = error.Failures.Single();
        Assert.Equal((ids[1], FilesMoveProblem.AlreadyThere, theirs), (failure.Id, ((FilesMoveException)failure.Error).Problem, ((FilesMoveException)failure.Error).Path));
        Assert.Equal("theirs", await File.ReadAllTextAsync(theirs));
        await WaitUntilAsync(() => engine.GetSnapshots().All(s => s is { Status: TorrentStatus.Seeding, IsComplete: true }));
        Assert.Equal([New, Old, New], ids.Select(id => Of(engine, id).SavePath));
        Assert.True(File.Exists(Path.Combine(Old, "b", "one.bin")));
        Assert.False(Directory.Exists(Path.Combine(Old, "a")));
        Assert.False(File.Exists(MovesPath));
    }

    [Fact]
    public async Task FileOpenInAPlayer_OnOneDrive_StaysAndIsNamed_OnAnotherDriveItGoesLater()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        engine.CleanAgainAfter = TimeSpan.FromMilliseconds(200);
        string id = await SeedAsync(engine, "Film");
        string file = Path.Combine(Old, "Film", "one.bin");
        using (File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            var error = await Assert.ThrowsAsync<TorrentActionException>(() => engine.MoveAsync([id], New));
            var problem = (FilesMoveException)error.Failures.Single().Error;
            Assert.Equal((FilesMoveProblem.InUse, file), (problem.Problem, problem.Path));
            await WaitUntilAsync(() => Of(engine, id) is { Status: TorrentStatus.Seeding, IsComplete: true } s && s.SavePath == Old);

            engine.MoveCopies = true;
            await engine.MoveAsync([id], New);
            await WaitUntilAsync(() => Of(engine, id).Status == TorrentStatus.Seeding);
            Assert.Equal(New, Of(engine, id).SavePath);
            Assert.True(File.Exists(file));
        }

        await WaitUntilAsync(() => !Directory.Exists(Path.Combine(Old, "Film")) && !File.Exists(MovesPath));
        await AssertMovedAsync(engine, TorrentStatus.Seeding, ownFolder: true);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("remove")]
    [InlineData("elsewhere")]
    public async Task CalledOffWhileCopying(string how)
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync(copies: true);
        string id = await SeedAsync(engine, "Film");
        string waiting = await SeedAsync(engine, "b");
        var copying = new TaskCompletionSource();
        var goOn = new TaskCompletionSource();
        engine.MoveReached = step =>
        {
            copying.TrySetResult();
            return step == FilesMoveStep.Copying ? goOn.Task : Task.CompletedTask;
        };
        Task moving = engine.MoveAsync([id], New);
        await copying.Task;
        Task alsoMoving = engine.MoveAsync([waiting], New);
        Assert.Equal((0.0, null), (Of(engine, id).FileWork!.Progress, Of(engine, waiting).FileWork!.Progress));

        // The one that only waits goes on at once.
        await engine.CancelMoveAsync([waiting]);
        await alsoMoving.WaitAsync(TimeSpan.FromSeconds(5));
        await WaitUntilAsync(() => Of(engine, waiting) is { Status: TorrentStatus.Seeding } s && s.SavePath == Old);

        string elsewhere = Path.Combine(_root, "elsewhere");
        Task then = how switch
        {
            "cancel" => engine.CancelMoveAsync([id]),
            "remove" => engine.RemoveAsync(id, deleteFiles: true),
            _ => engine.MoveAsync([id], elsewhere),
        };
        goOn.SetResult();
        await moving;
        await then;

        Assert.Empty(Directory.EnumerateFileSystemEntries(New));
        if (how == "remove")
        {
            Assert.False(engine.HasTorrent(id));
            Assert.False(File.Exists(Path.Combine(Old, "Film", "one.bin")));
        }
        else
        {
            await WaitUntilAsync(() => Of(engine, id) is { Status: TorrentStatus.Seeding, IsComplete: true });
            string folder = how == "cancel" ? Old : elsewhere;
            Assert.Equal(folder, Of(engine, id).SavePath);
            Assert.True(File.Exists(Path.Combine(folder, "Film", "one.bin")));
            Assert.Equal(how == "cancel", Directory.Exists(Path.Combine(Old, "Film")));
        }

        await WaitUntilAsync(() => !File.Exists(MovesPath));
    }

    [Fact]
    public async Task PausedOnTheWay_IsPausedInTheNewFolder()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync(copies: true);
        string id = await SeedAsync(engine, "Film");
        (Task reached, TaskCompletionSource goOn) = StopAt(engine, FilesMoveStep.Copying);
        Task moving = engine.MoveAsync([id], New);
        await reached;
        Assert.True(Of(engine, id).FileWork!.ThenRuns);
        Task pausing = engine.PauseAsync(id);
        Assert.False(Of(engine, id).FileWork!.ThenRuns);
        goOn.SetResult();
        await Task.WhenAll(moving, pausing);
        await AssertMovedAsync(engine, TorrentStatus.Paused, ownFolder: true);
    }

    [Fact]
    public async Task ClosedWhileCopying_GoesOnAfterTheRestart()
    {
        string id;
        Task moving;
        await using (MonoTorrentEngine engine = await CreateEngineAsync(copies: true))
        {
            id = await SeedAsync(engine, "Film");
            (Task reached, TaskCompletionSource goOn) = StopAt(engine, FilesMoveStep.Copying);
            moving = engine.MoveAsync([id], New);
            await reached;
            _ = Task.Delay(300).ContinueWith(_ => goOn.SetResult());
        }

        await moving;
        Assert.True(File.Exists(Path.Combine(Old, "Film", "one.bin")));
        await using MonoTorrentEngine restarted = await CreateEngineAsync(copies: true);
        await WaitUntilAsync(() => Of(restarted, id).FileWork is null);
        await AssertMovedAsync(restarted, TorrentStatus.Seeding, ownFolder: true);
    }

    /// <summary>
    /// The power goes at each step: everything on disk is put back as it was at that moment, with the engine's own files,
    /// and Wintor starts from that.
    /// </summary>
    [Theory]
    [InlineData(FilesMoveStep.Copying, true)]
    [InlineData(FilesMoveStep.Placing, true)]
    [InlineData(FilesMoveStep.Cleaning, true)]
    [InlineData(FilesMoveStep.Copying, false)]
    [InlineData(FilesMoveStep.Placing, false)]
    [InlineData(FilesMoveStep.Cleaning, false)]
    public async Task PowerCut_LosesNothing(FilesMoveStep at, bool copies)
    {
        string id;
        string[] parts = ["data", "old", "new"];
        await using (MonoTorrentEngine engine = await CreateEngineAsync(copies))
        {
            id = await SeedAsync(engine, "Film");
            engine.MoveReached = step =>
            {
                if (step == at)
                {
                    foreach (string part in parts)
                    {
                        Copy(Path.Combine(_root, part), Path.Combine(_root, "cut", part));
                    }
                }

                return Task.CompletedTask;
            };
            await engine.MoveAsync([id], New);
        }

        foreach (string part in parts)
        {
            Directory.Delete(Path.Combine(_root, part), recursive: true);
            Directory.Move(Path.Combine(_root, "cut", part), Path.Combine(_root, part));
        }

        if (at == FilesMoveStep.Placing)
        {
            // In the middle: one file has its new place, the other does not.
            string to = Path.Combine(New, "Film", "one.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(to)!);
            File.Move(copies ? to + ".wintor-moving" : Path.Combine(Old, "Film", "one.bin"), to);
        }

        await using MonoTorrentEngine restarted = await CreateEngineAsync(copies);
        await WaitUntilAsync(() => Of(restarted, id).FileWork is null);
        await AssertMovedAsync(restarted, TorrentStatus.Seeding, ownFolder: true);
        await restarted.RecheckAsync([id]);
        Assert.True(Of(restarted, id).IsComplete);
        await WaitUntilAsync(() => !File.Exists(MovesPath) && !Directory.Exists(Path.Combine(Old, "Film")));
    }

    [Fact]
    public async Task MagnetWithoutFiles_JustGetsTheOtherFolder()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        await engine.AddMagnetAsync("magnet:?xt=urn:btih:dd8255ecdc7ca55fb0bbf81323d87062db1f6d1c&dn=Big+Buck+Bunny", Old, AddAs.Paused);

        await engine.MoveAsync([engine.GetSnapshots().Single().Id], New);

        Assert.Equal(New, engine.GetSnapshots().Single().SavePath);
    }

    [Fact]
    public async Task ToWhereItIs_DoesNothing()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "Film");

        await engine.MoveAsync([id], Old.ToUpperInvariant() + Path.DirectorySeparatorChar);

        await WaitUntilAsync(() => Of(engine, id).Status == TorrentStatus.Seeding);
        Assert.Equal(Old, Of(engine, id).SavePath);
    }

    [Theory]
    [InlineData("new", "Film", "new")]
    [InlineData(@"new\Film", "Film", "new")]
    [InlineData(@"new\Best film", "Best film", @"new\Best film")]
    public async Task MovedByTheUser_IsFound_CheckedAndKeptAfterARestart(string pointedAt, string folder, string savePath)
    {
        string id;
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            id = await SeedAsync(engine, "Film");
            await engine.PauseAsync(id);
            Directory.CreateDirectory(New);
            Directory.Move(Path.Combine(Old, "Film"), Path.Combine(New, folder));
            await engine.StartAsync(id).ContinueWith(_ => { });
        }

        // Starting it began anew in the old folder; that is not what this is about.
        Directory.Delete(Old, recursive: true);
        await using (MonoTorrentEngine engine = await CreateEngineAsync())
        {
            await engine.LocateFilesAsync([id], Path.Combine(_root, pointedAt));
            await WaitUntilAsync(() => Of(engine, id) is { Status: TorrentStatus.Seeding, IsComplete: true });
        }

        await using MonoTorrentEngine restarted = await CreateEngineAsync();
        await WaitUntilAsync(() => Of(restarted, id) is { Status: TorrentStatus.Seeding, IsComplete: true });
        Assert.Equal(Path.Combine(_root, savePath), Of(restarted, id).SavePath);
        Assert.Equal(Path.Combine(New, folder), Of(restarted, id).ContentPath);
        Assert.False(Directory.Exists(Old));
    }

    [Fact]
    public async Task Located_WhereOtherFilesAre_IsRefused_AndDownloadsNothing()
    {
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "Film");
        await engine.PauseAsync(id);
        Directory.Move(Path.Combine(Old, "Film"), Path.Combine(Old, "away"));
        await engine.RecheckAsync([id]);
        Assert.Equal(TorrentProblem.FilesMissing, Of(engine, id).Problem);

        await AssertProblemAsync(engine, id, Old, FilesMoveProblem.NotFound);

        // The same name, another size: the torrent would write into it.
        string theirs = Path.Combine(New, "Film", "one.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(theirs)!);
        await File.WriteAllTextAsync(theirs, "theirs");
        await AssertProblemAsync(engine, id, New, FilesMoveProblem.Different);

        Assert.Equal("theirs", await File.ReadAllTextAsync(theirs));
        Assert.Equal((TorrentProblem.FilesMissing, Old), (Of(engine, id).Problem, Of(engine, id).SavePath));
        Assert.False(Directory.Exists(Path.Combine(Old, "Film")));
    }

    [Fact]
    public async Task FolderAndFileNames_AreThoseOfMonoTorrent()
    {
        Assert.True(TorrentPaths.IsSupported);
        await using MonoTorrentEngine engine = await CreateEngineAsync();
        string id = await SeedAsync(engine, "Film");
        string[] before = [.. (await engine.GetDetailsAsync(id))!.Files.Select(f => f.FullPath)];
        await engine.MoveAsync([id], New);
        Assert.Equal(before.Select(f => f.Replace(Old, New)), (await engine.GetDetailsAsync(id))!.Files.Select(f => f.FullPath));
        Assert.Equal(3, before.Length);
    }

    private static async Task AssertProblemAsync(MonoTorrentEngine engine, string id, string folder, FilesMoveProblem problem)
    {
        var error = await Assert.ThrowsAsync<TorrentActionException>(() => engine.LocateFilesAsync([id], folder));
        Assert.Equal(problem, ((FilesMoveException)error.Failures.Single().Error).Problem);
    }

    private async Task AssertMovedAsync(MonoTorrentEngine engine, TorrentStatus status, bool ownFolder)
    {
        await WaitUntilAsync(() => engine.GetSnapshots().Single().Status == status);
        TorrentSnapshot torrent = engine.GetSnapshots().Single();
        Assert.True(torrent.IsComplete || status != TorrentStatus.Seeding);
        Assert.Equal((New, ownFolder ? Path.Combine(New, "Film") : New), (torrent.SavePath, torrent.ContentPath));
        Assert.Equal(
            ownFolder ? [@"Film\one.bin", @"Film\sub\two.bin", @"Film\zero"] : ["Film.bin"],
            Directory.EnumerateFiles(New, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(New, f)).Order());
        Assert.Empty(Directory.EnumerateFileSystemEntries(Old));
    }

    private static (Task Reached, TaskCompletionSource GoOn) StopAt(MonoTorrentEngine engine, FilesMoveStep at)
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var goOn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.MoveReached = step =>
        {
            if (step != at)
            {
                return Task.CompletedTask;
            }

            reached.TrySetResult();
            return goOn.Task;
        };
        return (reached.Task, goOn);
    }

    private static TorrentSnapshot Of(MonoTorrentEngine engine, string id) => engine.GetSnapshots().Single(s => s.Id == id);

    private string MovesPath => Path.Combine(_root, "data", "moves.json");

    /// <summary>A torrent whose files are there, seeding: of three files in a folder, or of one.</summary>
    private async Task<string> SeedAsync(MonoTorrentEngine engine, string name, bool ownFolder = true)
    {
        string source = Path.Combine(Old, ownFolder ? name : name + ".bin");
        Directory.CreateDirectory(Old);
        if (ownFolder)
        {
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            await File.WriteAllBytesAsync(Path.Combine(source, "one.bin"), RandomBytes(5 * Piece + 100));
            await File.WriteAllBytesAsync(Path.Combine(source, "sub", "two.bin"), RandomBytes(3 * Piece));
            await File.WriteAllBytesAsync(Path.Combine(source, "zero"), []);
        }
        else
        {
            await File.WriteAllBytesAsync(source, RandomBytes(4 * Piece));
        }

        string torrentPath = Path.Combine(_root, name + ".torrent");
        var torrent = await new TorrentCreator(TorrentType.V1Only) { PieceLength = Piece }.CreateAsync(new TorrentFileSource(source));
        await File.WriteAllBytesAsync(torrentPath, torrent.Encode());
        string id = await engine.AddTorrentFileAsync(torrentPath, Old);
        await WaitUntilAsync(() => Of(engine, id).Status == TorrentStatus.Seeding);
        return id;
    }

    private static byte[] RandomBytes(int size)
    {
        var bytes = new byte[size];
        Random.Shared.NextBytes(bytes);
        return bytes;
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        if (!Directory.Exists(from))
        {
            return;
        }

        foreach (string folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(folder.Replace(from, to));
        }

        foreach (string file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            File.Copy(file, file.Replace(from, to));
        }
    }

    private async Task<MonoTorrentEngine> CreateEngineAsync(bool copies = false)
    {
        var engine = new MonoTorrentEngine(new EngineOptions { DataDirectory = Path.Combine(_root, "data"), ListenPort = FreePort() }) { MoveCopies = copies };
        await engine.InitializeAsync();
        return engine;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        DateTime until = DateTime.UtcNow.AddSeconds(20);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out.");
            await Task.Delay(20);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
