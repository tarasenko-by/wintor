using System.Net.NetworkInformation;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wintor.Core.Tests;

public sealed class SafeFileTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("wintor-tests").FullName;

    private string FilePath => Path.Combine(_folder, "settings.json");

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void DamagedFile_FallsBackToTheVersionBefore()
    {
        SafeFile.Write(FilePath, "[1]");
        SafeFile.Write(FilePath, "[2]");
        Assert.Equal([2], Read()!);

        File.WriteAllText(FilePath, "[2"); // cut off in the middle
        Assert.Equal([1], Read()!);

        File.Delete(FilePath);
        Assert.True(SafeFile.Exists(FilePath));
        Assert.Equal([1], Read()!);

        SafeFile.Write(FilePath, "[3]");
        Assert.Equal([3], Read()!);
    }

    [Fact]
    public void NothingReadable_IsNull()
    {
        Assert.False(SafeFile.Exists(FilePath));
        Assert.Null(Read());

        File.WriteAllText(FilePath, "");
        Assert.Null(Read());
    }

    [Theory]
    [InlineData((NetworkInterfaceType)53)] // what WireGuard has; .NET knows no name for it
    [InlineData(NetworkInterfaceType.Ppp)]
    public void NetworkBinding_SurvivesSettingsJson(NetworkInterfaceType type)
    {
        var options = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        var binding = new NetworkBinding("{22222222-2222-2222-2222-222222222222}", "VPN дома", type);

        Assert.Equal(binding, JsonSerializer.Deserialize<NetworkBinding>(JsonSerializer.Serialize(binding, options), options));
    }

    private int[]? Read() => SafeFile.Read(FilePath, t => JsonSerializer.Deserialize<int[]>(t));
}
