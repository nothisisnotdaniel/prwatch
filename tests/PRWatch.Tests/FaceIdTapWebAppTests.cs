using System.Text.Json;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Taps confirmed with Face ID on the page (job 1118, AC-12 and AC-13): <c>app.js</c> on the stand-in page with a
/// fake <c>navigator.credentials</c>.</summary>
public sealed partial class UpdatesWebAppTests
{
    /// <summary>A phone at the page's address whose passkey answers <c>sign</c>; <c>ended</c> waits until the tap was
    /// answered: sent, or with a text in the machine's error region.</summary>
    private const string Signer = """
        globalThis.location = { origin: Page, hostname: "mac.example.ts.net" };
        globalThis.PublicKeyCredential = class {};
        const asked = [];
        const bytes = (text) => Uint8Array.from(Buffer.from(text, "base64")).buffer;
        const text64 = (data) => Buffer.from(data).toString("base64url");
        const signature = { rawId: bytes("AwQF"), response: { authenticatorData: bytes("AQID"),
          clientDataJSON: bytes("e30="), signature: bytes("MEUCIQ==") } };
        let sign = async () => signature;
        navigator.credentials = { get: (options) => { asked.push(options.publicKey); return sign(); } };
        const failing = (name) => async () => { throw Object.assign(new Error("no"), { name }); };
        const until = async (what, ready) => {
          const end = process.hrtime.bigint() + 60_000_000_000n;
          while (process.hrtime.bigint() < end) {
            if (ready()) { return; }
            await settle();
          }
          throw new Error("Never came: " + what + "; the page shows " + shown(document.body));
        };
        const taps = () => posts().filter(post => !post.startsWith("/api/prs/challenge"));
        const errors = () => document.querySelectorAll(".error").map(shown).filter(text => text !== "");
        const actions = () => document.querySelectorAll(".pr-actions").flatMap(bar => bar.querySelectorAll("button"));
        const ended = () => until("the end of the tap", () => (taps().length > 0 || errors().length > 0)
          && actions().length > 0 && actions().every(one => !one.disabled));

        """;

    private const string SignedOne = Signer + One + "fleet[0].answer = { faceId: true };";

    /// <summary>One tap is enough for all four; what is signed is the tapped row, and the vector is the one that
    /// <c>FaceIdTapTests</c> checks in C#.</summary>
    [Theory]
    [InlineData("merge", false, "Merge", "/api/prs/merge")]
    [InlineData("merge", true, "Merge release", "/api/prs/merge")]
    [InlineData("consent", false, "", "/api/prs/review")]
    [InlineData("review", false, "Review", "/api/prs/review")]
    [InlineData("cancel", false, "", "/api/prs/cancel")]
    public async Task ATap_AsksForFaceIdAtOnce_AndSendsItsSignature(string action, bool release, string label,
        string route)
    {
        JsonElement seen = await OnThePage(SignedOne
            + "fleet[0].prs = [pull(\"Anvil\", { actions: [\"" + action + "\"], release: " + (release ? "true" : "false")
            + " })];", """
            await loaded();
            const label = actions()[0].textContent;
            await click(actions()[0]);
            await ended();
            const call = calls.filter(one => one.method === "POST" && !one.path.startsWith("/api/prs/challenge"))[0];
            const options = asked[0];
            return { label, count: taps().length + " " + asked.length, path: call.path, body: call.body,
              signed: text64(options.challenge), options: [options.rpId, options.userVerification,
                ...options.allowCredentials.map(one => one.type + " " + text64(one.id))],
              again: shown(document.body).includes("Tap again") ? "yes" : "no", errors: errors() };
            """);

        Assert.StartsWith(label, Text(seen, "label"), StringComparison.Ordinal);
        Assert.Equal("1 1", Text(seen, "count"));
        Assert.StartsWith(route, Text(seen, "path"), StringComparison.Ordinal);
        Assert.Equal("no", Text(seen, "again"));
        Assert.Empty(Lines(seen, "errors"));
        Assert.Equal(["mac.example.ts.net", "required", "public-key AwQF"], Lines(seen, "options"));
        using JsonDocument body = JsonDocument.Parse(Text(seen, "body"));
        Assert.Equal(["root", "project", "number", "headSha"],
            body.RootElement.EnumerateObject().Select(one => one.Name).Take(4));
        JsonElement faceId = body.RootElement.GetProperty("faceId");
        Assert.Equal(
            ["challenge " + CodeSample.Challenge, "credentialId AwQF", "authenticatorData AQID", "clientDataJson e30",
                "signature MEUCIQ"],
            faceId.EnumerateObject().Select(one => one.Name + " " + one.Value.GetString()));
        PrRequest request = new(RootKinds.Claude, action == "consent" ? PrActions.Review : action, "Anvil", 7,
            TapSample.Head, Consent: action == "consent");
        string hash = PasskeyRules.Text(
            PasskeyRules.TapHash(request, new Guid(TapSample.Machine), CodeSample.Challenge));
        Assert.Equal(hash, Text(seen, "signed"));
        if (action == "merge")
        {
            Assert.Equal(TapSample.MergeHash, Text(seen, "signed"));
        }
    }

