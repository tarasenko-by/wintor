using Wintor.Core;

namespace Wintor.Core.Tests;

public class ReviewPromptTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset LongAgo = Now - TimeSpan.FromDays(30);

    [Fact]
    public void AsksAfterEnoughTorrentsAndDays_InTheForeground()
    {
        Assert.True(ReviewPrompt.ShouldAsk(false, ReviewPrompt.CompletionsNeeded, LongAgo, Now, windowInForeground: true));
        Assert.True(ReviewPrompt.ShouldAsk(false, 10, LongAgo, Now, windowInForeground: true));
    }

    [Fact]
    public void NeverAsksTwice()
    {
        Assert.False(ReviewPrompt.ShouldAsk(true, 10, LongAgo, Now, windowInForeground: true));
    }

    [Fact]
    public void DoesNotAsk_FromTheTrayOrBackground()
    {
        Assert.False(ReviewPrompt.ShouldAsk(false, 10, LongAgo, Now, windowInForeground: false));
    }

    [Fact]
    public void DoesNotAsk_BeforeEnoughTorrentsFinished()
    {
        Assert.False(ReviewPrompt.ShouldAsk(false, ReviewPrompt.CompletionsNeeded - 1, LongAgo, Now, windowInForeground: true));
        Assert.False(ReviewPrompt.ShouldAsk(false, 0, LongAgo, Now, windowInForeground: true));
    }

    [Fact]
    public void DoesNotAsk_InTheFirstDays()
    {
        DateTimeOffset almost = Now - ReviewPrompt.MinimumUse + TimeSpan.FromMinutes(1);
        Assert.False(ReviewPrompt.ShouldAsk(false, 10, almost, Now, windowInForeground: true));
        Assert.True(ReviewPrompt.ShouldAsk(false, 10, Now - ReviewPrompt.MinimumUse, Now, windowInForeground: true));
    }

    [Fact]
    public void DoesNotAsk_WithoutAFirstLaunchDate()
    {
        Assert.False(ReviewPrompt.ShouldAsk(false, 10, null, Now, windowInForeground: true));
    }

    [Fact]
    public void DoesNotAsk_WhenTheClockWentBack()
    {
        Assert.False(ReviewPrompt.ShouldAsk(false, 10, Now + TimeSpan.FromDays(10), Now, windowInForeground: true));
    }
}
