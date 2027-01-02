using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Taps signed with Face ID (job 1118, <c>docs/face-id-devices.md</c>) at the real <see cref="WorkerLink"/>, on
/// a <see cref="WatcherRig"/> with both roots, its clock and a passkey with a real key.</summary>
[Collection("RequestWriter")]
[UnsupportedOSPlatform("windows")]
public sealed class FaceIdTapTests : IDisposable
{
    private const string OldAddress = "https://old.example.ts.net";

    private readonly WatcherRig rig = new();

    private readonly UpdateLock updateLock;

    private readonly DeviceFiles files;

    private readonly PasskeySample phone = new(CodeSample.Challenge);

    /// <summary>The worker, which keeps the open challenges until <see cref="Restart"/>.</summary>
    private WorkerLink link;

    private int keyReads;

    public FaceIdTapTests()
    {
        updateLock = new UpdateLock(rig.DataFolder);
        files = new DeviceFiles(rig.DataFolder, rig.Clock);
        rig.AddGame();
        TestKey.Make(rig.GameRoot, "good");
        string folder = TestKey.Folder(rig.GameRoot);
        RequestSigner.BeforeKeyRead = read =>
        {
            if (read == folder)
            {
                Interlocked.Increment(ref keyReads);
            }
        };
        link = NewLink();
    }

    /// <summary>The four taps, each for a root: the route's action and whether it is a consent.</summary>
    public static TheoryData<string, string, bool, bool> Taps
    {
        get
        {
            TheoryData<string, string, bool, bool> taps = new();
            foreach (string root in new[] { RootKinds.Claude, RootKinds.Game })
            {
                foreach (bool remote in new[] { false, true })
                {
                    taps.Add(root, PrActions.Review, false, remote);
                    taps.Add(root, PrActions.Review, true, remote);
                    taps.Add(root, PrActions.Merge, false, remote);
                    taps.Add(root, PrActions.Cancel, false, remote);
                }
            }

            return taps;
        }
    }

    private static PrRequest Merge => Request(RootKinds.Game, PrActions.Merge);

    private string ListFile => Path.Combine(rig.DataFolder, DeviceFiles.ListFileName);

    private string MarkerFile => Path.Combine(rig.DataFolder, DeviceFiles.RequiredFileName);

    public void Dispose()
    {
        RequestSigner.BeforeKeyRead = null;
        rig.Dispose();
    }

    // --- a good signature (AC-1, AC-3, AC-11) --------------------------------------------------------

