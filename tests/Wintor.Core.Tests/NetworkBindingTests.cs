using System.Net;
using System.Net.NetworkInformation;
using Wintor.Core;

namespace Wintor.Core.Tests;

public class NetworkBindingTests
{
    private const string Id = "{11111111-1111-1111-1111-111111111111}";

    private static readonly NetworkBinding Vpn = new(Id, "VPN", NetworkInterfaceType.Ppp);

    private static NetworkAdapter Adapter(string id, string name, NetworkInterfaceType type = NetworkInterfaceType.Ppp) =>
        new(id, name, "", type, true, [IPAddress.Loopback]);

    [Fact]
    public void Id_WinsOverTheName()
    {
        NetworkAdapter renamed = Adapter(Id.ToUpperInvariant(), "New name");

        Assert.Same(renamed, Vpn.Find([Adapter("{2}", "VPN"), renamed]));
    }

    [Fact]
    public void NewId_IsFoundByNameAndType()
    {
        NetworkAdapter recreated = Adapter("{2}", "VPN");

        Assert.Same(recreated, Vpn.Find([Adapter("{3}", "Ethernet"), Adapter("{4}", "VPN", NetworkInterfaceType.Ethernet), recreated]));
    }

    [Fact]
    public void TwoOfTheSameName_AreNotGuessed() =>
        Assert.Null(Vpn.Find([Adapter("{2}", "VPN"), Adapter("{3}", "VPN")]));

    [Fact]
    public void MissingAdapter_IsNotReplacedByAnother() =>
        Assert.Null(Vpn.Find([Adapter("{3}", "Ethernet", NetworkInterfaceType.Ethernet)]));
}
