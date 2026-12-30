using Wintor.Core;

namespace Wintor.Core.Tests;

/// <summary>On one drive the files are renamed, to another they are copied; the tests say which, as there is only one drive.</summary>
public sealed class FilesMoveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));

    private string Old => Path.Combine(_root, "old", "Film");

    private string New => Path.Combine(_root, "new", "Film");

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MovesEverything_AndLeavesWhatIsNotItsOwn(bool copies)
    {
        FilesMove move = Create(copies);
        File.WriteAllText(Path.Combine(Old, "my notes.txt"), "mine");
        var progress = new List<double>();

        move.Check();
        await move.CopyAsync(progress.Add, default);
        Assert.Equal(copies ? 1 : 0, progress.LastOrDefault());
        Assert.All(move.Files, f => Assert.True(File.Exists(f.From)));
        move.Step = FilesMoveStep.Placing;
        move.Place();
        Assert.True(move.Clean());

        AssertIsAt(New);
        Assert.Equal(["my notes.txt"], Directory.EnumerateFileSystemEntries(Old).Select(Path.GetFileName));
        Assert.All(move.Files, f => Assert.Equal(f.Changed, File.GetLastWriteTimeUtc(f.To)));
        AssertNoCopies();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FileOfThatNameThere_IsNeverReplaced(bool copies)
    {
        FilesMove move = Create(copies);
        Directory.CreateDirectory(Path.Combine(New, "sub", "deep"));
        string theirs = move.Files[^1].To;
        File.WriteAllText(theirs, "theirs");
        Assert.Equal(FilesMoveProblem.AlreadyThere, Assert.Throws<FilesMoveException>(() => move.Check()).Problem);

        // It comes only when everything was looked at.
        File.Delete(theirs);
        move.Check();
        await move.CopyAsync(_ => { }, default);
        File.WriteAllText(theirs, "theirs");
        move.Step = FilesMoveStep.Placing;
        Assert.Equal(FilesMoveProblem.AlreadyThere, Assert.Throws<FilesMoveException>(move.Place).Problem);

        AssertIsAt(Old);
        Assert.Equal([theirs], Directory.EnumerateFiles(New, "*", SearchOption.AllDirectories));
        Assert.Equal("theirs", File.ReadAllText(theirs));
    }

    [Fact]
    public void FileInUse_OnOneDrive_IsSaidBeforeAnythingMoves()
    {
        FilesMove move = Create(copies: false);
        using FileStream player = File.Open(move.Files[^1].From, FileMode.Open, FileAccess.Read, FileShare.Read);

        var error = Assert.Throws<FilesMoveException>(() => move.Check());

        Assert.Equal(FilesMoveProblem.InUse, error.Problem);
        Assert.Equal(move.Files[^1].From, error.Path);
    }

    [Fact]
    public void FileOpenedWhileOthersAreRenamed_PutsThemBack()
    {
        FilesMove move = Create(copies: false);
        move.Check();
        using (File.Open(move.Files[^1].From, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            move.Step = FilesMoveStep.Placing;
            Assert.Equal(FilesMoveProblem.InUse, Assert.Throws<FilesMoveException>(move.Place).Problem);
        }

        AssertIsAt(Old);
        Assert.False(Directory.Exists(New));
    }

    [Fact]
    public async Task FileInUse_OnAnotherDrive_IsCopied_AndDeletedLater()
    {
        FilesMove move = Create(copies: true);
        using (File.Open(move.Files[0].From, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            move.Check();
            await move.CopyAsync(_ => { }, default);
            move.Step = FilesMoveStep.Placing;
            move.Place();
            Assert.False(move.Clean());
            Assert.True(File.Exists(move.Files[0].From));
        }

        Assert.True(move.Clean());
        Assert.False(Directory.Exists(Old));
        AssertIsAt(New);
    }

    [Fact]
    public async Task NotEnoughSpace_IsSaidBeforeCopying_AndCountsWhatIsCopied()
    {
        FilesMove move = Create(copies: true);
        var error = Assert.Throws<FilesMoveException>(() => move.Check(_ => move.Total - 1));
        Assert.Equal((FilesMoveProblem.NotEnoughSpace, move.Total, move.Total - 1), (error.Problem, error.Needed, error.Free));

        await move.CopyAsync(_ => { }, default);
        move.Check(_ => 0);
    }

    [Fact]
    public async Task CalledOff_LeavesNothing_OrGoesOnWithTheCopiesItHas()
    {
        FilesMove move = Create(copies: true);
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => move.CopyAsync(p =>
        {
            if (p > 0.6)
            {
                stop.Cancel();
            }
        }, stop.Token));
        string first = move.Files[0].To + ".wintor-moving";
        Assert.True(File.Exists(first));
        DateTime made = File.GetCreationTimeUtc(first);

        // Again: what is whole is not copied twice, what is not starts over.
        await move.CopyAsync(_ => { }, default);
        Assert.Equal(made, File.GetCreationTimeUtc(first));

        move.GiveUp();
        AssertIsAt(Old);
        Assert.False(Directory.Exists(New));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CrashWhileFilesChangePlaces_CanBeFinished_OrTakenBack(bool copies)
    {
        foreach (bool finish in new[] { true, false })
        {
            FilesMove move = Create(copies);
            await move.CopyAsync(_ => { }, default);
            move.Step = FilesMoveStep.Placing;

            // The first file got there, the others did not.
            Directory.CreateDirectory(Path.GetDirectoryName(move.Files[0].To)!);
            File.Move(copies ? move.Files[0].To + ".wintor-moving" : move.Files[0].From, move.Files[0].To);
            if (finish)
            {
                move.Place();
                Assert.True(move.Clean());
                Assert.False(Directory.Exists(Old));
                AssertIsAt(New);
            }
            else
            {
                move.GiveUp();
                AssertIsAt(Old);
                Assert.False(Directory.Exists(New));
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task OldFileThatChangedSince_OrWhoseNewOneIsGone_IsNotDeleted()
    {
        FilesMove move = Create(copies: true);
        await move.CopyAsync(_ => { }, default);
        move.Step = FilesMoveStep.Placing;
        move.Place();
        File.WriteAllText(move.Files[0].From, "edited");
        File.Delete(move.Files[1].To);

        move.Clean();

        Assert.Equal([true, true, false], move.Files.Select(f => File.Exists(f.From)));
    }

    [Fact]
    public async Task FileGoneFromBothPlaces_IsNotPassedOver()
    {
        FilesMove move = Create(copies: false);
        await move.CopyAsync(_ => { }, default);
        move.Step = FilesMoveStep.Placing;
        File.Delete(move.Files[1].From);

        Assert.Throws<FilesMoveException>(move.Place);

        Assert.True(File.Exists(move.Files[0].From));
    }

    [Fact]
    public void KnowsWhetherItIsTheSameDrive()
    {
        Assert.True(FilesMove.IsSameDrive(_root, Path.Combine(Path.GetTempPath().ToUpperInvariant(), "not there yet")));
        Assert.False(FilesMove.IsSameDrive(_root, @"\\server\share\folder"));
    }

    private FilesMove Create(bool copies)
    {
        var files = new List<MovedFile>();
        foreach ((string name, int size) in new[] { ("a.mkv", 3_000_000), (@"sub\b.srt", 2_000_000), (@"sub\deep\empty", 0) })
        {
            string from = Path.Combine(Old, name);
            Directory.CreateDirectory(Path.GetDirectoryName(from)!);
            File.WriteAllBytes(from, Content(name, size));
            File.SetLastWriteTimeUtc(from, new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc));
            files.Add(new MovedFile(from, Path.Combine(New, name), size, File.GetLastWriteTimeUtc(from)));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(New)!);
        return new FilesMove { Id = "a", SavePath = Path.GetDirectoryName(New)!, Files = files, Copies = copies, OldFolder = Old, MadeFolder = New };
    }

    private static byte[] Content(string name, int size)
    {
        var bytes = new byte[size];
        new Random(name.Length).NextBytes(bytes);
        return bytes;
    }

    private void AssertIsAt(string folder)
    {
        Assert.Equal(Content("a.mkv", 3_000_000), File.ReadAllBytes(Path.Combine(folder, "a.mkv")));
        Assert.Equal(Content(@"sub\b.srt", 2_000_000), File.ReadAllBytes(Path.Combine(folder, @"sub\b.srt")));
        Assert.True(File.Exists(Path.Combine(folder, @"sub\deep\empty")));
        AssertNoCopies();
    }

    private void AssertNoCopies() =>
        Assert.Empty(Directory.EnumerateFiles(_root, "*.wintor-moving", SearchOption.AllDirectories));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
