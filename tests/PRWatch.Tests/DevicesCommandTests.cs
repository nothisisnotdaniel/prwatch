using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The command <c>devices</c> (<see cref="DevicesCommand"/>, job 1113) with given input and output on a data folder
/// of its own. The clock is a fake.</summary>
public sealed class DevicesCommandTests : IDisposable
{
    private readonly string folder = RemoteSamples.NewFolder();

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly DeviceFiles files;

    private StringWriter output = new();

    public DevicesCommandTests()
    {
        files = new DeviceFiles(folder, clock);
    }

    private string ListFile => Path.Combine(folder, DeviceFiles.ListFileName);

    private string Shown => output.ToString();

    public void Dispose()
    {
        RemoteSamples.Delete(folder);
    }

    // --- the list (AC-3, AC-8, AC-10) ----------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void List_ShowsNamesDatesAndAddresses()
    {
        Assert.Equal(0, Run(""));
        Assert.Equal(DevicesCommand.EmptyText + "\n", Shown);
        Save(Sample("iPhone").Device(clock.GetUtcNow()),
            Sample("iPad").Device(clock.GetUtcNow(), "https://old.example.ts.net"));

        Assert.Equal(0, Run(""));

        Assert.Equal(
            "iPhone, registered 2026-11-26 10:00 UTC for https://mac.example.ts.net:8443\n"
            + "iPad, registered 2026-11-26 10:00 UTC for https://old.example.ts.net\n"
            + DevicesCommand.AddressText + "\n", Shown);
    }

