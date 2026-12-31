using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>Taps (job 1118) and settings changes (job 1129) signed with Face ID through the routes, on a machine that
/// has its own page: <c>POST /api/prs/challenge</c>, then the tap, with the devices that the real registration
/// left.</summary>
public sealed partial class RequestTests
{
    private const string NoDevice = "{\"error\":\"face_id_no_device\"}";

    // --- the four taps (AC-1, AC-2) ------------------------------------------------------------------

    /// <summary>AC-15 too: nothing of the signature is in a log, the status or the request file.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(PrActions.Review, false)]
    [InlineData(PrActions.Review, true)]
    [InlineData(PrActions.Merge, false)]
    [InlineData(PrActions.Cancel, false)]
    public async Task ASignedTap_ThroughTheRoutes_Counts_AndLeavesNoTraceOfTheSignature(string action, bool consent)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        Assert.False(await NeedsFaceId(rig));
        PasskeySample phone = await RegisterPhone(rig);
        Assert.True(await NeedsFaceId(rig));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_required\"}"),
            await Tap(rig, action, consent, null));
        Assert.False(File.Exists(RequestFile(rig)));

        JsonObject faceId = await Sign(rig, phone, action, consent);
        (HttpStatusCode status, string answer) = await Tap(rig, action, consent, faceId);

        Assert.True(status == HttpStatusCode.OK, answer);
        AssertRequestFile(RequestFile(rig), action, Sha, consent);
        Assert.Equal(action, rig.Status.Current.Taps["claude/Alpha-7"].Action);
        string left = string.Join('\n', rig.Log.Lines) + answer + File.ReadAllText(RequestFile(rig))
            + await rig.Client.GetStringAsync(PrWatchApp.StatusRoute)
            + await rig.Client.GetStringAsync(PrWatchApp.PrsRoute)
            + File.ReadAllText(Path.Combine(rig.Factory.DataFolder, StatusStore.FileName));
        Assert.NotEmpty(rig.Log.Lines);
        foreach (KeyValuePair<string, JsonNode?> part in faceId)
        {
            Assert.DoesNotContain((string)part.Value!, left, StringComparison.Ordinal);
        }

        Assert.DoesNotContain(phone.PublicKey, left, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_expired\"}"),
            await Tap(rig, action, consent, faceId));
    }

    /// <summary>AC-7: a <c>faceId</c> of the wrong form, or a body that is too long, is no request at all.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("null")]
    [InlineData("\"signed\"")]
    [InlineData("{}")]
    [InlineData("{\"challenge\":\"AAAA\",\"credentialId\":\"AAAA\"}")]
    [InlineData("too long")]
    public async Task AMalformedFaceId_Is400(string faceId)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        string part = faceId == "too long" ? "\"" + new string('A', RequestCommand.MaxBodyBytes) + "\"" : faceId;
        string body = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":7,\"headSha\":\"" + Sha
            + "\",\"faceId\":" + part + "}";

        using HttpResponseMessage response = await rig.Post(PrActions.Merge, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("{\"error\":\"invalid_request\"}", await response.Content.ReadAsStringAsync());
        Assert.False(File.Exists(RequestFile(rig)));
    }

    // --- the challenge route (AC-7) ------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Taps)]
    public async Task TheChallengeRoute_SaysWhyThereIsNoChallenge()
    {
        using Rig rig = await Rig.Start();
        string data = rig.Factory.DataFolder;
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"no_address\"}"), await Challenge(rig));
        Assert.Equal(0, Devices(rig, "address", PasskeySample.Address));
        Assert.Equal((HttpStatusCode.Conflict, NoDevice), await Challenge(rig));
        await Register(rig);
        string id = Path.Combine(data, "machine-id");
        File.Delete(id);
        Directory.CreateDirectory(id);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"machine_id_unusable\"}"), await Challenge(rig));
        Directory.Delete(id);

        (HttpStatusCode status, string body) = await Challenge(rig);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["challenge", "address", "machine", "credentials"],
            JsonNode.Parse(body)!.AsObject().Select(part => part.Key));
        RemoteSamples.Spoil(data, DeviceFiles.ListFileName, "broken");
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"devices_unreadable\"}"), await Challenge(rig));
    }

    // --- registering again (AC-10, AC-9) -------------------------------------------------------------

    /// <summary>Both ways of <c>docs/face-id-devices.md</c>, each up to a tap that counts.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("the last device was removed")]
    [InlineData("the list can't be used")]
    [InlineData("the list is corrected")]
    public async Task ADevice_CanBeRegisteredAgain_AndThenItsTapsCount(string why)
    {
        using Rig rig = await Rig.Start();
        rig.SeedPr("Alpha", 7, Sha);
        PasskeySample old = await RegisterPhone(rig);
        string list = Path.Combine(rig.Factory.DataFolder, DeviceFiles.ListFileName);
        if (why == "the last device was removed")
        {
            Assert.Equal(0, Devices(rig, "remove", "iPhone"));
        }
        else if (why == "the list is corrected")
        {
            string good = File.ReadAllText(list);
            File.WriteAllText(list, "{");
            Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"devices_unreadable\"}"),
                await Tap(rig, PrActions.Merge, false, null));
            File.WriteAllText(list, good);
            JsonObject again = await Sign(rig, old, PrActions.Merge, false);
            Assert.Equal(HttpStatusCode.OK, (await Tap(rig, PrActions.Merge, false, again)).Status);
            return;
        }
        else
        {
            File.WriteAllText(list, "{");
            Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"devices_unreadable\"}"),
                await Tap(rig, PrActions.Merge, false, null));
            using HttpResponseMessage start = await rig.Client.PostAsync(PrWatchApp.StartDeviceRoute, JsonBody("{}"));
            Assert.Equal(HttpStatusCode.Conflict, start.StatusCode);
            File.Delete(list);
        }

        Assert.Equal((HttpStatusCode.Conflict, NoDevice), await Tap(rig, PrActions.Merge, false, null));
        Assert.True(await NeedsFaceId(rig));

        PasskeySample phone = await Register(rig);

        JsonObject byTheOldOne = await Sign(rig, old, PrActions.Merge, false);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_refused\"}"),
            await Tap(rig, PrActions.Merge, false, byTheOldOne));
        JsonObject faceId = await Sign(rig, phone, PrActions.Merge, false);
        Assert.Equal(HttpStatusCode.OK, (await Tap(rig, PrActions.Merge, false, faceId)).Status);
    }

    /// <summary>AC-9: a device from before this version counts from the worker's first start on, even when its list is
    /// deleted later.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AnOlderDeviceList_NeedsFaceId_FromTheFirstStartOn()
    {
        string folder = RemoteSamples.NewFolder();
        try
        {
            string data;
            using (PrWatchFactory before = new(folder, ownsFolder: false))
            {
                data = before.CreateDataFolder();
                DeviceFiles files = new(data, before.Clock);
                Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
                Assert.True(files.SaveList([new PasskeySample(CodeSample.Challenge).Device(FakeClock.DefaultNow)]));
            }

            Assert.False(File.Exists(Path.Combine(data, DeviceFiles.RequiredFileName)));
            using Rig rig = await Rig.Start(folder: folder);
            Assert.Equal(data, rig.Factory.DataFolder);
            rig.SeedPr("Alpha", 7, Sha);

            File.Delete(Path.Combine(data, DeviceFiles.ListFileName));

            Assert.True(await NeedsFaceId(rig));
            Assert.Equal((HttpStatusCode.Conflict, NoDevice), await Tap(rig, PrActions.Merge, false, null));
        }
        finally
        {
            RemoteSamples.Delete(folder);
        }
    }

    // --- settings changes (job 1129) -----------------------------------------------------------------

    /// <summary>AC-1 and AC-15: saving, on and off through the routes. Nothing of the signature is in a log, the
    /// settings, the status or an answer.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("{\"pollMinutes\":9}")]
    [InlineData("{\"enabled\":true}")]
    [InlineData("{\"enabled\":false}")]
    public async Task ASignedSettingsChange_ThroughTheRoutes_IsSaved_AndLeavesNoTraceOfTheSignature(string change)
    {
        using Rig rig = await Rig.Start(enabled: true);
        Assert.False(await SettingsNeedFaceId(rig));
        Assert.Equal(HttpStatusCode.OK, (await Settings(rig, "{\"pollMinutes\":8}")).Status);
        PasskeySample phone = await RegisterPhone(rig);
        Assert.True(await SettingsNeedFaceId(rig));
        string file = Path.Combine(rig.Factory.DataFolder, SettingsStore.FileName);
        byte[] before = File.ReadAllBytes(file);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_required\"}"), await Settings(rig, change));

        JsonObject faceId = await SignSettings(rig, phone, change);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_refused\"}"),
            await Settings(rig, Signed("{\"brakeRunsPerHour\":9}", faceId)));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_expired\"}"),
            await Settings(rig, Signed(change, faceId)));
        Assert.Equal(before, File.ReadAllBytes(file));
        faceId = await SignSettings(rig, phone, change);
        (HttpStatusCode status, string answer) = await Settings(rig, Signed(change, faceId));

        Assert.True(status == HttpStatusCode.OK, answer);
        JsonProperty wanted = JsonDocument.Parse(change).RootElement.EnumerateObject().Single();
        Assert.Equal(wanted.Value.GetRawText(), JsonNode.Parse(answer)![wanted.Name]!.ToJsonString());
        string left = string.Join('\n', rig.Log.Lines) + answer + File.ReadAllText(file)
            + await rig.Client.GetStringAsync(PrWatchApp.SettingsRoute)
            + await rig.Client.GetStringAsync(PrWatchApp.StatusRoute)
            + await rig.Client.GetStringAsync(PrWatchApp.PrsRoute)
            + File.ReadAllText(Path.Combine(rig.Factory.DataFolder, StatusStore.FileName));
        Assert.NotEmpty(rig.Log.Lines);
        foreach (KeyValuePair<string, JsonNode?> part in faceId)
        {
            Assert.DoesNotContain((string)part.Value!, left, StringComparison.Ordinal);
        }

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_expired\"}"),
            await Settings(rig, Signed(change, faceId)));
    }

    /// <summary>AC-6: the codes of a body, with and without a signature.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ARefusedSettingsChange_GivesItsCode()
    {
        using Rig rig = await Rig.Start();
        PasskeySample phone = await RegisterPhone(rig);
        const string Path1 = "{\"claudePath\":\"/bin/sh\"}";

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"paths_only_on_machine\"}"),
            await Settings(rig, Signed(Path1, await SignSettings(rig, phone, Path1))));
        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"invalid_settings\",\"fields\":[]}"),
            await Settings(rig, "{\"pollMinutes\":9,\"faceId\":{}}"));
        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"invalid_settings\",\"fields\":[]}"),
            await Settings(rig, Signed("{\"enabled\":false}" + new string(' ', SettingsCommand.MaxBodyBytes),
                await SignSettings(rig, phone, "{}"))));
        Assert.Equal(0, Devices(rig, "remove", "iPhone"));
        Assert.Equal((HttpStatusCode.Conflict, NoDevice), await Settings(rig, "{\"enabled\":false}"));
    }

    /// <summary>AC-10: no request to the settings route sets the marker of "Turn all off".</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("body")]
    [InlineData("query")]
    [InlineData("header")]
    public async Task TheMarkerOfTurnAllOff_CantBeSentByAClient(string where)
    {
        using Rig rig = await Rig.Start(enabled: true);
        await RegisterPhone(rig);
        using HttpRequestMessage request = new(HttpMethod.Post,
            PrWatchApp.SettingsRoute + (where == "query" ? "?allOff=true" : ""));
        request.Content = JsonBody(where == "body" ? "{\"enabled\":false,\"allOff\":true}" : "{\"enabled\":false}");
        if (where == "header")
        {
            request.Headers.Add("allOff", "true");
        }

        using HttpResponseMessage response = await rig.Client.SendAsync(request);

        Assert.False(response.IsSuccessStatusCode);
        Assert.True((bool)JsonNode.Parse(await rig.Client.GetStringAsync(PrWatchApp.SettingsRoute))!["enabled"]!);
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static string RequestFile(Rig rig)
    {
        return Path.Combine(rig.Root, "factory", "prs", "Alpha-7", "request.json");
    }

    private static StringContent JsonBody(string body)
    {
        return new StringContent(body, System.Text.Encoding.UTF8, "application/json");
    }

    private static async Task<bool> NeedsFaceId(Rig rig)
    {
        return (bool)JsonNode.Parse(await rig.Client.GetStringAsync(PrWatchApp.PrsRoute))!["faceId"]!;
    }

    private static async Task<bool> SettingsNeedFaceId(Rig rig)
    {
        return (bool)JsonNode.Parse(await rig.Client.GetStringAsync(PrWatchApp.PrsRoute))!["settingsFaceId"]!;
    }

    private static async Task<(HttpStatusCode Status, string Body)> Settings(Rig rig, string body)
    {
        using HttpResponseMessage response = await rig.Client.PostAsync(PrWatchApp.SettingsRoute, JsonBody(body));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static string Signed(string change, JsonObject faceId)
    {
        return new JsonObject { ["change"] = change, ["faceId"] = faceId.DeepClone() }.ToJsonString();
    }

    private static async Task<JsonObject> SignSettings(Rig rig, PasskeySample phone, string change)
    {
        (HttpStatusCode status, string body) = await Challenge(rig);
        Assert.True(status == HttpStatusCode.OK, body);
        JsonNode asked = JsonNode.Parse(body)!;
        string challenge = (string)asked["challenge"]!;
        return phone.FaceId(challenge, PasskeyRules.SettingsHash(System.Text.Encoding.UTF8.GetBytes(change),
            (Guid)asked["machine"]!, challenge));
    }

    private static async Task<(HttpStatusCode Status, string Body)> Challenge(Rig rig)
    {
        using HttpResponseMessage response = await rig.Client.PostAsync(PrWatchApp.ChallengeRoute, JsonBody(""));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The command <c>devices</c> on the machine, answered with yes.</summary>
    private static int Devices(Rig rig, params string[] words)
    {
        return new DevicesCommand(new ScriptedInput("y"), new StringWriter(), rig.Factory.Clock, HostSystem.Mac)
            .Run([DevicesCommand.Name, .. words, "--TokenFile", rig.Factory.TokenFile]);
    }

    private static async Task<PasskeySample> RegisterPhone(Rig rig)
    {
        Assert.Equal(0, Devices(rig, "address", PasskeySample.Address));
        return await Register(rig);
    }

    /// <summary>The registration: Register on the page, then the yes on the machine.</summary>
    private static async Task<PasskeySample> Register(Rig rig)
    {
        using HttpResponseMessage start = await rig.Client.PostAsync(PrWatchApp.StartDeviceRoute, JsonBody("{}"));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        JsonNode challenge = JsonNode.Parse(await start.Content.ReadAsStringAsync())!;
        PasskeySample phone = new((string)challenge["challenge"]!);
        using HttpResponseMessage answer = await rig.Client.PostAsync(
            PrWatchApp.RegisterDeviceRoute, JsonBody(phone.Body().ToJsonString()));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.Equal(0, Devices(rig, "confirm"));
        return phone;
    }

    private static async Task<JsonObject> Sign(Rig rig, PasskeySample phone, string action, bool consent)
    {
        (HttpStatusCode status, string body) = await Challenge(rig);
        Assert.True(status == HttpStatusCode.OK, body);
        JsonNode asked = JsonNode.Parse(body)!;
        string challenge = (string)asked["challenge"]!;
        PrRequest request = new(RootKinds.Claude, action, "Alpha", 7, Sha, consent);
        return phone.FaceId(challenge, PasskeyRules.TapHash(request, (Guid)asked["machine"]!, challenge));
    }

    private static async Task<(HttpStatusCode Status, string Body)> Tap(Rig rig, string action, bool consent,
        JsonObject? faceId)
    {
        JsonObject body = new()
        {
            ["root"] = RootKinds.Claude,
            ["project"] = "Alpha",
            ["number"] = 7,
            ["headSha"] = Sha,
        };
        if (action == PrActions.Review)
        {
            body["consent"] = consent;
        }

        if (faceId is not null)
        {
            body["faceId"] = faceId.DeepClone();
        }

        using HttpResponseMessage response = await rig.Post(action, body.ToJsonString());
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}
