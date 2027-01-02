using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>The Face ID section of Settings (job 1113), on the stand-in of the browser with a stand-in for its
/// passkeys.</summary>
public sealed partial class UpdatesWebAppTests
{
    /// <summary>The page at an address with passkeys; <c>made</c> holds the options of each <c>create</c>, whose answer
    /// is <c>passkey()</c>. <c>until</c> waits for a state of the page, as the hash for the code takes its own time; 60
    /// s of the real clock bound it, since the page's own is a stand-in.</summary>
    private const string Phone = """
        globalThis.location = { origin: Page, hostname: "mac.example.ts.net" };
        globalThis.PublicKeyCredential = class {};
        const made = [];
        const bytes = (text) => Uint8Array.from(Buffer.from(text, "base64")).buffer;
        let passkey = async () => ({ rawId: bytes("_-8BAgM"), response: {
          getPublicKey: () => bytes("MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE"), getPublicKeyAlgorithm: () => -7,
          getAuthenticatorData: () => bytes("AQID"), clientDataJSON: bytes("e30=") } });
        navigator.credentials = { create: (options) => { made.push(options.publicKey); return passkey(); } };
        const until = async (what, ready) => {
          const end = process.hrtime.bigint() + 60_000_000_000n;
          while (process.hrtime.bigint() < end) {
            if (ready()) { return; }
            await settle();
          }
          throw new Error("Never came: " + what + "; the section shows " + shown($("devices")));
        };
        const open = async () => {
          $("settings").open = true;
          $("settings").fire("toggle");
          await until("the devices", () => shown($("devices-list")) !== "" && !shown($("devices-list")).includes("Loading"));
        };
        const start = async (label) => {
          await click(button($("devices-list"), label));
          await until("the name field", () => !$("device-form").hidden || shown($("device-error")) !== "");
        };
        const proceed = async (name) => {
          $("device-name").value = name;
          await use($("device-form"), "submit");
          await until("an answer", () => shown($("device-note")).includes("Code for") || shown($("device-error")) !== "");
        };
        const listed = (name, current) => ({ name, registeredAt: "2026-12-27T08:00:00Z", current });

        """;

    /// <summary>AC-1, AC-12: the code is made from the page's own values (<see cref="CodeSample"/>), and the page says
    /// when the device is listed.</summary>
    [Fact]
    public async Task ADevice_IsRegisteredInTwoTaps_AndItsCodeIsShown()
    {
        JsonElement seen = await OnThePage(Phone + One, """
            await loaded();
            const seen = { before: calls.filter(call => call.path.startsWith("/api/devices")).length };
            fleet[0].registered = ["AwQF"];
            await open();
            seen.row = shown($("devices-list"));
            await start("Register this device");
            seen.none = made.length;
            const work = use($("device-form"), "submit");
            await work;
            await until("the code", () => shown($("device-note")).includes("Code for"));
            const options = made[0];
            seen.options = JSON.stringify({ ...options, challenge: Buffer.from(options.challenge).toString("base64url"),
              user: [options.user.id.length, options.user.name],
              excludeCredentials: options.excludeCredentials.map(one => Buffer.from(one.id).toString("base64url")) });
            seen.first = shown($("device-note"));
            await pass(5);
            await start("Register this device");
            await proceed("My iPhone");
            seen.users = Buffer.from(made[0].user.id).equals(Buffer.from(made[1].user.id));
            seen.code = shown($("device-note"));
            seen.time = shown($("device-time"));
            seen.sent = JSON.parse(calls.filter(call => call.path === "/api/devices/register?worker=" + Laptop)[1].body);
            await pass(65);
            seen.later = shown($("device-time"));
            fleet[0].devices = { ...fleet[0].devices, requestExpiresAt: null, devices: [listed("My iPhone", true)] };
            await pass(5);
            seen.done = shown($("device-note")) + shown($("device-time")) + shown($("device-error"));
            seen.listed = shown($("devices-list"));
            const asks = () => calls.filter(call => call.path.startsWith("/api/devices")).length;
            const asked = asks();
            await pass(20);
            seen.quiet = asks() - asked;
            seen.regions = writes.filter(write => write.id === "device-note" && write.text !== "").every(write => write.shown);
            return seen;
            """);

        Assert.Equal(0, seen.GetProperty("before").GetInt32());
        Assert.StartsWith("Not set up: no device is registered.|Register this device", Text(seen, "row"),
            StringComparison.Ordinal);
        Assert.Equal(0, seen.GetProperty("none").GetInt32());
        Assert.Equal("{\"rp\":{\"id\":\"mac.example.ts.net\",\"name\":\"PRWatch\"},\"user\":[32,\"PRWatch on Laptop\"],"
            + "\"challenge\":\"" + CodeSample.Challenge + "\",\"pubKeyCredParams\":[{\"type\":\"public-key\",\"alg\":-7}],"
            + "\"excludeCredentials\":[\"AwQF\"],\"authenticatorSelection\":{\"authenticatorAttachment\":\"platform\","
            + "\"residentKey\":\"required\",\"userVerification\":\"required\"},\"attestation\":\"none\",\"timeout\":300000}",
            Text(seen, "options"));
        Assert.StartsWith("Code for iPhone:|", Text(seen, "first"), StringComparison.Ordinal);
        Assert.False(seen.GetProperty("users").GetBoolean());
        Assert.StartsWith("Code for My iPhone:|" + CodeSample.Code[..4] + " " + CodeSample.Code[4..] + "|Run this",
            Text(seen, "code"), StringComparison.Ordinal);
        Assert.EndsWith("scripts/launch-agent.sh devices confirm", Text(seen, "code"), StringComparison.Ordinal);
        Assert.Equal("Time left: 5:00", Text(seen, "time"));
        JsonElement sent = seen.GetProperty("sent");
        Assert.Equal(CodeSample.CredentialId, Text(sent, "credentialId"));
        Assert.Equal(CodeSample.PublicKey, Text(sent, "publicKey"));
        Assert.Equal(["name", "credentialId", "publicKey", "algorithm", "authenticatorData", "clientDataJson"],
            sent.EnumerateObject().Select(property => property.Name));
        Assert.Equal("Time left: 3:55", Text(seen, "later"));
        Assert.Equal("My iPhone is registered.", Text(seen, "done"));
        Assert.StartsWith("Set up:|My iPhone, registered ", Text(seen, "listed"), StringComparison.Ordinal);
        // At most the page's own refresh every 30 s, no more the question every 5 s.
        Assert.InRange(seen.GetProperty("quiet").GetInt32(), 0, 1);
        Assert.True(seen.GetProperty("regions").GetBoolean());
    }

