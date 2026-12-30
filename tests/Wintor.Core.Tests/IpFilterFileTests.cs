using System.Diagnostics;
using System.Net;
using System.Text;

namespace Wintor.Core.Tests;

public sealed class IpFilterFileTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "wintor-tests", Guid.NewGuid().ToString("N"));
    private readonly IpFilterFile _file;

    public IpFilterFileTests()
    {
        Directory.CreateDirectory(_folder);
        _file = new IpFilterFile(Path.Combine(_folder, "data"));
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void Import_KeepsACopyThatOutlivesTheOriginal()
    {
        string list = Write("1.2.3.0/24\nnonsense\n5.6.7.8");

        IpFilterResult imported = _file.Import(list);
        File.Delete(list);
        IpFilterResult loaded = _file.Load();

        Assert.Equal((2, 1), (imported.Loaded, imported.Skipped));
        Assert.Equal((2, 1), (loaded.Loaded, loaded.Skipped));
        Assert.True(loaded.Filter.IsBlocked(IPAddress.Parse("1.2.3.4")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("# only a comment")]
    [InlineData("<html><body>Not found</body></html>")]
    public void Import_OfAFileWithoutAddresses_FailsAndKeepsTheOldCopy(string text)
    {
        _file.Import(Write("1.2.3.4"));

        Assert.Throws<InvalidDataException>(() => _file.Import(Write(text)));

        Assert.True(_file.Load().Filter.IsBlocked(IPAddress.Parse("1.2.3.4")));
        Assert.Single(Directory.GetFiles(Path.Combine(_folder, "data")));
    }

    [Fact]
    public void Import_OfAFileThatIsGone_FailsAndKeepsTheOldCopy()
    {
        _file.Import(Write("1.2.3.4"));

        Assert.ThrowsAny<IOException>(() => _file.Import(Path.Combine(_folder, "gone.dat")));

        Assert.Equal(1, _file.Load().Loaded);
    }

    [Fact]
    public void Load_WithoutACopy_Fails() => Assert.ThrowsAny<IOException>(() => _file.Load());

    [Fact]
    public void LargeList_LoadsInSeconds()
    {
        var text = new StringBuilder();
        for (int i = 0; i < 500_000; i++)
        {
            text.Append($"{1 + (i >> 16)}.{(i >> 8) & 255}.{i & 255}.0 - {1 + (i >> 16)}.{(i >> 8) & 255}.{i & 255}.99 , 000 , Some organization\n");
        }

        string list = Write(text.ToString());
        var time = Stopwatch.StartNew();
        IpFilterResult result = _file.Import(list);

        Assert.Equal(500_000, result.Loaded);
        Assert.True(time.Elapsed < TimeSpan.FromSeconds(10), $"Took {time.Elapsed}.");
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("255.255.255.255")]
    [InlineData("::")]
    [InlineData("::ffff:1.2.3.4")]
    [InlineData("ffff:ffff:ffff:ffff:ffff:ffff:ffff:ffff")]
    public void Everything_BlocksEveryAddress(string address) => Assert.True(IpFilter.Everything.IsBlocked(IPAddress.Parse(address)));

    private string Write(string text)
    {
        string path = Path.Combine(_folder, "list.dat");
        File.WriteAllText(path, text);
        return path;
    }
}