    /// <summary>Only a usable <c>page-address.json</c> says what the address is now.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("none", false)]
    [InlineData("unusable", false)]
    [InlineData("same", false)]
    [InlineData("other", true)]
    public void List_SaysRegisterAgain_OnlyForAKnownOtherAddress(string target, bool again)
    {
        Save(Sample("iPhone").Device(clock.GetUtcNow()));
        if (target != "none")
        {
            Assert.True(new RemoteFiles(folder).SaveTarget(
                PageAddress.Read(target == "other" ? "https://new.example.ts.net" : PasskeySample.Address)!, "studio"));
        }

        if (target == "unusable")
        {
            File.WriteAllText(Path.Combine(folder, "page-address.json"), "{");
        }

        Assert.Equal(0, Run(""));

        Assert.Equal(again, Shown.Contains(DevicesCommand.AgainText, StringComparison.Ordinal));
        Assert.Contains(DevicesCommand.AddressText, Shown, StringComparison.Ordinal);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void Remove_TakesOnlyTheNamedDevice_AndTheLastLeavesAnEmptyList()
    {
        Save(Sample("iPhone").Device(clock.GetUtcNow()), Sample("iPad").Device(clock.GetUtcNow()));
        byte[] before = File.ReadAllBytes(ListFile);

        Assert.Equal(1, Run("", "remove", "Mac"));
        Assert.Equal(DevicesCommand.UnknownText + "\n", Shown);
        Assert.Equal(before, File.ReadAllBytes(ListFile));
        Assert.Equal(0, Run("", "remove", "iphone"));
        Assert.Equal("iPad", Assert.Single(files.ReadList()!).Name);
        Assert.Equal(0, Run("", "remove", "iPad"));
        Assert.True(File.Exists(ListFile));
        Assert.Empty(files.ReadList()!);
    }

    // --- the question (AC-7) -------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("y", true)]
    [InlineData("Y", true)]
    [InlineData("yes", true)]
    [InlineData("", false)]
    [InlineData("n", false)]
    [InlineData("YES", false)]
    [InlineData("yep", false)]
    [InlineData(null, false)]
    public void Confirm_ShowsTheDevice_AndStoresItOnlyOnYes(string? answer, bool stored)
    {
        DeviceRequest request = Sample("iPhone").Request(clock.GetUtcNow());
        Assert.True(files.SaveRequest(request));

        Assert.Equal(stored ? 0 : 1, Run(answer, "confirm"));

        string code = request.Code();
        Assert.Contains("Device:  iPhone\nAddress: https://mac.example.ts.net:8443\nCode:    " + code[..4] + " " + code[4..]
            + "\n", Shown, StringComparison.Ordinal);
        Assert.Contains("[y/N]", Shown, StringComparison.Ordinal);
        Assert.Equal(stored ? 1 : 0, files.ReadList()!.Count);
        Assert.Null(files.ReadRequest());
    }

    /// <summary>A yes counts only for the device that was shown, and a no removes only that one.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("y", true)]
    [InlineData("n", true)]
    [InlineData("y", false)]
    public void ARequestReplacedOrGoneMeanwhile_IsNotStored(string answer, bool replaced)
    {
        DeviceRequest other = Sample("iPad").Request(clock.GetUtcNow());
        Assert.True(files.SaveRequest(Sample("iPhone").Request(clock.GetUtcNow())));

        int exit = Run(new ScriptedInput(answer, () =>
        {
            Assert.EndsWith(DevicesCommand.AskText, Shown, StringComparison.Ordinal);
            Assert.True(replaced ? files.SaveRequest(other) : files.RemoveRequest());
        }), "confirm");

        Assert.Equal(1, exit);
        Assert.Contains(answer == "y" ? DevicesCommand.GoneText : DevicesCommand.DeclinedText, Shown,
            StringComparison.Ordinal);
        Assert.False(File.Exists(ListFile));
        Assert.Equal(replaced ? other : null, files.ReadRequest());
    }

    /// <summary>A list that goes bad while the command asks: the device isn't saved, and the request is used up.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void AfterAFailedSave_TheRequestIsGone()
    {
        Assert.True(files.SaveRequest(Sample("iPhone").Request(clock.GetUtcNow())));

        Assert.Equal(1, Run(new ScriptedInput("y", () => Directory.CreateDirectory(ListFile)), "confirm"));

        Assert.Contains(DevicesCommand.UnreadableText, Shown, StringComparison.Ordinal);
        Assert.Null(files.ReadRequest());
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("name")]
    [InlineData("passkey")]
    [InlineData("full")]
    public void Confirm_ChecksTheListAgain(string why)
    {
        PasskeySample waiting = Sample("iPhone");
        Device[] listed = why switch
        {
            "name" => [Sample("IPHONE").Device(clock.GetUtcNow())],
            "passkey" => [waiting.Device(clock.GetUtcNow()) with { Name = "iPad" }],
            _ => [.. Enumerable.Range(1, 20).Select(number => Sample("device " + number).Device(clock.GetUtcNow()))],
        };
        string text = why switch
        {
            "name" => DevicesCommand.NameTakenText,
            "passkey" => DevicesCommand.AlreadyText,
            _ => DevicesCommand.TooManyText,
        };
        Assert.True(files.SaveRequest(waiting.Request(clock.GetUtcNow())));

        // Once listed while it asks, once before.
        Assert.Equal(1, Run(new ScriptedInput("y", () => Save(listed)), "confirm"));
        Assert.EndsWith(text + "\n", Shown, StringComparison.Ordinal);
        Assert.True(files.SaveRequest(waiting.Request(clock.GetUtcNow())));
        Assert.Equal(1, Run("y", "confirm"));
        Assert.Equal(text + "\n", Shown);
        Assert.Equal(listed, files.ReadList()!);
    }

    // --- unusable files (AC-9) -----------------------------------------------------------------------

    public static TheoryData<string> BadFiles => [.. RemoteSamples.BadEntries];

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [MemberData(nameof(BadFiles))]
    public void AnUnusableList_IsNeverChanged(string how)
    {
        Assert.True(files.SaveRequest(Sample("iPad").Request(clock.GetUtcNow())));
        Save(Sample("iPhone").Device(clock.GetUtcNow()));
        RemoteSamples.Spoil(folder, DeviceFiles.ListFileName, how);
        string[] before = Directory.GetFileSystemEntries(folder);

        foreach (string[] words in new string[][] { [], ["confirm"], ["remove", "iPhone"] })
        {
            Assert.Equal(1, Run("y", words));
            Assert.Equal(DevicesCommand.UnreadableText + "\n", Shown);
        }

        Assert.Equal(before.Order(), Directory.GetFileSystemEntries(folder).Order());
        Assert.Null(files.ReadList());
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("{\"devices\":[null]}")]
    [InlineData("{\"devices\":null}")]
    [InlineData("{\"devices\":[],\"more\":1}")]
    [InlineData("{}")]
    [InlineData("doubled name")]
    [InlineData("doubled passkey")]
    [InlineData("name")]
    [InlineData("address")]
    [InlineData("key")]
    public void AnInvalidList_IsUnreadable(string content)
    {
        Device device = Sample("iPhone").Device(clock.GetUtcNow());
        Device[]? devices = content switch
        {
            "doubled name" => [device, Sample("IPHONE").Device(clock.GetUtcNow())],
            "doubled passkey" => [device, device with { Name = "iPad" }],
            "name" => [device with { Name = "a\u001b[2J" }],
            "address" => [device with { Address = "http://mac.example.ts.net" }],
            "key" => [device with { PublicKey = "AAAA" }],
            _ => null,
        };
        if (devices is null)
        {
            File.WriteAllText(ListFile, content);
            RemoteSamples.SetMode(ListFile, 384);
        }
        else
        {
            Save(devices);
        }

        Assert.Equal(1, Run(""));

        Assert.Equal(DevicesCommand.UnreadableText + "\n", Shown);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("broken")]
    [InlineData("link")]
    [InlineData("wrong mode")]
    [InlineData("fifo")]
    public void AnUnusableRequest_IsNoRequest(string how)
    {
        Assert.True(files.SaveRequest(Sample("iPad").Request(clock.GetUtcNow())));
        RemoteSamples.Spoil(folder, DeviceFiles.RequestFileName, how);

        Assert.Equal(1, Run("y", "confirm"));

        Assert.Equal(DevicesCommand.NoRequestText + "\n", Shown);
        Assert.False(File.Exists(ListFile));
    }

    // --- the command line and Windows (AC-15) --------------------------------------------------------

    [Theory]
    [InlineData("confirm", "now")]
    [InlineData("remove")]
    [InlineData("remove", "a", "b")]
    [InlineData("add")]
    [InlineData("--yes")]
    [InlineData("confirm", "--TokenFile=")]
    [InlineData("confirm", "--TokenFile", "/a", "--TokenFile=/b")]
    [InlineData("--TokenFile")]
    public void AWrongCommandLine_ShowsTheUsage(params string[] words)
    {
        output = new StringWriter { NewLine = "\n" };

        Assert.Equal(2, new DevicesCommand(new ScriptedInput("y"), output, clock, HostSystem.Mac)
            .Run([DevicesCommand.Name, .. words]));

        Assert.Equal(DevicesCommand.Usage + "\n", Shown);
    }

    [Fact]
    public void OnWindows_NothingIsChanged()
    {
        foreach (string[] words in new string[][] { [], ["confirm"], ["remove", "iPhone"] })
        {
            output = new StringWriter { NewLine = "\n" };
            Assert.Equal(1, new DevicesCommand(new ScriptedInput("y"), output, clock, HostSystem.Windows).Run(Args(words)));
            Assert.Contains("Face ID doesn't work on Windows yet.", Shown, StringComparison.Ordinal);
        }

        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static PasskeySample Sample(string name)
    {
        return new PasskeySample(CodeSample.Challenge, name);
    }

    private void Save(params Device[] devices)
    {
        Assert.True(files.SaveList(devices));
    }

    private int Run(string? answer, params string[] words)
    {
        return Run(new ScriptedInput(answer), words);
    }

    private int Run(ScriptedInput input, params string[] words)
    {
        output = new StringWriter { NewLine = "\n" };
        return new DevicesCommand(input, output, clock, HostSystem.Mac).Run(Args(words));
    }

    private string[] Args(string[] words)
    {
        return [DevicesCommand.Name, .. words, "--TokenFile=" + Path.Combine(folder, DataPaths.TokenFileName)];
    }
}
