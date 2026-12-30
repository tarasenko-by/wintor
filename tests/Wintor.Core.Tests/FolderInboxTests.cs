using Wintor.Core;

namespace Wintor.Core.Tests;

public class FolderInboxTests
{
    private static readonly DateTime Day = new(2026, 5, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly List<HandledFile> _handled = [];
    private readonly FolderInbox _inbox;
    private TimeSpan _now = TimeSpan.FromHours(1);

    public FolderInboxTests() => _inbox = new FolderInbox(_handled);

    private static FolderFile File(string name, long length = 100, int minute = 0) => new(name, length, Day.AddMinutes(minute));

    /// <summary>What a look at the folder after <paramref name="seconds"/> would add.</summary>
    private string[] Look(double seconds, params FolderFile[] listing)
    {
        _now += TimeSpan.FromSeconds(seconds);
        _inbox.Update(listing, _now);
        return [.. _inbox.Ready(_now).Select(f => f.Name)];
    }

    [Fact]
    public void NewFile_IsAddedOnceItStaysTheSame()
    {
        Assert.Empty(Look(0, File("a.torrent")));
        Assert.True(_inbox.NeedsLook(_now + FolderInbox.Settle));
        Assert.Equal(["a.torrent"], Look(2, File("a.torrent")));

        _inbox.Done(File("a.torrent"), "hash");
        Assert.Empty(Look(2, File("a.torrent")));
        Assert.False(_inbox.NeedsLook(_now + TimeSpan.FromDays(1)));
    }

    [Fact]
    public void FileStillBeingCopied_Waits()
    {
        Assert.Empty(Look(0, File("a.torrent", 100)));
        Assert.Empty(Look(2, File("a.torrent", 200)));
        Assert.Empty(Look(2, File("a.torrent", 300)));
        Assert.Equal(["a.torrent"], Look(2, File("a.torrent", 300)));
    }

    [Fact]
    public void EmptyPlaceholderOfABrowser_IsLeftAlone()
    {
        Assert.Empty(Look(0, File("a.torrent", 0)));
        Assert.Empty(Look(600, File("a.torrent", 0)));
        Assert.Empty(_inbox.BadFiles);
        Assert.False(_inbox.NeedsLook(_now));
    }

    [Fact]
    public void AddedFile_IsNotAddedAgainAfterARestart()
    {
        Look(0, File("a.torrent"));
        Look(2, File("a.torrent"));
        _inbox.Done(File("a.torrent"), "hash");

        var restarted = new FolderInbox(_handled);
        restarted.Update([File("A.TORRENT")], _now);
        Assert.Empty(restarted.Ready(_now + FolderInbox.Settle));
    }

    [Fact]
    public void FileThatCameWhileWintorWasClosed_IsAdded()
    {
        _inbox.Done(File("a.torrent"), "hash");
        var restarted = new FolderInbox(_handled);
        restarted.Update([File("a.torrent"), File("b.torrent")], _now);
        Assert.Equal("b.torrent", Assert.Single(restarted.Ready(_now + FolderInbox.Settle)).Name);
    }

    [Fact]
    public void CopyOrRenamedFile_IsKnownByItsContent()
    {
        _inbox.Done(File("a.torrent"), "hash");
        Assert.True(_inbox.IsKnown("hash"));
        Assert.False(_inbox.IsKnown("other"));
        _inbox.Done(File("unreadable.torrent"), "");
        Assert.False(_inbox.IsKnown(""));
    }

    [Fact]
    public void FileTakenAwayAndPutBack_IsAddedAgain()
    {
        _inbox.Done(File("a.torrent"), "hash");
        Assert.False(_inbox.Update([File("a.torrent")], _now));
        Assert.True(_inbox.Update([], _now));
        Assert.False(_inbox.IsKnown("hash"));
        Look(0, File("a.torrent"));
        Assert.Equal(["a.torrent"], Look(2, File("a.torrent")));
    }

    [Fact]
    public void ReplacedFile_IsLookedAtAgain()
    {
        _inbox.Done(File("a.torrent"), "hash");
        Look(0, File("a.torrent", 100, minute: 5));
        Assert.Equal(["a.torrent"], Look(2, File("a.torrent", 100, minute: 5)));
        _inbox.Done(File("a.torrent", 100, minute: 5), "new");
        Assert.Equal("new", Assert.Single(_handled).Hash);
    }

    [Fact]
    public void BadFile_IsTriedForAWhile_ThenGivenUpUntilItChanges()
    {
        FolderFile file = File("a.torrent");
        Look(0, file);
        Look(2, file);
        Assert.False(_inbox.NotATorrent(file, "half", _now));
        Assert.Equal(["a.torrent"], Look(2, file));
        Look(FolderInbox.Doubt.TotalSeconds, file);
        Assert.True(_inbox.NotATorrent(file, "half", _now));
        Assert.Equal(["a.torrent"], _inbox.BadFiles);
        Assert.False(_inbox.IsKnown("half"));
        Assert.Empty(Look(60, file));

        // The rest of the download arrived.
        Look(0, File("a.torrent", 500));
        Assert.Equal(["a.torrent"], Look(2, File("a.torrent", 500)));
        _inbox.Done(File("a.torrent", 500), "whole");
        Assert.Empty(_inbox.BadFiles);
    }

    [Fact]
    public void TorrentThatCannotBeAdded_IsReportedOnce_AndTriedAgain()
    {
        FolderFile file = File("a.torrent");
        Look(0, file);
        Look(2, file);
        Assert.True(_inbox.CouldNotAdd(file, _now));
        Assert.Empty(Look(5, file));
        Assert.Equal(["a.torrent"], Look(FolderInbox.Retry.TotalSeconds, file));
        Assert.False(_inbox.CouldNotAdd(file, _now));
    }

    [Fact]
    public void AHundredFiles_ComeOldestFirst()
    {
        FolderFile[] files = [.. Enumerable.Range(0, 100).Select(i => File($"{i}.torrent", 100, minute: 100 - i))];
        Look(0, files);
        string[] ready = Look(2, files);
        Assert.Equal(100, ready.Length);
        Assert.Equal("99.torrent", ready[0]);
        Assert.Equal("0.torrent", ready[^1]);
        foreach (FolderFile file in files)
        {
            _inbox.Done(file, file.Name);
        }

        Assert.Empty(Look(2, files));
    }
}
