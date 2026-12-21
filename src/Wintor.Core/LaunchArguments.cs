namespace Wintor.Core;

/// <summary>The command line of a plain launch ("wintor --quit").</summary>
public static class LaunchArguments
{
    public const string Quit = "--quit";

    /// <summary>"wintor --quit" in a terminal (scripts, tests): quit gracefully, saving the torrent state.</summary>
    public static bool IsQuit(string? arguments) =>
        arguments?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(Quit) == true;
}