    /// <summary>AC-4, AC-10, AC-12, AC-15: each state of a machine's row.</summary>
    [Fact]
    public async Task EachMachine_HasItsOwnRow()
    {
        JsonElement seen = await OnThePage(Phone + """
            const state = (more) => ({ devices: { address: Page, unreadable: false, devices: [], requestExpiresAt: null, ...more } });
            const id = (digit) => digit.repeat(64);
            fleet = [
              machine(id("1"), "Set", "A", state({ devices: [listed("iPhone", true), listed("Old", false)] })),
              machine(id("2"), "None", "A"),
              machine(id("3"), "Moved", "A", state({ devices: [listed("iPhone", false)] })),
              machine(id("4"), "Broken", "A", state({ unreadable: true })),
              machine(id("5"), "NoData", "A", { hasState: false, connected: false }),
              machine(id("6"), "Windows", "A", { refuse: { "GET /api/devices": [409, "not_on_windows"] } }),
              machine(id("7"), "Homeless", "A", state({ address: null, devices: [listed("iPhone", false)] })),
              machine(id("8"), "Markup", "A", state({ devices: [listed("<img src=x>", true)] })),
              machine(id("9"), "Odd", "A", state({ address: "https://" + "x".repeat(300), devices: [listed("iPhone", false)] })),
            ];
            """, """
            await loaded();
            await open();
            const rows = $("devices-list").children;
            return { rows: rows.map(shown), images: $("devices").querySelectorAll("img").length,
              warned: rows.map(row => row.querySelectorAll(".warn").length).join(""),
              command: shown(rows[6].querySelector(".path-command")) };
            """);

        string[] rows = Lines(seen, "rows");
        Assert.Matches("^Set\\|Set up:\\|iPhone, registered [^|]+\\|Old, registered [^|]+, "
            + "for another address: register it again"
            + "\\|Register this device on Set$", rows[0]);
        Assert.Equal("None|Not set up: no device is registered.|Register this device on None", rows[1]);
        Assert.StartsWith("Moved|Not set up: a device is registered only for another address of the page. Register it again.|",
            rows[2], StringComparison.Ordinal);
        Assert.EndsWith("Register this device on Moved", rows[2], StringComparison.Ordinal);
        Assert.StartsWith("Broken|This machine can't read its list of devices", rows[3], StringComparison.Ordinal);
        Assert.Equal("NoData|No data until a worker connects.", rows[4]);
        Assert.Equal("Windows|Face ID doesn't work on Windows yet.", rows[5]);
        // Without an address nothing says to register again: setting the old address is enough.
        Assert.Equal("scripts/launch-agent.sh devices address <address>", Text(seen, "command"));
        Assert.Matches("^Homeless\\|Not set up: the devices below count only while [^|]+\\|iPhone, registered [^|,]+(, [^|,]+)?\\|"
            + "This machine doesn't know the page's address. To set it, for example to https://mac.example.ts.net:8443, "
            + "run this command in PRWatch's repo folder on the worker's machine:\\|", rows[6]);
        Assert.DoesNotContain("egister it again", rows[6], StringComparison.Ordinal);
        Assert.Equal(rows[6].Replace("Homeless", "Odd", StringComparison.Ordinal), rows[8]);
        Assert.Equal("000100000", Text(seen, "warned"));
        Assert.All((string[])[.. rows[3..7], rows[8]],
            row => Assert.DoesNotContain("Register this device", row, StringComparison.Ordinal));
        Assert.Equal(0, seen.GetProperty("images").GetInt32());
    }

