using System.Collections.Immutable;
using System.Net;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Registering a device for Face ID (job 1113): the page server and the worker in one host in memory, then the
/// command <c>devices</c> on the same data folder. The clock is a fake.</summary>
public sealed class DeviceRegistrationTests : IDisposable
{
    private const string Invalid = "{\"error\":\"invalid_registration\"}";

    private const string Expired = "{\"error\":\"challenge_expired\"}";

    private readonly PrWatchFactory factory = new();

    private HttpClient? client;

    public DeviceRegistrationTests()
    {
        factory.CreateDataFolder();
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(0, Command("y", "address", PasskeySample.Address).Exit);
        }
    }

    private string RequestFile => Path.Combine(factory.DataFolder, DeviceFiles.RequestFileName);

    private string AddressFile => Path.Combine(factory.DataFolder, DeviceFiles.AddressFileName);

    private string ListFile => Path.Combine(factory.DataFolder, DeviceFiles.ListFileName);

    public void Dispose()
    {
        client?.Dispose();
        factory.Dispose();
    }

    // --- the way through (AC-1, AC-2, AC-3) ----------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ADevice_IsStoredOnlyAfterTheYesOnTheMachine()
    {
        JsonNode start = await Start();
        Assert.Equal((PasskeySample.Address, PasskeySample.Host),
            ((string)start["address"]!, (string)start["host"]!));
        Assert.Empty(start["registered"]!.AsArray());
        PasskeySample passkey = new((string)start["challenge"]!);

        (HttpStatusCode status, string body) = await Register(passkey.Body());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(FakeClock.DefaultNow + TimeSpan.FromMinutes(5),
            (DateTimeOffset)JsonNode.Parse(body)!["requestExpiresAt"]!);
        Assert.False(File.Exists(ListFile));
        Assert.Equal(384, RemoteSamples.Mode(RequestFile));
        JsonNode waiting = await State();
        Assert.Empty(waiting["devices"]!.AsArray());
        Assert.NotNull(waiting["requestExpiresAt"]);

        // What the page works out from its own values.
        string code = PasskeyRules.Code(PasskeySample.Address, (string)start["challenge"]!,
            PasskeyRules.Text(passkey.CredentialId), passkey.PublicKey, "iPhone");
        (int exit, string shown) = Command("y", "confirm");

        Assert.Equal(0, exit);
        Assert.Contains(code[..4] + " " + code[4..], shown, StringComparison.Ordinal);
        Assert.False(File.Exists(RequestFile));
        Assert.Equal(384, RemoteSamples.Mode(ListFile));
        JsonNode state = await State();
        JsonNode device = Assert.Single(state["devices"]!.AsArray())!;
        Assert.Equal(("iPhone", true), ((string)device["name"]!, (bool)device["current"]!));
        Assert.Null(state["requestExpiresAt"]);
        Assert.Equal([PasskeyRules.Text(passkey.CredentialId)],
            (await Start())["registered"]!.AsArray().Select(id => (string)id!));

        // Neither the passkey nor the yes counts twice.
        Assert.Equal((HttpStatusCode.Conflict, Expired), await Register(passkey.Body()));
        Assert.Equal(1, Command("y", "confirm").Exit);
        Assert.Single(new DeviceFiles(factory.DataFolder, factory.Clock).ReadList()!);
        Assert.Equal(0, Command("", "remove", "IPHONE").Exit);
        Assert.Empty((await State())["devices"]!.AsArray());
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ADeclinedDevice_IsNotStored_AndItsRequestIsGone()
    {
        await Register(new PasskeySample(await Challenge()).Body());

        Assert.Equal(1, Command("n", "confirm").Exit);

        Assert.False(File.Exists(ListFile));
        Assert.False(File.Exists(RequestFile));
        Assert.Equal(1, Command("y", "confirm").Exit);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("before register")]
    [InlineData("before the command")]
    [InlineData("while it asks")]
    public async Task After5Minutes_NothingIsStored(string when)
    {
        PasskeySample passkey = new(await Challenge());
        factory.Clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        if (when == "before register")
        {
            factory.Clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal((HttpStatusCode.Conflict, Expired), await Register(passkey.Body()));
            Assert.False(File.Exists(RequestFile));
            return;
        }

        Assert.Equal(HttpStatusCode.OK, (await Register(passkey.Body())).Status);
        if (when == "before the command")
        {
            factory.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        (int exit, string shown) = Command(
            new ScriptedInput("y", () => factory.Clock.Advance(TimeSpan.FromSeconds(1))), "confirm");

        Assert.Equal(1, exit);
        Assert.Contains(when == "while it asks" ? DevicesCommand.GoneText : DevicesCommand.NoRequestText, shown,
            StringComparison.Ordinal);
        Assert.False(File.Exists(ListFile));
        Assert.Null((await State())["requestExpiresAt"]);
    }

    // --- the checks (AC-5) ---------------------------------------------------------------------------

    /// <summary>One wrong part each; the same challenge then doesn't work with a good passkey either.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("type")]
    [InlineData("origin without the port")]
    [InlineData("other origin")]
    [InlineData("cross origin")]
    [InlineData("cross origin as text")]
    [InlineData("doubled type")]
    [InlineData("client data no object")]
    [InlineData("client data no JSON")]
    [InlineData("other host")]
    [InlineData("user not present")]
    [InlineData("user not verified")]
    [InlineData("no credential in the data")]
    [InlineData("other credential ID")]
    [InlineData("short data")]
    [InlineData("algorithm")]
    [InlineData("key of another curve")]
    [InlineData("no key")]
    [InlineData("padded credential ID")]
    [InlineData("name")]
    [InlineData("missing field")]
    [InlineData("unknown field")]
    [InlineData("no body")]
    [InlineData("too long")]
    public async Task AWrongPart_IsRefused_AndUsesTheChallengeUp(string wrong)
    {
        string challenge = await Challenge();
        PasskeySample passkey = new(challenge);

        Assert.Equal((HttpStatusCode.BadRequest, Invalid),
            await Post(PrWatchApp.RegisterDeviceRoute, Spoiled(passkey, wrong)));

        Assert.False(File.Exists(RequestFile));
        // The page server itself refuses a body above the cap, so that one never reaches the worker.
        Assert.Equal(wrong == "too long" ? HttpStatusCode.OK : HttpStatusCode.Conflict,
            (await Register(new PasskeySample(challenge).Body())).Status);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task OnlyTheNewestChallenge_CountsAndOnlyOnce()
    {
        PasskeySample first = new(await Challenge());
        Assert.Equal((HttpStatusCode.Conflict, Expired),
            await Register(new PasskeySample(PasskeyRules.Text(new byte[32])).Body()));
        string older = await Challenge();
        string newest = await Challenge();
        Assert.NotEqual(older, newest);

        Assert.Equal((HttpStatusCode.Conflict, Expired), await Register(new PasskeySample(older).Body()));
        Assert.Equal((HttpStatusCode.Conflict, Expired), await Register(new PasskeySample(newest).Body()));
        Assert.Equal((HttpStatusCode.Conflict, Expired), await Register(first.Body()));
        Assert.False(File.Exists(RequestFile));
    }

    /// <summary>Counter 0 and the backup flags, set or not, are fine, and so is a missing <c>crossOrigin</c>.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(0x45, true)]
    [InlineData(0x5D, false)]
    public async Task ASyncedOrDeviceBoundPasskey_IsAccepted(byte flags, bool withoutCrossOrigin)
    {
        PasskeySample passkey = new(await Challenge()) { Flags = flags };
        if (withoutCrossOrigin)
        {
            passkey.Client.Remove("crossOrigin");
        }

        Assert.Equal(HttpStatusCode.OK, (await Register(passkey.Body())).Status);
    }

    /// <summary>The same values as in <see cref="UpdatesWebAppTests"/>, worked out apart from both programs.</summary>
    [Fact]
    public void TheCode_IsTheOneThePageShows()
    {
        Assert.Equal(CodeSample.Code, PasskeyRules.Code(PasskeySample.Address, CodeSample.Challenge,
            CodeSample.CredentialId, CodeSample.PublicKey, CodeSample.Name));
    }

    // --- the address (AC-6, AC-10) -------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WithoutAnAddress_NothingStarts()
    {
        File.Delete(AddressFile);
        // The page server's own setup isn't the worker's.
        factory.Settings["TailnetHost"] = PasskeySample.Host;
        factory.Settings["TailnetPort"] = "8443";

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"no_address\"}"),
            await Post(PrWatchApp.StartDeviceRoute, "{\"address\":\"https://evil.example\",\"host\":\"evil.example\"}"));
        Assert.Null((await State())["address"]);
        Assert.False(File.Exists(AddressFile));
    }

    /// <summary>The address of a page server elsewhere wins over the stored one, and an unusable entry leaves
    /// none.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheSetAddress_Wins_AndAnUnusableOneLeavesNone()
    {
        Assert.Equal(PasskeySample.Address, (string)(await State())["address"]!);
        PageAddress other = PageAddress.Read("https://other.example.ts.net")!;
        Assert.True(new RemoteFiles(factory.DataFolder).SaveTarget(other, "studio"));

        JsonNode start = await Start();
        Assert.Equal(("https://other.example.ts.net", "other.example.ts.net", "studio"),
            ((string)start["address"]!, (string)start["host"]!, (string)start["machine"]!));
        // A passkey for the stored address no longer fits.
        Assert.Equal((HttpStatusCode.BadRequest, Invalid),
            await Register(new PasskeySample((string)start["challenge"]!).Body()));

        File.WriteAllText(Path.Combine(factory.DataFolder, "page-address.json"), "{");
        Assert.Null((await State())["address"]);
        Assert.Equal(HttpStatusCode.Conflict, (await Post(PrWatchApp.StartDeviceRoute, "")).Status);
    }

    /// <summary>AC-20: the command changes the address of the running worker, whose devices stay.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ANewAddress_CountsAtTheNextCall_AndTheOldDevicesComeBackWithTheirs()
    {
        Save(new PasskeySample("AAEC").Device(FakeClock.DefaultNow));
        byte[] list = File.ReadAllBytes(ListFile);
        Assert.True((bool)(await State())["devices"]![0]!["current"]!);

        Assert.Equal(0, Command("y", "address", "https://new.example.ts.net").Exit);
        JsonNode moved = await State();
        Assert.Equal(("https://new.example.ts.net", false),
            ((string)moved["address"]!, (bool)moved["devices"]![0]!["current"]!));
        Assert.Equal("new.example.ts.net", (string)(await Start())["host"]!);

        Assert.Equal(0, Command("y", "address", "none").Exit);
        Assert.Null((await State())["address"]);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"no_address\"}"), await Post(PrWatchApp.StartDeviceRoute, ""));

        Assert.Equal(0, Command("y", "address", PasskeySample.Address).Exit);
        Assert.True((bool)(await State())["devices"]![0]!["current"]!);
        Assert.Equal(list, File.ReadAllBytes(ListFile));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AnAddressChangedAfterTheStart_LeavesNoRequest()
    {
        PasskeySample passkey = new(await Challenge());
        Assert.Equal(0, Command("y", "address", "https://new.example.ts.net").Exit);

        Assert.Equal((HttpStatusCode.BadRequest, Invalid), await Register(passkey.Body()));

        Assert.False(File.Exists(RequestFile));
    }

    /// <summary>The address changes after the passkey's checks began and before the lock is taken.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("https://new.example.ts.net", DeviceErrors.Invalid)]
    [InlineData("none", DeviceErrors.NoAddress)]
    public void AnAddressChangedDuringTheChecks_LeavesNoRequest(string address, string error)
    {
        HookedClock clock = new();
        DeviceRequests requests = new(factory.DataFolder, "mac", clock, DeviceRandom.Secure);
        PasskeySample passkey = new(requests.Answer(new DeviceCommand { Action = DeviceCommand.Start, Body = [] })
            .Challenge!.Challenge);
        int changed = -1;
        clock.OnRead = () => changed = Command("y", "address", address).Exit;

        DeviceAnswer answer = requests.Answer(new DeviceCommand
        {
            Action = DeviceCommand.Register,
            Body = Encoding.UTF8.GetBytes(passkey.Body().ToJsonString()),
        });

        Assert.Equal((0, error), (changed, answer.Error));
        Assert.False(File.Exists(RequestFile));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ADeviceForAnotherAddress_IsNotCurrent()
    {
        PasskeySample passkey = new("AAEC");
        Save(passkey.Device(FakeClock.DefaultNow, "https://old.example.ts.net"));

        JsonNode device = Assert.Single((await State())["devices"]!.AsArray())!;

        Assert.False((bool)device["current"]!);
    }

    // --- the list (AC-8, AC-9) -----------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ATakenNameOrPasskey_AndAFullList_AreRefused()
    {
        PasskeySample known = new("AAEC");
        Save(known.Device(FakeClock.DefaultNow));

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"name_taken\"}"),
            await Register(new PasskeySample(await Challenge(), "IPHONE").Body()));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"already_registered\"}"),
            await Register(new PasskeySample(await Challenge(), "iPad") { CredentialId = known.CredentialId }.Body()));
        PasskeySample last = new(await Challenge(), "last");
        Save([.. Enumerable.Range(1, 20).Select(number =>
            new PasskeySample("AAEC", "device " + number).Device(FakeClock.DefaultNow))]);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"too_many_devices\"}"), await Register(last.Body()));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"too_many_devices\"}"),
            await Post(PrWatchApp.StartDeviceRoute, ""));
        Assert.False(File.Exists(RequestFile));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AnUnreadableList_StopsEveryRegistration()
    {
        PasskeySample passkey = new(await Challenge());
        File.WriteAllText(ListFile, "{");
        RemoteSamples.SetMode(ListFile, 384);

        Assert.True((bool)(await State())["unreadable"]!);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"devices_unreadable\"}"), await Register(passkey.Body()));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"devices_unreadable\"}"),
            await Post(PrWatchApp.StartDeviceRoute, ""));
        Assert.Equal("{", File.ReadAllText(ListFile));
        Assert.False(File.Exists(RequestFile));
    }

    // --- the routes (AC-11, AC-15) -------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheRoutes_NeedTheToken_AndNoneRemoves()
    {
        Save(new PasskeySample("AAEC").Device(FakeClock.DefaultNow));
        byte[] before = File.ReadAllBytes(ListFile);
        using HttpClient bare = factory.CreateClient();
        foreach (string route in new[]
        {
            PrWatchApp.StartDeviceRoute, PrWatchApp.RegisterDeviceRoute, PrWatchApp.ChallengeRoute,
        })
        {
            using HttpResponseMessage refused = await bare.PostAsync(route, Json("{}"));
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }

        using HttpResponseMessage read = await bare.GetAsync(PrWatchApp.DevicesRoute);
        Assert.Equal(HttpStatusCode.Unauthorized, read.StatusCode);
        foreach (string action in new[] { "confirm", "remove", "Register", "" })
        {
            DeviceAnswer answer = await factory.Services.GetRequiredService<IWorkerLink>().RegisterDeviceAsync(
                new DeviceCommand { Action = action, Body = Encoding.UTF8.GetBytes("{\"name\":\"iPhone\"}") });
            Assert.Equal(DeviceErrors.Invalid, answer.Error);
        }

        client ??= factory.CreateTokenClient();
        using HttpResponseMessage deleted = await client.DeleteAsync(PrWatchApp.DevicesRoute);
        Assert.False(deleted.IsSuccessStatusCode);
        Assert.Equal(before, File.ReadAllBytes(ListFile));
    }

    [UnsupportedOSPlatform("windows")]
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task NoChallengeKeyOrCode_IsLogged()
    {
        RequestTests.CapturingLog log = new();
        factory.TestServices = services => services.AddSingleton<Microsoft.Extensions.Logging.ILoggerProvider>(log);
        PasskeySample passkey = new(await Challenge());

        Assert.Equal(HttpStatusCode.OK, (await Register(passkey.Body())).Status);
        await Register(passkey.Body());

        string code = passkey.Request(factory.Clock.GetUtcNow()).Code();
        string logged = string.Join('\n', log.Lines);
        foreach (string secret in new[]
            { (string)passkey.Client["challenge"]!, passkey.PublicKey, PasskeyRules.Text(passkey.CredentialId), code })
        {
            Assert.DoesNotContain(secret, logged, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task OnWindows_EveryRouteSaysSo()
    {
        factory.System = HostSystem.Windows;
        const string NotYet = "{\"error\":\"not_on_windows\"}";

        Assert.Equal((HttpStatusCode.Conflict, NotYet), await Post(PrWatchApp.StartDeviceRoute, ""));
        Assert.Equal((HttpStatusCode.Conflict, NotYet), await Post(PrWatchApp.RegisterDeviceRoute, "{}"));
        Assert.Equal((HttpStatusCode.Conflict, NotYet), await Post(PrWatchApp.ChallengeRoute, ""));
        client ??= factory.CreateTokenClient();
        using HttpResponseMessage read = await client.GetAsync(PrWatchApp.DevicesRoute);
        Assert.Equal((HttpStatusCode.Conflict, NotYet), (read.StatusCode, await read.Content.ReadAsStringAsync()));
    }

    /// <summary>AC-16: the trust warning is in the doc, and the doc in the index.</summary>
    [Fact]
    public void TheDoc_WarnsOfAnUntrustedPageServer_AndIsInTheIndex()
    {
        string doc = RepoFiles.Read("docs/face-id-devices.md");
        string rules = RepoFiles.Read("CLAUDE.md");

        Assert.Contains("Register a device only on a page server you trust.", doc, StringComparison.Ordinal);
        Assert.Contains("scripts/launch-agent.sh devices address <address>", doc, StringComparison.Ordinal);
        Assert.Contains("(docs/face-id-devices.md)", rules, StringComparison.Ordinal);
    }

    /// <summary>Job 1129, AC-16: the docs describe signed settings and what the page server alone can still do, and
    /// none says any more that settings don't ask for Face ID.</summary>
    [Fact]
    public void TheDocs_SayThatSettingsNeedFaceId_AndWhatTurnAllOffStillDoesWithout()
    {
        string doc = Flat("docs/face-id-devices.md");
        Assert.Contains("## Signed settings", doc, StringComparison.Ordinal);
        Assert.Contains("PRWatch settings 1", doc, StringComparison.Ordinal);
        Assert.Contains("The list above Save", doc, StringComparison.Ordinal);
        Assert.Contains("### Known limit until #157", doc, StringComparison.Ordinal);
        Assert.Contains("the mark is only the page server's word and protects nothing", doc, StringComparison.Ordinal);
        string[] files =
        [
            "README.md", "CLAUDE.md",
            .. Directory.GetFiles(Path.Combine(RepoFiles.Root, "docs"), "*.md")
                .Select(file => "docs/" + Path.GetFileName(file)),
        ];
        foreach (string file in files)
        {
            string text = Flat(file);
            foreach (string outdated in
                new[] { "#135", "turning a machine off, don't ask", "switched on on its own page" })
            {
                Assert.False(text.Contains(outdated, StringComparison.Ordinal), file + ": " + outdated);
            }
        }
    }

    /// <summary>Job 1118, AC-16: the doc has both ways to register again, and no doc says any more that nothing asks for
    /// Face ID or that a remote tap is refused.</summary>
    [Fact]
    public void TheDocs_SayWhenATapNeedsFaceId_AndHowToRegisterAgain()
    {
        string doc = Flat("docs/face-id-devices.md");
        Assert.Contains("After the last device was removed:** tap Register on the page, then run "
            + "`scripts/launch-agent.sh devices confirm` on the machine.", doc, StringComparison.Ordinal);
        Assert.Contains("When `devices.json` can't be used:** correct or delete the file by hand on the machine.", doc,
            StringComparison.Ordinal);
        Assert.Contains("open the Mac's own page at its Tailscale address too", doc, StringComparison.Ordinal);
        Assert.Contains("A tampered page could show one pull request and have another one signed", doc,
            StringComparison.Ordinal);
        foreach (string file in new[]
        {
            "README.md", "CLAUDE.md", "docs/face-id-devices.md", "docs/signed-requests.md", "docs/remote-worker.md",
            "docs/several-workers.md", "docs/worker-link.md", "docs/glossary.md",
        })
        {
            string text = Flat(file);
            foreach (string outdated in new[] { "remote_tap", "asks for Face ID yet", "#140", "can't prove yet" })
            {
                Assert.False(text.Contains(outdated, StringComparison.OrdinalIgnoreCase), file + ": " + outdated);
            }
        }
    }

    private static string Flat(string file)
    {
        return string.Join(' ', RepoFiles.Read(file).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static string Spoiled(PasskeySample passkey, string wrong)
    {
        switch (wrong)
        {
            case "type":
                passkey.Client["type"] = "webauthn.get";
                break;
            case "origin without the port":
                passkey.Client["origin"] = "https://" + PasskeySample.Host;
                break;
            case "other origin":
                passkey.Client["origin"] = "https://evil.example:8443";
                break;
            case "cross origin":
                passkey.Client["crossOrigin"] = true;
                break;
            case "cross origin as text":
                passkey.Client["crossOrigin"] = "false";
                break;
            case "other host":
                passkey.RpId = "evil.example";
                break;
            case "user not present":
                passkey.Flags = 0x5C;
                break;
            case "user not verified":
                passkey.Flags = 0x59;
                break;
            case "no credential in the data":
                passkey.Flags = 0x1D;
                break;
            case "name":
                passkey.Name = "<b>iPhone</b>";
                break;
            case "no body":
                return "";
        }

        JsonObject body = passkey.Body();
        switch (wrong)
        {
            case "doubled type":
                body["clientDataJson"] = Client("{\"type\":\"webauthn.create\"," + passkey.Client.ToJsonString()[1..]);
                break;
            case "client data no object":
                body["clientDataJson"] = Client("[]");
                break;
            case "client data no JSON":
                body["clientDataJson"] = Client("{");
                break;
            case "other credential ID":
                body["credentialId"] = PasskeyRules.Text(new byte[20]);
                break;
            case "short data":
                body["authenticatorData"] = PasskeyRules.Text(
                    PasskeyRules.Bytes((string)body["authenticatorData"]!)![..60]);
                break;
            case "algorithm":
                body["algorithm"] = -257;
                break;
            case "key of another curve":
                using (System.Security.Cryptography.ECDsa key = System.Security.Cryptography.ECDsa.Create(
                    System.Security.Cryptography.ECCurve.NamedCurves.nistP384))
                {
                    body["publicKey"] = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
                }

                break;
            case "no key":
                body["publicKey"] = "";
                break;
            case "padded credential ID":
                body["credentialId"] = (string)body["credentialId"]! + "=";
                break;
            case "missing field":
                body.Remove("algorithm");
                break;
            case "unknown field":
                body["address"] = "https://evil.example";
                break;
            case "too long":
                return body.ToJsonString() + new string(' ', DeviceCommand.MaxBodyBytes);
        }

        return body.ToJsonString();
    }

    private static string Client(string text)
    {
        return PasskeyRules.Text(Encoding.UTF8.GetBytes(text));
    }

    private static StringContent Json(string body)
    {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    private void Save(params ImmutableArray<Device> devices)
    {
        Assert.True(new DeviceFiles(factory.DataFolder, factory.Clock).SaveList(devices));
    }

    private async Task<JsonNode> Start()
    {
        (HttpStatusCode status, string body) = await Post(PrWatchApp.StartDeviceRoute, "{}");
        Assert.Equal(HttpStatusCode.OK, status);
        return JsonNode.Parse(body)!;
    }

    private async Task<string> Challenge()
    {
        return (string)(await Start())["challenge"]!;
    }

    private Task<(HttpStatusCode Status, string Body)> Register(JsonObject body)
    {
        return Post(PrWatchApp.RegisterDeviceRoute, body.ToJsonString());
    }

    private async Task<JsonNode> State()
    {
        client ??= factory.CreateTokenClient();
        return JsonNode.Parse(await client.GetStringAsync(PrWatchApp.DevicesRoute))!;
    }

    private async Task<(HttpStatusCode Status, string Body)> Post(string route, string body)
    {
        client ??= factory.CreateTokenClient();
        using HttpResponseMessage response = await client.PostAsync(route, Json(body));
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private (int Exit, string Shown) Command(string answer, params string[] words)
    {
        return Command(new ScriptedInput(answer), words);
    }

    private (int Exit, string Shown) Command(ScriptedInput input, params string[] words)
    {
        StringWriter output = new();
        int exit = new DevicesCommand(input, output, factory.Clock, HostSystem.Mac)
            .Run([DevicesCommand.Name, .. words, "--TokenFile", factory.TokenFile]);
        return (exit, output.ToString());
    }
}

/// <summary>A clock that stands still and runs <see cref="OnRead"/> once, at the next read.</summary>
internal sealed class HookedClock : TimeProvider
{
    public Action? OnRead { get; set; }

    public override DateTimeOffset GetUtcNow()
    {
        Action? hook = OnRead;
        OnRead = null;
        hook?.Invoke();
        return FakeClock.DefaultNow;
    }
}

/// <summary>A registration whose code was worked out apart from the page and the worker.</summary>
internal static class CodeSample
{
    public const string Challenge = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    public const string CredentialId = "_-8BAgM";

    /// <summary>Only the start of a key, which is enough for the code.</summary>
    public const string PublicKey = "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE";

    public const string Name = "My iPhone";

    public const string Code = "66131129";
}

/// <summary>The user's one line (<c>null</c> for the end of the input), after what happens while the command waits for
/// it.</summary>
internal sealed class ScriptedInput : TextReader
{
    private readonly string? line;

    private readonly Action? meanwhile;

    public ScriptedInput(string? line, Action? meanwhile = null)
    {
        this.line = line;
        this.meanwhile = meanwhile;
    }

    public override string? ReadLine()
    {
        meanwhile?.Invoke();
        return line;
    }
}
