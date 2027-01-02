using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The command <c>devices</c> (<see cref="DevicesCommand"/>, job 1113) with given input and output on a data
/// folder of its own. The clock is a fake.</summary>
public sealed class DevicesCommandTests : IDisposable
{
    private const string Other = "https://new.example.ts.net";

    private readonly string folder = RemoteSamples.NewFolder();

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly DeviceFiles files;

    private StringWriter output = new();

    public DevicesCommandTests()
    {
        files = new DeviceFiles(folder, clock);
    }

    private string ListFile => Path.Combine(folder, DeviceFiles.ListFileName);

    private string MarkerFile => Path.Combine(folder, DeviceFiles.RequiredFileName);

    private string AddressFile => Path.Combine(folder, DeviceFiles.AddressFileName);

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
        Assert.Equal(DevicesCommand.EmptyText + "\n" + DevicesCommand.ListNoAddressText + "\n", Shown);
        Save(Sample("iPhone").Device(clock.GetUtcNow()),
            Sample("iPad").Device(clock.GetUtcNow(), "https://old.example.ts.net"));

        Assert.Equal(0, Run(""));

        Assert.Equal(
            "iPhone, registered 2026-11-26 10:00 UTC for https://mac.example.ts.net:8443\n"
            + "iPad, registered 2026-11-26 10:00 UTC for https://old.example.ts.net\n"
            + DevicesCommand.AddressText + "\n" + DevicesCommand.ListNoAddressText + "\n", Shown);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("none", "", false)]
    [InlineData("unusable", RemoteFiles.AddressFileName, false)]
    [InlineData("same", RemoteFiles.AddressFileName, false)]
    [InlineData("other", RemoteFiles.AddressFileName, true)]
    [InlineData("unusable", DeviceFiles.AddressFileName, false)]
    [InlineData("same", DeviceFiles.AddressFileName, false)]
    [InlineData("other", DeviceFiles.AddressFileName, true)]
    public void List_SaysRegisterAgain_OnlyForAKnownOtherAddress(string target, string file, bool again)
    {
        Save(Sample("iPhone").Device(clock.GetUtcNow()));
        PageAddress address = PageAddress.Read(target == "other" ? Other : PasskeySample.Address)!;
        if (file == RemoteFiles.AddressFileName)
        {
            Assert.True(new RemoteFiles(folder).SaveTarget(address, "studio"));
        }
        else if (file.Length > 0)
        {
            Assert.True(files.SaveAddress(address));
        }

        if (target == "unusable")
        {
            File.WriteAllText(Path.Combine(folder, file), "{");
        }

        Assert.Equal(0, Run(""));

        Assert.Equal(again, Shown.Contains(DevicesCommand.AgainText, StringComparison.Ordinal));
        Assert.Contains(DevicesCommand.AddressText, Shown, StringComparison.Ordinal);
        Assert.Equal(target is "none" or "unusable",
            Shown.Contains(DevicesCommand.ListNoAddressText, StringComparison.Ordinal));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void Remove_TakesOnlyTheNamedDevice_AndTheLastLeavesAnEmptyList()
    {
        Save(Sample("iPhone").Device(clock.GetUtcNow()), Sample("iPad").Device(clock.GetUtcNow()));
        files.KeepFaceId();
        byte[] before = File.ReadAllBytes(ListFile);

        Assert.Equal(1, Run("", "remove", "Mac"));
        Assert.Equal(DevicesCommand.UnknownText + "\n", Shown);
        Assert.Equal(before, File.ReadAllBytes(ListFile));
        Assert.Equal(0, Run("", "remove", "iphone"));
        Assert.Equal("iPad", Assert.Single(files.ReadList()!).Name);
        Assert.Equal(0, Run("", "remove", "iPad"));
        Assert.True(File.Exists(ListFile));
        Assert.Empty(files.ReadList()!);
        // Taps still need Face ID.
        Assert.True(File.Exists(MarkerFile));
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
        Assert.Equal(stored, File.Exists(MarkerFile));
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

    /// <summary>A list that goes bad while the command asks: the device isn't saved, and the request is used
    /// up.</summary>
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

    // --- the address (AC-17 to AC-20) ----------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void TheAddress_IsShown_Set_Changed_AndRemoved()
    {
        Assert.Equal(0, Run("", "address"));
        Assert.Equal(DevicesCommand.NoAddressText + "\n", Shown);
        Assert.Equal(0, Run("", "address", "none"));
        Assert.Equal(DevicesCommand.NoneSetText + "\n", Shown);
        Assert.Empty(Directory.GetFileSystemEntries(folder));

        Assert.Equal(0, Run("y", "address", "https://Mac.Example.ts.net:443"));
        Assert.Equal(Question("none", "https://mac.example.ts.net") + DevicesCommand.AddressSavedText + "\n", Shown);
        Assert.Equal(384, RemoteSamples.Mode(AddressFile));
        Assert.Equal(0, Run("", "address"));
        Assert.Equal("Address: https://mac.example.ts.net\n" + DevicesCommand.FromStoredText + "\n", Shown);

        Assert.Equal(0, Run("", "address", "https://mac.example.ts.net"));
        Assert.Equal(DevicesCommand.SameAddressText + "\n", Shown);

        Assert.Equal(0, Run("Y", "address", Other));
        Assert.Equal(Question("https://mac.example.ts.net", Other) + DevicesCommand.AddressSavedText + "\n", Shown);
        Assert.Equal(Other, files.ReadAddress().Address!.Text);

        Assert.Equal(0, Run("yes", "address", "none"));
        Assert.Equal(Question(Other, "none") + DevicesCommand.AddressRemovedText + "\n", Shown);
        Assert.False(File.Exists(AddressFile));
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("n", Other)]
    [InlineData("", Other)]
    [InlineData("YES", Other)]
    [InlineData(null, Other)]
    [InlineData("n", "none")]
    public void WithoutAYes_TheAddressAndTheRequestStay(string? answer, string wanted)
    {
        SetAddressAndRequest();
        byte[] before = File.ReadAllBytes(AddressFile);

        Assert.Equal(1, Run(answer, "address", wanted));

        Assert.EndsWith(DevicesCommand.AddressKeptText + "\n", Shown, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(AddressFile));
        Assert.NotNull(files.ReadRequest());
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("http://mac.example.ts.net")]
    [InlineData("mac.example.ts.net")]
    [InlineData("https://mac.example.ts.net/")]
    [InlineData("https://mac.example.ts.net/page")]
    [InlineData("https://mac.example.ts.net:0")]
    [InlineData("https://mac.example.com")]
    [InlineData("https://example.ts.net")]
    [InlineData("https://ts.net")]
    [InlineData("https://mac.examplets.net")]
    [InlineData("https://mac.example.ts.net.evil.example")]
    [InlineData("https://100.64.0.1")]
    [InlineData("https://127.0.0.1:18100")]
    [InlineData("https://localhost")]
    [InlineData("NONE")]
    [InlineData("")]
    public void AnotherForm_IsRefused(string address)
    {
        Assert.Equal(2, Run("y", "address", address));

        Assert.Equal(DevicesCommand.AddressFormText + "\n", Shown);
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(Other)]
    [InlineData("none")]
    public void AChangedAddress_EndsTheWaitingRequest(string wanted)
    {
        SetAddressAndRequest();
        Save(Sample("iPad").Device(clock.GetUtcNow()));
        byte[] list = File.ReadAllBytes(ListFile);

        Assert.Equal(0, Run("y", "address", wanted));

        Assert.False(File.Exists(Path.Combine(folder, DeviceFiles.RequestFileName)));
        Assert.Equal(list, File.ReadAllBytes(ListFile));
    }

    /// <summary>A folder in the place of the request can't be deleted, one in the place of the address not
    /// replaced.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void AFailedDeleteOrSave_LeavesTheAddress()
    {
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        string request = Path.Combine(folder, DeviceFiles.RequestFileName);
        Directory.CreateDirectory(request);
        foreach (string wanted in new[] { Other, "none" })
        {
            Assert.Equal(1, Run("y", "address", wanted));
            Assert.EndsWith(DevicesCommand.AddressNotSavedText + "\n", Shown, StringComparison.Ordinal);
            Assert.Equal(PasskeySample.Address, files.ReadAddress().Address!.Text);
        }

        Directory.Delete(request);
        File.Delete(AddressFile);
        Directory.CreateDirectory(AddressFile);
        Assert.Equal(1, Run("y", "address", Other));
        Assert.EndsWith(DevicesCommand.AddressNotSavedText + "\n", Shown, StringComparison.Ordinal);
        Assert.True(Directory.Exists(AddressFile));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WhileTheLockIsHeld_TheAddressStays()
    {
        SetAddressAndRequest();
        using SettingsLock held = files.Lock()!;
        Task<int> run = Task.Run(() => Run("y", "address", Other));
        await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the wait for the lock");
        clock.Advance(SettingsLock.Wait);

        Assert.Equal(1, await run.WaitAsync(WatcherRig.Bound));

        Assert.EndsWith(DevicesCommand.AddressBusyText + "\n", Shown, StringComparison.Ordinal);
        Assert.Equal(PasskeySample.Address, files.ReadAddress().Address!.Text);
        Assert.NotNull(files.ReadRequest());
    }

    /// <summary>Connected elsewhere: that address counts, setting is refused, and only the stored one can be
    /// removed.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(true)]
    [InlineData(false)]
    public void WhileConnectedElsewhere_NoAddressIsSet(bool usable)
    {
        string elsewhere = Path.Combine(folder, RemoteFiles.AddressFileName);
        Assert.True(new RemoteFiles(folder).SaveTarget(PageAddress.Read(Other)!, "studio"));
        if (!usable)
        {
            File.WriteAllText(elsewhere, "{");
        }

        byte[] before = File.ReadAllBytes(elsewhere);
        // The stored file can't be read either, which doesn't matter here.
        File.WriteAllText(AddressFile, "{");

        Assert.Equal(1, Run("y", "address", PasskeySample.Address));
        Assert.Equal((usable ? DevicesCommand.ElsewhereText
            : DevicesCommand.ElsewhereUnreadableText + " Nothing was changed.") + "\n", Shown);
        Assert.Equal("{", File.ReadAllText(AddressFile));
        Assert.Equal(usable ? 0 : 1, Run("", "address"));
        Assert.Equal(usable ? "Address: " + Other + "\n" + DevicesCommand.FromElsewhereText + "\n"
            : DevicesCommand.ElsewhereUnreadableText + "\n", Shown);

        Assert.Equal(0, Run("y", "address", "none"));
        Assert.Contains(DevicesCommand.NotInForceText, Shown, StringComparison.Ordinal);
        Assert.False(File.Exists(AddressFile));
        Assert.Equal(before, File.ReadAllBytes(elsewhere));
        Assert.Equal(0, Run("", "address", "none"));
        Assert.Equal(DevicesCommand.NoneStoredText + "\n", Shown);
    }

    /// <summary>AC-18: looked at again under the lock.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ConnectedElsewhereWhileItAsks_NoAddressIsSet()
    {
        Assert.Equal(1, Run(new ScriptedInput("y",
            () => Assert.True(new RemoteFiles(folder).SaveTarget(PageAddress.Read(Other)!, "studio"))),
            "address", PasskeySample.Address));

        Assert.EndsWith(DevicesCommand.ElsewhereText + "\n", Shown, StringComparison.Ordinal);
        Assert.False(File.Exists(AddressFile));
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [MemberData(nameof(BadFiles))]
    public void AnUnusableAddress_IsNone(string how)
    {
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        RemoteSamples.Spoil(folder, DeviceFiles.AddressFileName, how);

        Assert.Equal(1, Run("", "address"));

        Assert.Equal(DevicesCommand.AddressUnreadableText + "\n", Shown);
        Assert.Null(files.ReadAddress().Address);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("{\"address\":null}")]
    [InlineData("{\"address\":\"https://mac.example.com\"}")]
    [InlineData("{\"address\":\"https://mac.example.ts.net:443\"}")]
    [InlineData("{\"address\":\"https://mac.example.ts.net\",\"more\":1}")]
    [InlineData("{}")]
    public void AnInvalidAddress_IsNone(string content)
    {
        File.WriteAllText(AddressFile, content);
        RemoteSamples.SetMode(AddressFile, 384);

        Assert.Equal(1, Run("", "address"));

        Assert.Equal(DevicesCommand.AddressUnreadableText + "\n", Shown);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(Other)]
    [InlineData("none")]
    public void OverALink_OnlyTheLinkGoes(string wanted)
    {
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        RemoteSamples.Spoil(folder, DeviceFiles.AddressFileName, "link");
        string target = new FileInfo(AddressFile).LinkTarget!;
        byte[] before = File.ReadAllBytes(target);

        Assert.Equal(0, Run("y", "address", wanted));

        Assert.StartsWith("Old address: can't be read\nNew address: " + wanted + "\n", Shown, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(target));
        Assert.Null(new FileInfo(AddressFile).LinkTarget);
        Assert.Equal(wanted == "none" ? null : wanted, files.ReadAddress().Address?.Text);
    }

    // --- the command line and Windows (AC-15) --------------------------------------------------------

    [Theory]
    [InlineData("confirm", "now")]
    [InlineData("remove")]
    [InlineData("remove", "a", "b")]
    [InlineData("add")]
    [InlineData("address", "none", "now")]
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
        foreach (string[] words in new string[][]
            { [], ["confirm"], ["remove", "iPhone"], ["address"], ["address", Other], ["address", "none"] })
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

    private static string Question(string old, string wanted)
    {
        return "Old address: " + old + "\nNew address: " + wanted + "\n" + DevicesCommand.AddressEffectText + "\n"
            + DevicesCommand.AskAddressText;
    }

    private void SetAddressAndRequest()
    {
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        Assert.True(files.SaveRequest(Sample("iPhone").Request(clock.GetUtcNow())));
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