    /// <summary>Without <c>faceId</c> in the answer a Merge keeps its second tap and asks for nothing (AC-8).</summary>
    [Fact]
    public async Task WithoutFaceId_AMergeKeepsItsSecondTap()
    {
        JsonElement seen = await OnThePage(Signer + One, """
            await loaded();
            await click(button($("home"), "Merge"));
            const first = { label: actions().map(one => one.textContent), taps: posts() };
            await click(button($("home"), "Tap again"));
            await until("the merge", () => taps().length > 0);
            return { label: first.label, first: first.taps, taps: posts(), asked: asked.length + "" };
            """);

        Assert.Contains(Lines(seen, "label"), text => text.StartsWith("Tap again to merge", StringComparison.Ordinal));
        Assert.Empty(Lines(seen, "first"));
        Assert.DoesNotContain("faceId", Assert.Single(Lines(seen, "taps")), StringComparison.Ordinal);
        Assert.Equal("0", Text(seen, "asked"));
    }

    /// <summary>While the prompt is open every other button is off, also in the rows a refresh draws.</summary>
    [Fact]
    public async Task WhileOneTapIsConfirmed_NoOtherStarts_AlsoAfterARefresh()
    {
        JsonElement seen = await OnThePage(Signer + Two + "fleet.forEach(one => { one.answer = { faceId: true }; });", """
            await loaded();
            let answer;
            sign = () => new Promise(done => { answer = () => done(signature); });
            const off = () => actions().filter(one => one.disabled).length + " of " + actions().length;
            const before = off();
            const old = actions()[0];
            await click(old);
            await until("the prompt", () => asked.length > 0);
            const during = off();
            await pass(120);
            await until("new rows", () => actions().length > 0 && !old.isConnected);
            const redrawn = off();
            actions().forEach(one => one.fire("click"));
            await settle();
            const prompts = asked.length + " " + taps().length;
            answer();
            await ended();
            return { states: [before, during, redrawn, prompts, off()], taps: taps().length + "" };
            """);

        Assert.Equal(["0 of 4", "4 of 4", "4 of 4", "1 0", "0 of 4"], Lines(seen, "states"));
        Assert.Equal("1", Text(seen, "taps"));
    }

    /// <summary>Nothing is sent, and the machine's own error region says so, never that a tap may have counted.</summary>
    [Theory]
    [InlineData("sign = failing(\"NotAllowedError\");", "wasn't confirmed with Face ID or Touch ID")]
    [InlineData("sign = failing(\"SecurityError\");", "couldn't confirm the tap")]
    [InlineData("location.origin = \"http://127.0.0.1:5055\";",
        "open this page at https://mac.example.ts.net:8443")]
    [InlineData("delete globalThis.PublicKeyCredential;", "Open the page in Safari")]
    [InlineData("fleet[1].devices.address = \"javascript:alert(1)\";", "couldn't confirm the tap")]
    [InlineData("fleet[1].refuse[\"POST /api/prs/challenge\"] = [504, \"worker_no_answer\"];", "didn't answer. Tap again.")]
    [InlineData("const real = fetch; globalThis.fetch = async (path, options) => { if (path.startsWith("
        + "\"/api/prs/challenge\")) { throw new TypeError(\"offline\"); } return real(path, options); };",
        "Can't reach PRWatch.")]
    public async Task ATapThatIsNotConfirmed_SendsNothing_AndSaysSo(string change, string text)
    {
        JsonElement seen = await OnThePage(Signer + Two + "fleet.forEach(one => { one.answer = { faceId: true }; });",
            "await loaded();\n" + change + """

            await click(button(blocks()[1], "Merge"));
            await until("a text", () => errors().length > 0);
            await ended();
            return { taps: taps(), errors: errors(), own: inside(blocks()[1], "error") ? "yes" : "no",
              block: shown(blocks()[1]), other: shown(blocks()[0]) };
            """);

        Assert.Empty(Lines(seen, "taps"));
        string error = Assert.Single(Lines(seen, "errors"));
        Assert.Contains(text, error, StringComparison.Ordinal);
        Assert.Contains(error, Text(seen, "block"), StringComparison.Ordinal);
        Assert.DoesNotContain(error, Text(seen, "other"), StringComparison.Ordinal);
        Assert.DoesNotContain("Check the pull request", error, StringComparison.Ordinal);
    }

    /// <summary>AC-13: each code of the challenge route and of the tap has its fixed text.</summary>
    [Theory]
    [InlineData(RequestErrors.DevicesUnreadable, true, "Correct or delete that file there, then register your devices again")]
    [InlineData(RequestErrors.NoAddress, true, "devices address <address>")]
    [InlineData(RequestErrors.NoDevice, true, "Open Settings, tap Register under \"Face ID\", then run "
        + "`scripts/launch-agent.sh devices confirm`")]
    [InlineData(RequestErrors.MachineIdUnusable, true, "machine-id")]
    [InlineData(RequestErrors.FaceIdRequired, false, "need Face ID or Touch ID")]
    [InlineData(RequestErrors.FaceIdExpired, false, "too old or used already")]
    [InlineData(RequestErrors.FaceIdRefused, false, "didn't accept this confirmation")]
    public async Task ARefusal_HasItsFixedText(string code, bool atTheChallenge, string text)
    {
        JsonElement seen = await OnThePage(SignedOne, "fleet[0].refuse[\"POST /api/prs/"
            + (atTheChallenge ? "challenge" : "merge") + "\"] = [409, \"" + code + "\"];" + """

            await loaded();
            await click(button($("home"), "Merge"));
            await until("a text", () => errors().length > 0);
            await ended();
            return { errors: errors(), prompts: asked.length + "" };
            """);

        string error = Assert.Single(Lines(seen, "errors"));
        Assert.StartsWith("Not sent: ", error, StringComparison.Ordinal);
        Assert.Contains(text, error, StringComparison.Ordinal);
        Assert.Equal(atTheChallenge ? "0" : "1", Text(seen, "prompts"));
    }
}
