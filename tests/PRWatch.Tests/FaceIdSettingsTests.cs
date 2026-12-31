using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Settings changes signed with Face ID (job 1129, <c>docs/face-id-devices.md</c>) at the real
/// <see cref="WorkerLink"/>, on a <see cref="WatcherRig"/> with its clock and a passkey with a real key.</summary>
[Collection("RequestWriter")]
[UnsupportedOSPlatform("windows")]
public sealed class FaceIdSettingsTests : IDisposable
{
    private const string Poll9 = "{\"pollMinutes\":9}";

    private const string On = "{\"enabled\":true}";

    private const string Off = "{\"enabled\":false}";

    private const string OldAddress = "https://old.example.ts.net";

    private static readonly TapOrigin[] BothOrigins = [TapOrigin.Local, TapOrigin.Remote];

    private readonly WatcherRig rig = new();

    private readonly UpdateLock updateLock;

    private readonly DeviceFiles files;

    private readonly PasskeySample phone = new(CodeSample.Challenge);

    /// <summary>The worker, which keeps the open challenges until <see cref="Restart"/>.</summary>
    private WorkerLink link;

    public FaceIdSettingsTests()
    {
        updateLock = new UpdateLock(rig.DataFolder);
        files = new DeviceFiles(rig.DataFolder, rig.Clock);
        link = NewLink();
    }

    private string SettingsFile => Path.Combine(rig.DataFolder, SettingsStore.FileName);

    private string ListFile => Path.Combine(rig.DataFolder, DeviceFiles.ListFileName);

    private string MarkerFile => Path.Combine(rig.DataFolder, DeviceFiles.RequiredFileName);

    public void Dispose()
    {
        rig.Dispose();
    }

    // --- a good signature (AC-1, AC-2) ---------------------------------------------------------------

