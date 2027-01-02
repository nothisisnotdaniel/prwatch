using System.Security.Cryptography;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>What the worker reads and keeps for a page server on another machine: the address form, the default name, and
/// its address and key files (<see cref="RemoteFiles"/>), each in a data folder of its own.</summary>
public sealed class RemoteFilesTests : IDisposable
{
    private readonly string folder = RemoteSamples.NewFolder();

    private readonly RemoteFiles files;

    public RemoteFilesTests()
    {
        files = new RemoteFiles(folder);
    }

    public static TheoryData<string> BadEntries => [.. RemoteSamples.BadEntries];

    public void Dispose()
    {
        RemoteSamples.Delete(folder);
    }

    /// <summary>AC-7.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("https://page.tailnet.ts.net", "page.tailnet.ts.net:443", "https://page.tailnet.ts.net")]
    [InlineData("https://Page.Tailnet.ts.net:443", "page.tailnet.ts.net:443", "https://page.tailnet.ts.net")]
    [InlineData("https://page.tailnet.ts.net:8443", "page.tailnet.ts.net:8443", "https://page.tailnet.ts.net:8443")]
    public void AnAddress_IsAHostAndItsPort(string text, string signed, string stored)
    {
        PageAddress address = PageAddress.Read(text)!;

        Assert.Equal((signed, stored), (address.Signed, address.Text));
        Assert.Equal("wss://" + signed + "/worker", "wss://" + address.Socket.Host + ":" + address.Socket.Port
            + address.Socket.PathAndQuery);
        Assert.Equal(address, PageAddress.Read(address.Text));
    }

    /// <summary>AC-7.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("page.tailnet.ts.net")]
    [InlineData("http://page.tailnet.ts.net")]
    [InlineData("wss://page.tailnet.ts.net")]
    [InlineData("HTTPS://page.tailnet.ts.net")]
    [InlineData("https://")]
    [InlineData("https://page.tailnet.ts.net/")]
    [InlineData("https://page.tailnet.ts.net/worker")]
    [InlineData("https://page.tailnet.ts.net?a=b")]
    [InlineData("https://page.tailnet.ts.net#a")]
    [InlineData("https://me@page.tailnet.ts.net")]
    [InlineData("https://me:secret@page.tailnet.ts.net")]
    [InlineData("https://page.tailnet.ts.net:")]
    [InlineData("https://page.tailnet.ts.net:0")]
    [InlineData("https://page.tailnet.ts.net:65536")]
    [InlineData("https://page.tailnet.ts.net:08443")]
    [InlineData("https://page..ts.net")]
    [InlineData("https://page.tailnet.ts.net\n")]
    [InlineData(" https://page.tailnet.ts.net")]
    [InlineData("https://pagé.ts.net")]
    [InlineData("https://[::1]")]
    public void AnythingElse_IsNoAddress(string? text)
    {
        Assert.Null(PageAddress.Read(text));
    }

