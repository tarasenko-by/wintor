using System.Diagnostics;
using Wintor.Core.Feeds;

namespace Wintor.Core.Tests.Feeds;

public class FeedRuleTests
{
    private static FeedItem Item(string title, long? size = null) =>
        new() { Title = title, Keys = ["k"], Size = size, MagnetLink = "magnet:?xt=urn:btih:" };

    private static FeedMatch Match(string title, string contains = "", string excludes = "", bool regex = false) =>
        new FeedRuleMatcher(new FeedRule { Contains = contains, Excludes = excludes, UseRegex = regex }).Match(Item(title));

    [Theory]
    [InlineData("ubuntu 24", true)]
    [InlineData("AMD64 Ubuntu", true)]
    [InlineData("24.04", true)]
    [InlineData("desk", false)]
    [InlineData("desk*", true)]
    [InlineData("\"ubuntu 24\"", true)]
    [InlineData("\"ubuntu desktop\"", false)]
    [InlineData("\"24 04 desk*\"", true)]
    [InlineData("fedora", false)]
    [InlineData("", true)]
    [InlineData(" - ", true)]
    public void Contains_NeedsEveryWord(string words, bool expected) =>
        Assert.Equal(expected ? FeedMatch.Matches : FeedMatch.MissingWord, Match("Ubuntu-24.04-desktop-amd64.iso", words));

    [Fact]
    public void Words_IgnoreCaseAndAccents()
    {
        Assert.Equal(FeedMatch.Matches, Match("Élan_Vital", "elan"));
        Assert.Equal(FeedMatch.Matches, Match("ВСЁ О КИНО", "все кино"));
    }

    [Fact]
    public void Excludes_IsForWholeWords()
    {
        Assert.Equal(FeedMatch.HasExcludedWord, Match("Sintel 2160p CAM", "sintel", "720p cam"));
        Assert.Equal(FeedMatch.Matches, Match("Sintel camera tests", "sintel", "cam ts"));
    }

    [Fact]
    public void Size_HasLimits_AndUnknownDoesNotPass()
    {
        var rule = new FeedRule { MinSize = 100, MaxSize = 200 };
        FeedMatch Check(long? size) => new FeedRuleMatcher(rule).Match(Item("a", size));
        Assert.Equal(FeedMatch.TooSmall, Check(99));
        Assert.Equal(FeedMatch.Matches, Check(100));
        Assert.Equal(FeedMatch.Matches, Check(200));
        Assert.Equal(FeedMatch.TooLarge, Check(201));
        Assert.Equal(FeedMatch.SizeUnknown, Check(null));
        Assert.Equal(FeedMatch.Matches, new FeedRuleMatcher(new FeedRule()).Match(Item("a")));
    }

    [Fact]
    public void Regex_Works()
    {
        Assert.Equal(FeedMatch.Matches, Match("Pioneer One S01E02", @"^pioneer.*s\d+e\d+", regex: true));
        Assert.Equal(FeedMatch.HasExcludedWord, Match("Pioneer One 720p", "pioneer", "720|480", regex: true));
        Assert.Equal(FeedMatch.InvalidPattern, Match("a", "(", regex: true));
        Assert.False(FeedRuleMatcher.IsValidPattern("("));
        Assert.True(FeedRuleMatcher.IsValidPattern("(a)"));
    }

    [Fact]
    public void Regex_ThatTakesForever_IsStoppedOnceForAllItems()
    {
        var matcher = new FeedRuleMatcher(new FeedRule { Contains = "^(a+)+$", UseRegex = true });
        FeedItem item = Item(new string('a', 60) + "!");
        var watch = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            Assert.Equal(FeedMatch.PatternTooSlow, matcher.Match(item));
        }

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Item_WithNothingToDownload() =>
        Assert.Equal(FeedMatch.NothingToDownload, new FeedRuleMatcher(new FeedRule()).Match(new FeedItem { Title = "News", Keys = ["k"] }));
}

public class EpisodeInfoTests
{
    [Theory]
    [InlineData("Pioneer.One.S01E02.720p.x264", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Pioneer One s1e2", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Pioneer_One_S01_E02_720p", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Pioneer One 1x02 1920x1080", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Пионер 1х02", "пионер", 1, 2, 2, 0)] // the Cyrillic letter
    [InlineData("[Group] Pioneer One - S01E02", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Pioneer One S01E01-E03", "pioneer one", 1, 1, 3, 0)]
    [InlineData("Pioneer One S01E01E02E03", "pioneer one", 1, 1, 3, 0)]
    [InlineData("Pioneer One S01E01-03", "pioneer one", 1, 1, 3, 0)]
    [InlineData("Pioneer One S01E02-1080p", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Pioneer One S01E02-720", "pioneer one", 1, 2, 2, 0)]
    [InlineData("Pioneer One S2010E05", "pioneer one", 2010, 5, 5, 0)]
    [InlineData("Pioneer One S01E02 PROPER 720p", "pioneer one", 1, 2, 2, 1)]
    [InlineData("Pioneer.One.S01E02.REPACK2", "pioneer one", 1, 2, 2, 2)]
    [InlineData("Pioneer One S01E02 REAL PROPER", "pioneer one", 1, 2, 2, 2)]
    [InlineData("Pioneer One S01E02v2", "pioneer one", 1, 2, 2, 1)]
    [InlineData("The Proper Way S01E02", "the proper way", 1, 2, 2, 0)]
    public void Parse(string title, string show, int season, int first, int last, int revision) =>
        Assert.Equal(new EpisodeInfo(show, season, first, last, revision), EpisodeInfo.Parse(title));

    [Theory]
    [InlineData("Sintel 1920x1080")]
    [InlineData("Sintel 16x9")]
    [InlineData("Sintel x264 2010")]
    [InlineData("Pioneer One S01 Complete")]
    [InlineData("SOS01E02x")]
    [InlineData("")]
    public void Parse_NotAnEpisode(string title) => Assert.Null(EpisodeInfo.Parse(title));

    [Theory]
    [InlineData("Ubuntu-24.04-desktop-amd64.iso", "ubuntu")]
    [InlineData("Big Buck Bunny 1080p", "big buck bunny")]
    [InlineData("Pioneer.One.S01E02.720p", "pioneer one")]
    [InlineData("2026 yearbook", "2026")]
    [InlineData("", "")]
    public void Suggestion_IsTheNameWithoutTheVersion(string title, string expected)
    {
        Assert.Equal(expected, FeedRuleSuggestion.GetWords(title));
        Assert.Equal(FeedMatch.Matches, new FeedRuleMatcher(new FeedRule { Contains = expected })
            .Match(new FeedItem { Title = title, Keys = ["1"], MagnetLink = "magnet:?" }));
    }
}