    /// <summary>A Game Factory merge or consent is signed with its key too, also from a separate page.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Taps))]
    public async Task ASignedTap_IsCarriedOut(string root, string action, bool consent, bool remote)
    {
        await Arrange();
        PrRequest request = Request(root, action, consent);
        TapOrigin origin = remote ? TapOrigin.Remote : TapOrigin.Local;
        await AssertRefused(RequestErrors.FaceIdRequired, request, null, origin);

        RequestAnswer answer = await Send(request, await Sign(request), origin);

        Assert.Null(answer.Error);
        Assert.Equal(request, answer.Accepted);
        using JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(RequestFile(root)));
        string[] names = [.. file.RootElement.EnumerateObject().Select(property => property.Name)];
        Assert.Equal(["action", "headSha", "consent"], names[..3]);
        bool signed = root == RootKinds.Game && (consent || action == PrActions.Merge);
        Assert.Equal(signed, names.Contains("mac"));
        Assert.Equal(signed ? 1 : 0, keyReads);
        Assert.DoesNotContain("faceId", names);
    }

    /// <summary>AC-11: a bad key is reported as for a local tap.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("short", RequestErrors.KeyInvalid)]
    [InlineData("key 0644", RequestErrors.KeyNotPrivate)]
    [InlineData("no folder", null)]
    public async Task ASignedRemoteTap_MeetsTheRootsKeyAsALocalOne(string key, string? error)
    {
        Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
        TestKey.Make(rig.GameRoot, key);
        await Arrange();

        Assert.Equal(error, (await Send(Merge, await Sign(Merge), TapOrigin.Remote)).Error);

        Assert.Equal(error is null, File.Exists(RequestFile(RootKinds.Game)));
    }

    /// <summary>AC-5: a passkey on one device only, or a browser that leaves crossOrigin out.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(0x05, false)]
    [InlineData(0x1D, true)]
    public async Task ADeviceBoundPasskey_OrNoCrossOrigin_IsAccepted(byte flags, bool withoutCrossOrigin)
    {
        await Arrange();
        TapChallenge open = await Challenge();
        JsonObject faceId = phone.FaceId(open.Challenge, PasskeyRules.TapHash(Merge, open.Machine, open.Challenge), flags,
            change: client =>
            {
                if (withoutCrossOrigin)
                {
                    client.Remove("crossOrigin");
                }
            });

        Assert.Null((await Send(Merge, faceId)).Error);
    }

    /// <summary>AC-7: the longest credential ID and host still fit in a body.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task TheLongestCredentialAndHost_Fit()
    {
        string label = new('a', 63);
        string host = string.Join('.', label, label, label, new string('b', 54) + ".ts.net");
        Assert.Equal(253, host.Length);
        string address = "https://" + host + ":65535";
        phone.CredentialId = [.. Enumerable.Repeat((byte)0xFF, 1023)];
        await Arrange();
        Assert.True(files.SaveAddress(PageAddress.Read(address)!));
        Assert.True(files.SaveList([phone.Device(rig.Clock.GetUtcNow(), address)]));
        TapChallenge open = await Challenge();
        JsonObject faceId = phone.FaceId(open.Challenge, PasskeyRules.TapHash(Merge, open.Machine, open.Challenge),
            host: host, change: client => client["origin"] = address);

        Assert.InRange(Command(Merge, faceId).Body.Length, 1024, RequestCommand.MaxBodyBytes);
        Assert.Null((await Send(Merge, faceId)).Error);
    }

    // --- one wrong part (AC-2, AC-5) -----------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("other commit")]
    [InlineData("other action")]
    [InlineData("other machine")]
    [InlineData("other root")]
    [InlineData("other project")]
    [InlineData("other number")]
    [InlineData("other challenge inside")]
    [InlineData("type")]
    [InlineData("origin without the port")]
    [InlineData("other origin")]
    [InlineData("cross origin")]
    [InlineData("other host")]
    [InlineData("not present")]
    [InlineData("not verified")]
    [InlineData("other key")]
    [InlineData("unknown credential")]
    [InlineData("credential of another address")]
    [InlineData("signature")]
    [InlineData("data")]
    [InlineData("client data")]
    public async Task OneWrongPart_IsRefused_AndUsesTheChallengeUp(string wrong)
    {
        await Arrange();
        TapChallenge open = await Challenge();
        PrRequest signed = wrong switch
        {
            "other commit" => Merge with { HeadSha = WatcherRig.ShaB },
            "other action" => Merge with { Action = PrActions.Cancel },
            "other root" => Merge with { Root = RootKinds.Claude },
            "other project" => Merge with { Project = "Kess" },
            "other number" => Merge with { Number = 3 },
            _ => Merge,
        };
        Guid machine = wrong == "other machine" ? Guid.NewGuid() : open.Machine;
        string inside = wrong == "other challenge inside" ? CodeSample.Challenge : open.Challenge;
        byte flags = wrong switch
        {
            "not present" => 0x1C,
            "not verified" => 0x19,
            _ => 0x1D,
        };
        PasskeySample other = new(CodeSample.Challenge, "iPad");
        if (wrong == "other key")
        {
            other.CredentialId = phone.CredentialId;
        }
        else if (wrong == "credential of another address")
        {
            Assert.True(files.SaveList(
                [phone.Device(rig.Clock.GetUtcNow()), other.Device(rig.Clock.GetUtcNow(), OldAddress)]));
        }

        PasskeySample with = wrong is "other key" or "unknown credential" or "credential of another address"
            ? other
            : phone;
        JsonObject faceId = with.FaceId(open.Challenge, PasskeyRules.TapHash(signed, machine, inside), flags,
            wrong == "other host" ? "evil.example" : PasskeySample.Host, client =>
            {
                switch (wrong)
                {
                    case "type":
                        client["type"] = "webauthn.create";
                        break;
                    case "origin without the port":
                        client["origin"] = "https://" + PasskeySample.Host;
                        break;
                    case "other origin":
                        client["origin"] = "https://evil.example:8443";
                        break;
                    case "cross origin":
                        client["crossOrigin"] = true;
                        break;
                }
            });
        switch (wrong)
        {
            case "signature":
                Flip(faceId, "signature");
                break;
            case "data":
                // The counter: covered by the signature alone.
                Flip(faceId, "authenticatorData");
                break;
            case "client data":
                faceId["clientDataJson"] = PasskeyRules.Text(
                    [.. PasskeyRules.Bytes((string)faceId["clientDataJson"]!)!, (byte)' ']);
                break;
        }

        await AssertRefused(RequestErrors.FaceIdRefused, Merge, faceId);

        // The same challenge with nothing wrong comes too late.
        JsonObject good = phone.FaceId(open.Challenge, PasskeyRules.TapHash(Merge, open.Machine, open.Challenge));
        await AssertRefused(RequestErrors.FaceIdExpired, Merge, good);
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AConsentSignature_IsNoReviewSignature_NorTheReverse(bool consent)
    {
        await Arrange();
        PrRequest signed = Request(RootKinds.Game, PrActions.Review, consent);

        await AssertRefused(RequestErrors.FaceIdRefused, signed with { Consent = !consent }, await Sign(signed));
    }

    // --- the challenge (AC-2, AC-6) ------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(299, null)]
    [InlineData(300, RequestErrors.FaceIdExpired)]
    [InlineData(-1, RequestErrors.FaceIdExpired)]
    public async Task AChallenge_LivesUnder5Minutes_AndNotBeforeItsStart(int seconds, string? error)
    {
        await Arrange();
        JsonObject faceId = await Sign(Merge);

        rig.Clock.Advance(TimeSpan.FromSeconds(seconds));

        if (error is null)
        {
            Assert.Null((await Send(Merge, faceId)).Error);
        }
        else
        {
            await AssertRefused(error, Merge, faceId);
        }
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AChallenge_CountsOnce_AndNotAfterARestart_NorWhenItIsUnknown()
    {
        await Arrange();
        JsonObject faceId = await Sign(Merge);
        Assert.Null((await Send(Merge, faceId)).Error);
        File.Delete(RequestFile(RootKinds.Game));
        await AssertRefused(RequestErrors.FaceIdExpired, Merge, faceId);

        JsonObject earlier = await Sign(Merge);
        Restart();
        await AssertRefused(RequestErrors.FaceIdExpired, Merge, earlier);

        TapChallenge open = await Challenge();
        await AssertRefused(RequestErrors.FaceIdExpired, Merge,
            phone.FaceId(CodeSample.Challenge, PasskeyRules.TapHash(Merge, open.Machine, CodeSample.Challenge)));
    }

    /// <summary>AC-6: both wait at a gate, so that they reach the worker together.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task OfTwoEqualTapsAtOnce_ExactlyOneIsAccepted()
    {
        await Arrange();
        RequestCommand command = Command(Merge, await Sign(Merge));
        using Barrier gate = new(2);
        Task<RequestAnswer>[] taps = [.. Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            Assert.True(gate.SignalAndWait(WatcherRig.Bound));
            return link.SubmitRequestAsync(command, TapOrigin.Local);
        }))];

        RequestAnswer[] answers = await Task.WhenAll(taps).WaitAsync(WatcherRig.Bound);

        Assert.Single(answers, answer => answer.Accepted is not null);
        Assert.Single(answers, answer => answer.Error == RequestErrors.FaceIdExpired);
    }

    /// <summary>The oldest open challenge makes room, so that asking again and again fills no memory.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task OnlyTheNewestChallenges_StayOpen()
    {
        await Arrange();
        JsonObject oldest = await Sign(Merge);
        JsonObject second = await Sign(Merge);
        for (int count = 1; count < TapChecks.MaxOpen; count++)
        {
            await Challenge();
        }

        await AssertRefused(RequestErrors.FaceIdExpired, Merge, oldest);
        Assert.Null((await Send(Merge, second)).Error);
    }

    // --- the devices of this moment (AC-5, AC-7) -----------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("the only device", RequestErrors.NoDevice)]
    [InlineData("this device", RequestErrors.FaceIdRefused)]
    [InlineData("the address", RequestErrors.NoAddress)]
    [InlineData("another address", RequestErrors.NoDevice)]
    [InlineData("an unusable list", RequestErrors.DevicesUnreadable)]
    [InlineData("an unusable machine-id", RequestErrors.MachineIdUnusable)]
    public async Task AChangeAfterTheChallenge_CountsAtTheTap(string change, string error)
    {
        await Arrange();
        JsonObject faceId = await Sign(Merge);
        switch (change)
        {
            case "the only device":
                Assert.True(files.SaveList([]));
                break;
            case "this device":
                Assert.True(files.SaveList(
                    [new PasskeySample(CodeSample.Challenge, "iPad").Device(rig.Clock.GetUtcNow())]));
                break;
            case "the address":
                File.Delete(Path.Combine(rig.DataFolder, DeviceFiles.AddressFileName));
                break;
            case "another address":
                Assert.True(files.SaveAddress(PageAddress.Read(OldAddress)!));
                break;
            case "an unusable list":
                File.WriteAllText(ListFile, "{");
                break;
            case "an unusable machine-id":
                File.WriteAllText(Path.Combine(rig.DataFolder, MachineId.FileName), "no id\n");
                break;
        }

        await AssertRefused(error, Merge, faceId);
        if (error != RequestErrors.FaceIdRefused)
        {
            Assert.Equal(error, (await Ask()).Error);
            await AssertRefused(error, Merge, null);
        }
    }

    // --- no way back to the token (AC-8, AC-9) -------------------------------------------------------

    /// <summary>AC-8: an address alone asks for nothing on this machine's own page.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(false, 0x1C0)]
    [InlineData(true, 0x1C0)]
    [InlineData(false, 0x1ED)]
    public async Task WithoutADevice_ALocalTapNeedsNoFaceId(bool withAddress, int mode)
    {
        await Poll();
        if (withAddress)
        {
            Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        }

        RemoteSamples.SetMode(rig.DataFolder, mode);

        Assert.False((await link.GetStateAsync()).FaceId);
        Assert.Null((await Send(Merge, null)).Error);
        Assert.False(Path.Exists(MarkerFile));
        Assert.False(Path.Exists(ListFile));
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("nothing", RequestErrors.FaceIdRequired)]
    [InlineData("the last device was removed", RequestErrors.NoDevice)]
    [InlineData("the list can't be used", RequestErrors.DevicesUnreadable)]
    [InlineData("the list is a link", RequestErrors.DevicesUnreadable)]
    [InlineData("the list was deleted", RequestErrors.NoDevice)]
    [InlineData("the address was changed", RequestErrors.NoDevice)]
    [InlineData("the address was removed", RequestErrors.NoAddress)]
    [InlineData("the marker can't be used", RequestErrors.NoDevice)]
    public async Task AfterADevice_TheTokenAloneNeverCountsAgain(string after, string error)
    {
        await Arrange();
        files.KeepFaceId();
        switch (after)
        {
            case "the last device was removed":
                Assert.True(files.SaveList([]));
                break;
            case "the list can't be used":
                File.WriteAllText(ListFile, "{");
                break;
            case "the list is a link":
                File.Move(ListFile, ListFile + ".moved");
                File.CreateSymbolicLink(ListFile, ListFile + ".gone");
                break;
            case "the list was deleted":
                File.Delete(ListFile);
                break;
            case "the address was changed":
                Assert.True(files.SaveAddress(PageAddress.Read(OldAddress)!));
                break;
            case "the address was removed":
                File.Delete(Path.Combine(rig.DataFolder, DeviceFiles.AddressFileName));
                break;
            case "the marker can't be used":
                File.Delete(ListFile);
                File.Delete(MarkerFile);
                Directory.CreateDirectory(MarkerFile);
                break;
        }

        await AssertRefused(error, Merge, null);
        Restart();

        Assert.True((await link.GetStateAsync()).FaceId);
        foreach (string action in new[] { PrActions.Merge, PrActions.Review, PrActions.Cancel })
        {
            await AssertRefused(error, Request(RootKinds.Claude, action), null);
        }

        await AssertRefused(error, Request(RootKinds.Claude, PrActions.Review, consent: true), null);
    }

    /// <summary>The list itself counts when the marker couldn't be made; the next tap makes it.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AFailedMarker_ChangesNothing_AndIsMadeLater()
    {
        await Arrange();
        RemoteSamples.SetMode(rig.DataFolder, 0x140);
        try
        {
            files.KeepFaceId();
            Assert.False(Path.Exists(MarkerFile));
            Assert.NotNull((await Send(Merge, null)).Error);
        }
        finally
        {
            RemoteSamples.SetMode(rig.DataFolder, 0x1C0);
        }

        await AssertRefused(RequestErrors.FaceIdRequired, Merge, null);
        Assert.True(File.Exists(MarkerFile));
        File.Delete(ListFile);
        await AssertRefused(RequestErrors.NoDevice, Merge, null);
    }

    // --- the text that is signed ---------------------------------------------------------------------

    /// <summary>The vector that <c>FaceIdTapWebAppTests</c> has for <c>app.js</c>.</summary>
    [Fact]
    public void TheHashOfATap_IsTheOneThePageSigns()
    {
        PrRequest request = new(RootKinds.Claude, PrActions.Merge, "Anvil", 7, TapSample.Head, Consent: false);

        Assert.Equal(TapSample.MergeHash,
            PasskeyRules.Text(PasskeyRules.TapHash(request, new Guid(TapSample.Machine), CodeSample.Challenge)));
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static PrRequest Request(string root, string action, bool consent = false)
    {
        return root == RootKinds.Game
            ? new PrRequest(root, action, "Kessa", 2, WatcherRig.ShaA, consent)
            : new PrRequest(root, action, "Alpha", 1, WatcherRig.ShaA, consent);
    }

    private static RequestCommand Command(PrRequest request, JsonObject? faceId)
    {
        JsonObject body = new()
        {
            ["root"] = request.Root,
            ["project"] = request.Project,
            ["number"] = request.Number,
            ["headSha"] = request.HeadSha,
        };
        if (request.Action == PrActions.Review)
        {
            body["consent"] = request.Consent;
        }

        if (faceId is not null)
        {
            body["faceId"] = faceId.DeepClone();
        }

        return new RequestCommand { Action = request.Action, Body = Encoding.UTF8.GetBytes(body.ToJsonString()) };
    }

    /// <summary>Changes the last byte of one part.</summary>
    private static void Flip(JsonObject faceId, string part)
    {
        byte[] bytes = PasskeyRules.Bytes((string)faceId[part]!)!;
        bytes[^1] ^= 1;
        faceId[part] = PasskeyRules.Text(bytes);
    }

    private WorkerLink NewLink()
    {
        return new WorkerLink(rig.Settings, rig.Status, rig.Ledger, updateLock, rig.Watcher, rig.Clock,
            new DeviceRequests(rig.DataFolder, "mac", rig.Clock, DeviceRandom.Secure),
            new UsedTaps(rig.DataFolder, rig.Clock));
    }

    private void Restart()
    {
        rig.Open();
        link = NewLink();
    }

    /// <summary>Both roots' pull requests, the address and the registered phone.</summary>
    private async Task Arrange()
    {
        await Poll();
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        Assert.True(files.SaveList([phone.Device(rig.Clock.GetUtcNow())]));
    }

    private async Task Poll()
    {
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: false)]);
        rig.GameOutput([WatcherRig.Pr("Kessa", 2, trusted: false)]);
        await rig.Poll();
        Assert.Equal(2, rig.Status.Current.Prs.Count);
    }

    private Task<DeviceAnswer> Ask()
    {
        return link.RegisterDeviceAsync(new DeviceCommand { Action = DeviceCommand.Tap, Body = [] });
    }

    private async Task<TapChallenge> Challenge()
    {
        DeviceAnswer answer = await Ask();
        Assert.Null(answer.Error);
        return answer.Tap!;
    }

    private async Task<JsonObject> Sign(PrRequest request)
    {
        TapChallenge open = await Challenge();
        Assert.Equal(PasskeySample.Address, open.Address);
        Assert.Equal([PasskeyRules.Text(phone.CredentialId)], open.Credentials);
        return phone.FaceId(open.Challenge, PasskeyRules.TapHash(request, open.Machine, open.Challenge));
    }

    private Task<RequestAnswer> Send(PrRequest request, JsonObject? faceId, TapOrigin origin = TapOrigin.Local)
    {
        return link.SubmitRequestAsync(Command(request, faceId), origin);
    }

    /// <summary>AC-7: refused with this code, without a request file, a change of the status or a read of the signing
    /// key.</summary>
    private async Task AssertRefused(string code, PrRequest request, JsonObject? faceId,
        TapOrigin origin = TapOrigin.Local)
    {
        string status = JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions);
        int reads = keyReads;

        RequestAnswer answer = await Send(request, faceId, origin);

        Assert.Equal(code, answer.Error);
        Assert.Null(answer.Accepted);
        Assert.False(File.Exists(RequestFile(request.Root)));
        Assert.Equal(status, JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions));
        Assert.Equal(reads, keyReads);
    }

    private string RequestFile(string root)
    {
        return root == RootKinds.Game
            ? Path.Combine(rig.GameRoot, "factory", "prs", "Kessa-2", RequestWriter.FileName)
            : Path.Combine(rig.Root, "factory", "prs", "Alpha-1", RequestWriter.FileName);
    }
}

