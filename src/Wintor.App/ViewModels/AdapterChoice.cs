using Wintor.Core;

namespace Wintor.App.ViewModels;

/// <summary>One line of the network adapter box.</summary>
/// <param name="Binding">What choosing it does; null for "any".</param>
/// <param name="Text">The adapter's name, and that it is not connected.</param>
/// <param name="Details">Also what kind of adapter it is: the names Windows gives often say nothing.</param>
/// <param name="IsChosen">It is the one in use.</param>
public sealed record AdapterChoice(NetworkBinding? Binding, string Text, string Details, bool IsChosen)
{
    /// <summary>What a screen reader and the box itself use.</summary>
    public override string ToString() => Text;
}
