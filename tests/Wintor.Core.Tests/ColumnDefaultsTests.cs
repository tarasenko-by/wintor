namespace Wintor.Core.Tests;

public class ColumnDefaultsTests
{
    [Fact]
    public void A_new_install_shows_time_left_but_not_upload_speed()
    {
        Assert.DoesNotContain(ColumnDefaults.TimeLeft, ColumnDefaults.Hidden);
        Assert.Contains(ColumnDefaults.Up, ColumnDefaults.Hidden);
    }

    [Fact]
    public void An_update_turns_time_left_on_and_changes_nothing_else()
    {
        List<string> hidden = ["TimeLeft", "Seeds", "Peers"];

        int revision = ColumnDefaults.Upgrade(hidden, appliedRevision: 0);

        // Upload speed was on, so it stays on even though new installs start without it.
        Assert.Equal(["Seeds", "Peers"], hidden);
        Assert.Equal(ColumnDefaults.Revision, revision);
    }

    [Fact]
    public void Time_left_hidden_after_the_update_stays_hidden()
    {
        List<string> hidden = ["TimeLeft"];

        int revision = ColumnDefaults.Upgrade(hidden, ColumnDefaults.Revision);

        Assert.Equal(["TimeLeft"], hidden);
        Assert.Equal(ColumnDefaults.Revision, revision);
    }

    [Fact]
    public void A_file_from_a_newer_version_keeps_its_revision() =>
        Assert.Equal(ColumnDefaults.Revision + 1, ColumnDefaults.Upgrade([], ColumnDefaults.Revision + 1));
}
