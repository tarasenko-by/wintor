using System.Runtime.CompilerServices;

// The network layer stays internal, because its types are MonoTorrent's; the tests drive it directly on a ClientEngine.
[assembly: InternalsVisibleTo("Wintor.Engine.MonoTorrent.Tests")]