    /// <summary>The default name of <c>connect</c>.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("studio", "studio")]
    [InlineData("Daniël's Mac.local", "Danils Mac.local")]
    [InlineData("<b>\n\u202e", "b")]
    [InlineData("日本", "worker")]
    [InlineData("", "worker")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaXYZ", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void TheDefaultName_KeepsTheAllowedCharacters(string machine, string name)
    {
        Assert.Equal(name, RemoteForms.DefaultName(machine));
        Assert.True(RemoteForms.IsName(name));
    }

    /// <summary>AC-7: truly no entry means this machine's page server, whatever the folder is.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("good")]
    [InlineData("missing")]
    [InlineData("group-readable data folder")]
    [InlineData("linked data folder")]
    public void WithoutAnAddressEntry_TheWorkerUsesLoopback(string how)
    {
        if (how == "missing")
        {
            Directory.Delete(folder);
        }
        else if (how != "good")
        {
            RemoteSamples.Spoil(folder, RemoteFiles.AddressFileName, how);
        }

        Assert.Same(PageTarget.Loopback, files.ReadTarget());
    }

    [NotWindowsFact(SkipReasons.Remote)]
    public void ASavedAddress_IsRead_AndRemoved()
    {
        PageAddress address = PageAddress.Read("https://page.tailnet.ts.net:8443")!;
        Assert.True(files.SaveTarget(address, "studio"));

        Assert.Equal(PageTarget.To(address, "studio"), files.ReadTarget());
        Assert.Equal(PrivateMode, RemoteSamples.Mode(Path.Combine(folder, RemoteFiles.AddressFileName)));
        Assert.True(files.RemoveTarget());
        Assert.Same(PageTarget.Loopback, files.ReadTarget());
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    /// <summary>Job 1113: the address for Face ID doesn't change where the worker connects to.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void TheAddressForFaceId_IsNoTarget()
    {
        Assert.True(new DeviceFiles(folder, TimeProvider.System).SaveAddress(
            PageAddress.Read("https://page.tailnet.ts.net:8443")!));

        Assert.Same(PageTarget.Loopback, files.ReadTarget());
    }

    /// <summary>AC-7: never a fall back to loopback.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [MemberData(nameof(BadEntries))]
    public void AnAddressThatCantBeRead_MeansNoConnection(string how)
    {
        Assert.True(files.SaveTarget(PageAddress.Read("https://page.tailnet.ts.net")!, "studio"));

        RemoteSamples.Spoil(folder, RemoteFiles.AddressFileName, how);

        Assert.Equal(PageTarget.Unusable, files.ReadTarget());
        Assert.NotEqual(PageTarget.Loopback, files.ReadTarget());
    }

    /// <summary>AC-7.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"address\":\"http://page.tailnet.ts.net\",\"name\":\"studio\"}")]
    [InlineData("{\"address\":\"https://page.tailnet.ts.net\",\"name\":\"<b>\"}")]
    [InlineData("{\"address\":\"https://page.tailnet.ts.net\",\"name\":\"studio\",\"more\":1}")]
    public void AnInvalidAddressFile_MeansNoConnection(string text)
    {
        Assert.True(files.SaveTarget(PageAddress.Read("https://page.tailnet.ts.net")!, "studio"));
        File.WriteAllText(Path.Combine(folder, RemoteFiles.AddressFileName), text);

        Assert.Equal(PageTarget.Unusable, files.ReadTarget());
    }

    /// <summary>AC-8.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void TheKey_IsMadeOnce_ForTheUserAlone()
    {
        Assert.Null(files.ReadKey());
        Assert.Empty(Directory.GetFileSystemEntries(folder));

        using ECDsa made = files.ReadOrMakeKey()!;
        using ECDsa again = files.ReadOrMakeKey()!;
        using ECDsa read = files.ReadKey()!;

        Assert.Equal(PrivateMode, RemoteSamples.Mode(Path.Combine(folder, RemoteFiles.KeyFileName)));
        Assert.Equal(RemoteKeys.PublicText(made), RemoteKeys.PublicText(again));
        Assert.Equal(RemoteKeys.PublicText(made), RemoteKeys.PublicText(read));
        Assert.Single(Directory.GetFileSystemEntries(folder));
    }

    /// <summary>AC-8: refused, and never replaced by a new one.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [MemberData(nameof(BadEntries))]
    public void AKeyThatCantBeUsed_IsRefused(string how)
    {
        files.ReadOrMakeKey()!.Dispose();

        RemoteSamples.Spoil(folder, RemoteFiles.KeyFileName, how);

        Assert.Null(files.ReadKey());
        Assert.Null(files.ReadOrMakeKey());
    }

    /// <summary>AC-8: a public key alone, or one on another curve.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void AFileWithoutAPrivateKeyOnP256_IsRefused()
    {
        using ECDsa other = ECDsa.Create(ECCurve.NamedCurves.nistP384);
        using ECDsa right = files.ReadOrMakeKey()!;
        foreach (string text in new[] { right.ExportSubjectPublicKeyInfoPem(), other.ExportPkcs8PrivateKeyPem() })
        {
            File.WriteAllText(Path.Combine(folder, RemoteFiles.KeyFileName), text);
            Assert.Null(files.ReadOrMakeKey());
        }
    }

    /// <summary>AC-8.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void AMissingDataFolder_IsMadeForTheUserAlone()
    {
        string missing = Path.Combine(folder, "new", "PRWatch");

        Assert.True(new RemoteFiles(missing).MakeOrCheckFolder());

        Assert.Equal(RemoteSamples.Mode(folder), RemoteSamples.Mode(missing));
        RemoteSamples.SetMode(missing, 493);
        Assert.False(new RemoteFiles(missing).MakeOrCheckFolder());
    }

    private static int PrivateMode => OperatingSystem.IsWindows() ? 0 : 384;
}