/// <summary>A data folder on which taps need Face ID, for the work that never does.</summary>
internal static class FaceIdSetup
{
    /// <param name="setup"><c>a device</c>, <c>a separate page</c> (its address and no device) or <c>nothing</c>.</param>
    public static void Make(WatcherRig rig, string setup, PasskeySample? phone = null)
    {
        DeviceFiles files = new(rig.DataFolder, rig.Clock);
        phone ??= new PasskeySample(CodeSample.Challenge);
        if (setup == "a device")
        {
            Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
            Assert.True(files.SaveList([phone.Device(rig.Clock.GetUtcNow())]));
            files.KeepFaceId();
        }
        else if (setup == "a separate page")
        {
            Assert.True(new RemoteFiles(rig.DataFolder).SaveTarget(PageAddress.Read(PasskeySample.Address)!, "mac"));
            Assert.Equal(PasskeySample.Address, files.ReadAddress().Address?.Text);
        }
    }
}

/// <summary>One tap with a known hash, for the worker and the page: a merge of claude/Anvil-7 with
/// <see cref="CodeSample.Challenge"/>.</summary>
internal static class TapSample
{
    public const string Head = "0123456789abcdef0123456789abcdef01234567";

    public const string Machine = "00112233-4455-6677-8899-aabbccddeeff";

    public const string MergeHash = "Lj5AJ5AzsD5Bj2SjZVYlCtvk9T9oljDRYf8WRj0U76g";
}
