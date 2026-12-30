namespace Wintor.Core;

/// <summary>Which columns the torrent table shows until the user picks their own, by column key.</summary>
public static class ColumnDefaults
{
    public const string Up = "Up";
    public const string TimeLeft = "TimeLeft";
    public const string Seeds = "Seeds";
    public const string Peers = "Peers";

    /// <summary>
    /// Goes up when an update turns a column on for everyone. Settings remember the last one applied, so each such
    /// change happens once and a column the user hides afterwards stays hidden.
    /// </summary>
    public const int Revision = 1;

    /// <summary>
    /// Off on a new install and after "Reset columns". Upload speed is off because with it the name, the one column
    /// people read, no longer fits a typical torrent in a window of the default size.
    /// </summary>
    public static IReadOnlyList<string> Hidden { get; } = [Up, Seeds, Peers];

    /// <summary>
    /// Brings the columns hidden in an older settings file up to date. Only ever shows columns: what an existing user
    /// sees now stays. Returns the revision to save.
    /// </summary>
    public static int Upgrade(ICollection<string> hidden, int appliedRevision)
    {
        if (appliedRevision < 1)
        {
            hidden.Remove(TimeLeft);
        }

        return Math.Max(appliedRevision, Revision);
    }
}