    /// <summary>AC-4, AC-13: no button at 127.0.0.1, at another address or without passkeys.</summary>
    [Theory]
    [InlineData("location = { origin: 'http://127.0.0.1:8101', hostname: '127.0.0.1' };", "https://mac.example.ts.net:8443")]
    [InlineData("location = { origin: 'https://mac.example.ts.net', hostname: 'mac.example.ts.net' };",
        "https://mac.example.ts.net:8443")]
    [InlineData("delete globalThis.PublicKeyCredential;", "This browser can't make passkeys.")]
    public async Task WhereNothingCanBeRegistered_ThereIsNoButton(string place, string text)
    {
        JsonElement seen = await OnThePage(Phone + One + place, """
            await loaded();
            await open();
            return { row: shown($("devices-list")), buttons: $("devices-list").querySelectorAll("button").length,
              links: $("devices").querySelectorAll("a").length, section: shown($("devices")) };
            """);

        Assert.Contains(text, Text(seen, "row"), StringComparison.Ordinal);
        Assert.Equal(0, seen.GetProperty("buttons").GetInt32());
        Assert.Equal(0, seen.GetProperty("links").GetInt32());
        Assert.Contains("only on a page server you trust", Text(seen, "section"), StringComparison.Ordinal);
        Assert.Contains("all your Apple devices", Text(seen, "section"), StringComparison.Ordinal);
    }

    /// <summary>AC-12: a cancelled Face ID keeps the challenge for another try; a known passkey ends it.</summary>
    [Fact]
    public async Task AFailedFaceId_SaysWhy()
    {
        JsonElement seen = await OnThePage(Phone + One, """
            await loaded();
            await open();
            const seen = {};
            const good = passkey;
            const fail = (name) => async () => { throw Object.assign(new Error("no"), { name }); };
            await start("Register this device");
            passkey = fail("NotAllowedError");
            await proceed("iPhone");
            seen.cancelled = shown($("device-error"));
            passkey = good;
            await proceed(" iPhone");
            seen.name = shown($("device-error"));
            seen.created = made.length;
            await proceed("iPhone");
            seen.again = shown($("device-error")) + shown($("device-note"));
            seen.starts = posts().filter(post => post.startsWith("/api/devices/start")).length;
            await start("Register this device");
            passkey = fail("InvalidStateError");
            await proceed("iPhone");
            seen.known = shown($("device-error"));
            seen.form = $("device-form").hidden;
            seen.registers = posts().filter(post => post.startsWith("/api/devices/register")).length;
            return seen;
            """);

        Assert.Equal("Not confirmed. Try again.", Text(seen, "cancelled"));
        Assert.StartsWith("Use 1 to 40 letters", Text(seen, "name"), StringComparison.Ordinal);
        Assert.Equal(1, seen.GetProperty("created").GetInt32());
        Assert.StartsWith("Code for iPhone:", Text(seen, "again"), StringComparison.Ordinal);
        Assert.Equal(1, seen.GetProperty("starts").GetInt32());
        Assert.Equal("This device's passkey is registered on this machine already.", Text(seen, "known"));
        Assert.True(seen.GetProperty("form").GetBoolean());
        Assert.Equal(1, seen.GetProperty("registers").GetInt32());
    }