    /// <summary>Saving, switching on and switching off, from both pages: refused unsigned, saved signed.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("save", false)]
    [InlineData("save", true)]
    [InlineData("on", false)]
    [InlineData("on", true)]
    [InlineData("off", false)]
    [InlineData("off", true)]
    public async Task ASignedChange_IsSaved(string what, bool remote)
    {
        rig.Change(what == "on" ? Off : On);
        Arrange();
        TapOrigin origin = remote ? TapOrigin.Remote : TapOrigin.Local;
        string change = what switch
        {
            "on" => On,
            "off" => Off,
            _ => "{\"pollMinutes\":9,\"brakeRunsPerHour\":7,\"roots\":{\"claude\":{\"autoMergeTrusted\":true}}}",
        };
        await AssertRefused(SettingsErrors.FaceIdRequired, change, null, origin);

        SettingsAnswer answer = await Send(change, await Sign(change), origin);

        Assert.Null(answer.Error);
        Assert.Same(rig.Settings.Current, answer.Saved);
        Assert.NotNull(answer.Roots);
        Assert.Equal(LoginStatus.Unknown, rig.Status.Current.Login.State);
        Assert.Equal(what != "off", answer.Saved!.Enabled);
        if (what == "save")
        {
            Assert.Equal((9, 7, true), (answer.Saved.PollMinutes, answer.Saved.BrakeRunsPerHour,
                answer.Saved.Roots.Claude.AutoMergeTrusted));
        }

        string file = File.ReadAllText(SettingsFile);
        Assert.DoesNotContain("faceId", file, StringComparison.Ordinal);
        Assert.DoesNotContain("allOff", file, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>AC-7: the paths stay with the command, also signed, and beside another change.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("{\"claudePath\":\"/bin/sh\"}")]
    [InlineData("{\"roots\":{\"claude\":{\"path\":\"/tmp\"}}}")]
    [InlineData("{\"pollMinutes\":9,\"roots\":{\"game\":{\"path\":null}}}")]
    public async Task ASignedPath_IsRefused_FromBothPages(string change)
    {
        Arrange();
        foreach (TapOrigin origin in BothOrigins)
        {
            await AssertRefused(SettingsErrors.PathsOnlyOnMachine, change, await Sign(change), origin);
        }
    }

    /// <summary>A signature doesn't replace the checks of the values.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ASignedInvalidValue_NamesItsField()
    {
        Arrange();
        const string Change = "{\"pollMinutes\":0}";

        SettingsAnswer answer = await Send(Change, await Sign(Change), TapOrigin.Remote);

        Assert.Equal(SettingsErrors.Invalid, answer.Error);
        Assert.Equal(["pollMinutes"], answer.Fields);
    }

    // --- one wrong part (AC-1, AC-5) -----------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("other value")]
    [InlineData("added space")]
    [InlineData("other machine")]
    [InlineData("other challenge inside")]
    [InlineData("a tap")]
    [InlineData("type")]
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
    public async Task OneWrongPart_IsRefused_AndUsesTheChallengeUp(string wrong)
    {
        Arrange();
        TapChallenge open = await Challenge();
        string signed = wrong switch
        {
            "other value" => "{\"pollMinutes\":8}",
            "added space" => "{\"pollMinutes\": 9}",
            _ => Poll9,
        };
        byte[] hash = wrong == "a tap"
            ? PasskeyRules.TapHash(Merge, open.Machine, open.Challenge)
            : Hash(signed, wrong == "other machine" ? Guid.NewGuid() : open.Machine,
                wrong == "other challenge inside" ? CodeSample.Challenge : open.Challenge);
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
        byte flags = wrong switch
        {
            "not present" => 0x1C,
            "not verified" => 0x19,
            _ => 0x1D,
        };
        JsonObject faceId = with.FaceId(open.Challenge, hash, flags,
            wrong == "other host" ? "evil.example" : PasskeySample.Host, client =>
            {
                switch (wrong)
                {
                    case "type":
                        client["type"] = "webauthn.create";
                        break;
                    case "other origin":
                        client["origin"] = "https://evil.example:8443";
                        break;
                    case "cross origin":
                        client["crossOrigin"] = true;
                        break;
                }
            });
        if (wrong is "signature" or "data")
        {
            Flip(faceId, wrong == "data" ? "authenticatorData" : "signature");
        }

        await AssertRefused(SettingsErrors.FaceIdRefused, Poll9, faceId, TapOrigin.Remote);

        // The same challenge with nothing wrong comes too late.
        JsonObject good = phone.FaceId(open.Challenge, Hash(Poll9, open.Machine, open.Challenge));
        await AssertRefused(SettingsErrors.FaceIdExpired, Poll9, good, TapOrigin.Remote);
    }

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ASettingsSignature_IsNoTap()
    {
        Arrange();
        JsonObject body = new()
        {
            ["root"] = Merge.Root,
            ["project"] = Merge.Project,
            ["number"] = Merge.Number,
            ["headSha"] = Merge.HeadSha,
            ["faceId"] = await Sign(Poll9),
        };

        RequestAnswer answer = await link.SubmitRequestAsync(
            new RequestCommand { Action = Merge.Action, Body = Encoding.UTF8.GetBytes(body.ToJsonString()) },
            TapOrigin.Local);

        Assert.Equal(RequestErrors.FaceIdRefused, answer.Error);
        Assert.Null(answer.Accepted);
    }

    // --- the challenge (AC-1, AC-5) ------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(299, null)]
    [InlineData(300, SettingsErrors.FaceIdExpired)]
    public async Task AChallenge_LivesUnder5Minutes(int seconds, string? error)
    {
        Arrange();
        JsonObject faceId = await Sign(Poll9);

        rig.Clock.Advance(TimeSpan.FromSeconds(seconds));

        if (error is null)
        {
            Assert.NotNull((await Send(Poll9, faceId)).Saved);
        }
        else
        {
            await AssertRefused(error, Poll9, faceId);
        }
    }

    /// <summary>Reused after a success, from before a restart, and one the worker never gave out.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AChallenge_CountsOnce_AndNotAfterARestart_NorWhenItIsUnknown()
    {
        Arrange();
        JsonObject faceId = await Sign(Off);
        Assert.NotNull((await Send(Off, faceId)).Saved);
        rig.Change(On);
        await AssertRefused(SettingsErrors.FaceIdExpired, Off, faceId);

        JsonObject earlier = await Sign(Off);
        Restart();
        await AssertRefused(SettingsErrors.FaceIdExpired, Off, earlier);

        TapChallenge open = await Challenge();
        await AssertRefused(SettingsErrors.FaceIdExpired, Off,
            phone.FaceId(CodeSample.Challenge, Hash(Off, open.Machine, CodeSample.Challenge)));
    }

    /// <summary>Both wait at a gate, so that they reach the worker together.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task OfTwoEqualChangesAtOnce_ExactlyOneIsSaved()
    {
        Arrange();
        SettingsCommand command = Command(Poll9, await Sign(Poll9));
        using Barrier gate = new(2);
        Task<SettingsAnswer>[] changes = [.. Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            Assert.True(gate.SignalAndWait(WatcherRig.Bound));
            return link.ChangeSettingsAsync(command, TapOrigin.Remote);
        }))];

        SettingsAnswer[] answers = await Task.WhenAll(changes).WaitAsync(WatcherRig.Bound);

        Assert.Single(answers, answer => answer.Saved is not null);
        Assert.Single(answers, answer => answer.Error == SettingsErrors.FaceIdExpired);
        Assert.Equal(9, rig.Settings.Current.PollMinutes);
    }

    // --- the machine's state (AC-6, AC-8) ------------------------------------------------------------

    /// <summary>AC-8: once a device was registered, no unsigned change counts again from either page, switching off
    /// included, also after a restart; a signature from before the change of state fails too.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("nothing", SettingsErrors.FaceIdRequired)]
    [InlineData("the last device was removed", SettingsErrors.NoDevice)]
    [InlineData("the list can't be used", SettingsErrors.DevicesUnreadable)]
    [InlineData("the list was deleted", SettingsErrors.NoDevice)]
    [InlineData("the address was changed", SettingsErrors.NoDevice)]
    [InlineData("the address was removed", SettingsErrors.NoAddress)]
    [InlineData("the machine-id can't be used", SettingsErrors.MachineIdUnusable)]
    [InlineData("the marker can't be used", SettingsErrors.NoDevice)]
    public async Task AfterADevice_TheTokenAloneNeverCountsAgain(string after, string error)
    {
        Arrange();
        JsonObject earlier = await Sign(Off);
        switch (after)
        {
            case "the last device was removed":
                Assert.True(files.SaveList([]));
                break;
            case "the list can't be used":
                File.WriteAllText(ListFile, "{");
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
            case "the machine-id can't be used":
                File.WriteAllText(Path.Combine(rig.DataFolder, MachineId.FileName), "no id\n");
                break;
            case "the marker can't be used":
                File.Delete(ListFile);
                File.Delete(MarkerFile);
                Directory.CreateDirectory(MarkerFile);
                break;
        }

        if (after != "nothing")
        {
            await AssertRefused(error, Off, earlier);
        }

        foreach (bool restarted in new[] { false, true })
        {
            if (restarted)
            {
                Restart();
            }

            Assert.True((await link.GetStateAsync()).FaceId);
            foreach (TapOrigin origin in BothOrigins)
            {
                foreach (string change in new[] { Off, On, Poll9, "{\"claudePath\":\"/bin/sh\"}" })
                {
                    await AssertRefused(error, change, null, origin);
                }
            }
        }
    }

    // --- before the first device (AC-2, AC-9) --------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithoutADevice_EverythingIsAsBefore(bool withAddress)
    {
        if (withAddress)
        {
            Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        }

        Assert.False((await link.GetStateAsync()).FaceId);
        foreach (string change in new[] { On, Poll9, "{\"enabled\":false,\"pollMinutes\":9}", "no JSON", "[]" })
        {
            await AssertRefused(SettingsErrors.RemoteSettings, change, null, TapOrigin.Remote);
        }

        await AssertRefused(SettingsErrors.PathsOnlyOnMachine, "{\"claudePath\":\"/bin/sh\"}", null);
        Assert.False((await Send(Off, null, TapOrigin.Remote)).Saved!.Enabled);
        Assert.True((await Send(On, null)).Saved!.Enabled);
        Assert.Equal(9, (await Send(Poll9, null)).Saved!.PollMinutes);
        Assert.False((await Send(Off, null)).Saved!.Enabled);
        Assert.False(Path.Exists(MarkerFile));
    }

    /// <summary>A signature that is sent is checked, also where none is needed.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task WithoutADevice_ASentSignatureIsStillChecked()
    {
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        JsonObject faceId = phone.FaceId(CodeSample.Challenge, Hash(Poll9, Guid.NewGuid(), CodeSample.Challenge));

        await AssertRefused(SettingsErrors.NoDevice, Poll9, faceId);
        await AssertRefused(SettingsErrors.NoDevice, Poll9, faceId, TapOrigin.Remote);
    }

    // --- the form of a signed body (AC-6) ------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("{\"change\":CHANGE,\"faceId\":null}")]
    [InlineData("{\"change\":CHANGE,\"faceId\":{}}")]
    [InlineData("{\"faceId\":FACE}")]
    [InlineData("{\"pollMinutes\":9,\"faceId\":FACE}")]
    [InlineData("{\"change\":{\"pollMinutes\":9},\"faceId\":FACE}")]
    [InlineData("{\"change\":CHANGE,\"faceId\":FACE,\"enabled\":true}")]
    [InlineData("{\"change\":CHANGE,\"change\":CHANGE,\"faceId\":FACE}")]
    [InlineData("{\"change\":CHANGE,\"faceId\":FACE,\"faceId\":FACE}")]
    [InlineData("{\"change\":CHANGE,\"faceId\":FACE,\"allOff\":true}")]
    [InlineData("{\"change\":\"\\ud800\",\"faceId\":FACE}")]
    public async Task ABodyWithAFaceId_OfAnotherForm_IsInvalid(string template)
    {
        Arrange();
        string body = template.Replace("CHANGE", JsonSerializer.Serialize(Poll9), StringComparison.Ordinal)
            .Replace("FACE", (await Sign(Poll9)).ToJsonString(), StringComparison.Ordinal);
        foreach (TapOrigin origin in BothOrigins)
        {
            await AssertRefused(SettingsErrors.Invalid,
                new SettingsCommand { Body = Encoding.UTF8.GetBytes(body) }, origin);
        }
    }

    // --- "Turn all off" (AC-10) ----------------------------------------------------------------------

    /// <summary>The marker switches off without Face ID, but only from a page server elsewhere.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheMarker_SwitchesOff_FromARemotePageOnly(bool withDevice)
    {
        if (withDevice)
        {
            Arrange();
            await AssertRefused(SettingsErrors.FaceIdRequired, AllOff(Off), TapOrigin.Local);
        }

        SettingsAnswer answer = await link.ChangeSettingsAsync(AllOff(Off), TapOrigin.Remote);

        Assert.False(answer.Saved!.Enabled);
        Assert.False(rig.Settings.Current.Enabled);
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheMarker_CoversNoOtherChange(bool withDevice)
    {
        if (withDevice)
        {
            Arrange();
        }

        foreach (string change in new[] { On, Poll9, "{\"enabled\":false,\"pollMinutes\":9}", "{}" })
        {
            foreach (TapOrigin origin in BothOrigins)
            {
                await AssertRefused(SettingsErrors.Invalid, AllOff(change), origin);
            }
        }

        if (withDevice)
        {
            // Not even a good signature goes with it.
            await AssertRefused(SettingsErrors.Invalid, Command(Off, await Sign(Off)) with { AllOff = true },
                TapOrigin.Remote);
        }
    }

    // --- Windows (AC-14) -----------------------------------------------------------------------------

    /// <summary>A worker on Windows answers as before this job, whatever lies in its data folder.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task OnWindows_NothingIsSigned()
    {
        Arrange();
        SettingsCommand signed = Command(Poll9, await Sign(Poll9));
        link = NewLink(HostSystem.Windows);

        SettingsAnswer refused = await link.ChangeSettingsAsync(signed, TapOrigin.Local);

        Assert.Equal(SettingsErrors.Invalid, refused.Error);
        Assert.Equal([SettingsRules.UnknownKey], refused.Fields.Distinct());
        await AssertRefused(SettingsErrors.RemoteSettings, signed, TapOrigin.Remote);
        await AssertRefused(SettingsErrors.RemoteSettings, On, null, TapOrigin.Remote);
        Assert.Equal(9, (await Send(Poll9, null)).Saved!.PollMinutes);
        Assert.False((await Send(Off, null, TapOrigin.Remote)).Saved!.Enabled);
    }

    // --- the text that is signed ---------------------------------------------------------------------

    /// <summary>The vector that <c>FaceIdSettingsWebAppTests</c> has for <c>app.js</c>.</summary>
    [Fact]
    public void TheHashOfAChange_IsTheOneThePageSigns()
    {
        Assert.Equal(SettingsSample.Hash,
            PasskeyRules.Text(Hash(SettingsSample.Change, new Guid(TapSample.Machine), CodeSample.Challenge)));
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static PrRequest Merge { get; } = new(RootKinds.Claude, PrActions.Merge, "Alpha", 1, WatcherRig.ShaA, false);

    private static byte[] Hash(string change, Guid machine, string challenge)
    {
        return PasskeyRules.SettingsHash(Encoding.UTF8.GetBytes(change), machine, challenge);
    }

    private static SettingsCommand Command(string change, JsonObject? faceId)
    {
        string body = faceId is null
            ? change
            : new JsonObject { ["change"] = change, ["faceId"] = faceId.DeepClone() }.ToJsonString();
        return new SettingsCommand { Body = Encoding.UTF8.GetBytes(body) };
    }

    private static SettingsCommand AllOff(string change)
    {
        return Command(change, null) with { AllOff = true };
    }

    /// <summary>Changes the last byte of one part.</summary>
    private static void Flip(JsonObject faceId, string part)
    {
        byte[] bytes = PasskeyRules.Bytes((string)faceId[part]!)!;
        bytes[^1] ^= 1;
        faceId[part] = PasskeyRules.Text(bytes);
    }

    private WorkerLink NewLink(HostSystem? system = null)
    {
        return new WorkerLink(rig.Settings, rig.Status, rig.Ledger, updateLock, rig.Watcher, rig.Clock,
            new DeviceRequests(rig.DataFolder, "mac", rig.Clock, DeviceRandom.Secure),
            new UsedTaps(rig.DataFolder, rig.Clock), system);
    }

    private void Restart()
    {
        rig.Open();
        link = NewLink();
    }

    /// <summary>The address and the registered phone.</summary>
    private void Arrange()
    {
        FaceIdSetup.Make(rig, "a device", phone);
    }

    private async Task<TapChallenge> Challenge()
    {
        DeviceAnswer answer = await link.RegisterDeviceAsync(
            new DeviceCommand { Action = DeviceCommand.Tap, Body = [] });
        Assert.Null(answer.Error);
        return answer.Tap!;
    }

    private async Task<JsonObject> Sign(string change)
    {
        TapChallenge open = await Challenge();
        return phone.FaceId(open.Challenge, Hash(change, open.Machine, open.Challenge));
    }

    private Task<SettingsAnswer> Send(string change, JsonObject? faceId, TapOrigin origin = TapOrigin.Local)
    {
        return link.ChangeSettingsAsync(Command(change, faceId), origin);
    }

    private Task AssertRefused(string code, string change, JsonObject? faceId, TapOrigin origin = TapOrigin.Local)
    {
        return AssertRefused(code, Command(change, faceId), origin);
    }

    /// <summary>AC-6: refused with this code; the file, the settings in memory and the login state stay.</summary>
    private async Task AssertRefused(string code, SettingsCommand command, TapOrigin origin)
    {
        rig.Status.Update(status => status with { Login = status.Login with { State = LoginStatus.NeedsLogin } });
        byte[] file = File.ReadAllBytes(SettingsFile);
        Settings settings = rig.Settings.Current;
        string status = JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions);

        SettingsAnswer answer = await link.ChangeSettingsAsync(command, origin);

        Assert.Equal(code, answer.Error);
        Assert.Null(answer.Saved);
        Assert.Empty(answer.Fields);
        Assert.Equal(file, File.ReadAllBytes(SettingsFile));
        Assert.Same(settings, rig.Settings.Current);
        Assert.Equal(status, JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions));
    }
}

/// <summary>One settings change with a known hash, for the worker and the page, with a character that isn't
/// ASCII; its machine and challenge are those of <see cref="TapSample"/>.</summary>
internal static class SettingsSample
{
    public const string Change = "{\"roots\":{\"claude\":{\"projects\":[\"Größe\"]}}}";

    public const string Hash = "Y3xwWKOxJD2zxyZza8AQOt8N3RnoOa-lZsQhIRJYMwM";
}