    /// <summary>AC-8, AC-10: a name that the machine lists already is refused before Face ID, so no unused passkey is
    /// left behind; another name goes on with the same challenge.</summary>
    [Fact]
    public async Task ATakenName_IsRefusedBeforeFaceId()
    {
        JsonElement seen = await OnThePage(Phone + One, """
            await loaded();
            fleet[0].devices = { ...fleet[0].devices, devices: [listed("iPhone", false)] };
            await open();
            await start("Register this device");
            await proceed("IPHONE");
            const seen = { error: shown($("device-error")), made: made.length, form: $("device-form").hidden };
            await proceed("New iPhone");
            await until("the code", () => shown($("device-note")).includes("Code for"));
            seen.starts = posts().filter(post => post.startsWith("/api/devices/start")).length;
            seen.after = shown($("device-error"));
            return seen;
            """);

        Assert.StartsWith("A device with this name is registered already.", Text(seen, "error"), StringComparison.Ordinal);
        Assert.Contains("tap Continue with Face ID", Text(seen, "error"), StringComparison.Ordinal);
        Assert.Equal(0, seen.GetProperty("made").GetInt32());
        Assert.False(seen.GetProperty("form").GetBoolean());
        Assert.Equal(1, seen.GetProperty("starts").GetInt32());
        Assert.Equal("", Text(seen, "after"));
    }

    /// <summary>A machine's name of another form doesn't get into the passkey's name.</summary>
    [Fact]
    public async Task AnOddMachineName_StaysOutOfThePasskey()
    {
        JsonElement seen = await OnThePage(Phone + One, """
            await loaded();
            fleet[0].name = "x".repeat(41);
            await open();
            await start("Register this device");
            await proceed("iPhone");
            return { user: made[0].user.name };
            """);

        Assert.Equal("PRWatch", Text(seen, "user"));
    }

    /// <summary>AC-12: the code goes when the machine doesn't have the request any more, or after 5 minutes.</summary>
    [Theory]
    [InlineData("fleet[1].devices.requestExpiresAt = null; await pass(10);")]
    [InlineData("fleet[1].devices.requestExpiresAt = '2026-12-28T12:09:00Z'; await pass(10);")]
    [InlineData("await pass(300);")]
    public async Task ARegistrationThatEnds_TakesItsCodeAway(string end)
    {
        JsonElement seen = await OnThePage(Phone + Two, """
            await loaded();
            await open();
            await start("Register this device on Studio");
            const seen = { label: shown($("device-name-label")) };
            await proceed("iPhone");
            seen.code = shown($("device-note"));
            """ + "\n" + end + "\n" + """
            await until("the end", () => shown($("device-error")) !== "");
            seen.note = shown($("device-note")) + shown($("device-time"));
            seen.error = shown($("device-error"));
            seen.posts = posts().filter(post => post.startsWith("/api/devices")).map(post => post.split(" ")[0]);
            return seen;
            """);

        Assert.Equal("Name of this device on Studio", Text(seen, "label"));
        Assert.StartsWith("Code for iPhone on Studio:|", Text(seen, "code"), StringComparison.Ordinal);
        Assert.Equal("", Text(seen, "note"));
        Assert.StartsWith("This registration ended without a yes", Text(seen, "error"), StringComparison.Ordinal);
        Assert.Equal(["/api/devices/start?worker=studio", "/api/devices/register?worker=studio"], Lines(seen, "posts"));
    }

    /// <summary>The refusals of the machine as fixed texts; an unknown code or address shows none of its own
    /// words.</summary>
    [Theory]
    [InlineData("start", "409", "too_many_devices", "This machine has 20 devices")]
    [InlineData("start", "503", "worker_not_running", "Not sent: the review worker isn't connected.")]
    [InlineData("register", "409", "name_taken", "A device with this name is registered already.")]
    [InlineData("register", "409", "challenge_expired", "This registration is too old")]
    [InlineData("register", "400", "invalid_registration", "The machine refused this passkey.")]
    [InlineData("register", "500", "<b>new</b>", "Something went wrong. Try again.")]
    public async Task ARefusal_IsAFixedText(string step, string status, string code, string text)
    {
        JsonElement seen = await OnThePage(
            Phone + One + "fleet[0].refuse[\"POST /api/devices/" + step + "\"] = [" + status + ", \"" + code + "\"];", """
            await loaded();
            await open();
            await start("Register this device");
            if (shown($("device-error")) === "") { await proceed("iPhone"); }
            return { error: shown($("device-error")), note: shown($("device-note")), form: $("device-form").hidden };
            """);

        Assert.StartsWith(text, Text(seen, "error"), StringComparison.Ordinal);
        Assert.Equal("", Text(seen, "note"));
        Assert.True(seen.GetProperty("form").GetBoolean());
    }
}
