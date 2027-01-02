using System.Text.Json;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Settings changes on the page (job 1129): the list above Save, and Save and the switches confirmed with Face
/// ID, on the stand-in page with the fake <c>navigator.credentials</c> of <see cref="Signer"/>.</summary>
public sealed partial class UpdatesWebAppTests
{
    /// <summary>What the tests of settings do: read the list, save, and wait until the change was answered or refused
    /// and the page is free again.</summary>
    private const string SettingsSteps = Signer + """
        const list = () => $("settings-changes-list").children.map(shown);
        const save = () => use($("settings-form"), "submit");
        const free = () => until("the end of the change", () => !$("settings-save").disabled);
        const sent = () => calls.filter(one => one.method === "POST" && one.path.startsWith("/api/settings"));
        const controls = () => [$("all-off-button"), $("settings-machine"), ...["input", "select", "button"].flatMap(tag =>
          $("settings-form").querySelectorAll(tag)), ...actions(), ...blocks().map(one => inside(one, "switch"))];

        """;

    private const string SignsSettings = "fleet.forEach(one => { one.answer = { faceId: true, settingsFaceId: true }; });";

    // --- the list above Save (AC-3, AC-11) -----------------------------------------------------------

    [Fact]
    public async Task TheList_ShowsOldAndNewValues_AndFollowsEachEdit()
    {
        JsonElement seen = await OnThePage(SettingsSteps + One + "fleet[0].settings.roots.game.reviewerMode = \"quality\";",
            """
            await loaded();
            const poll = $("field-pollMinutes"), merge = $("field-roots-claude-autoMergeTrusted");
            const seen = { before: [String($("settings-changes").hidden), ...list()] };
            poll.value = "10";
            await use(poll, "input");
            seen.one = [String($("settings-changes").hidden), shown($("settings-changes"))];
            await flip(merge, true);
            await pick($("field-roots-claude-projects"), "Anvil");
            await pick($("field-roots-game-reviewerMode"), "");
            seen.all = list();
            poll.value = "";
            await use(poll, "input");
            seen.empty = list();
            poll.value = "ten";
            await use(poll, "input");
            seen.word = list();
            await save();
            seen.marked = [shown($("error-pollMinutes")) !== "" ? "marked" : "", ...posts()];
            poll.value = "5";
            await use(poll, "input");
            await flip(merge, false);
            await pick($("field-roots-claude-projects"), "none");
            await pick($("field-roots-game-reviewerMode"), "quality");
            seen.after = [String($("settings-changes").hidden), ...list()];
            seen.describes = $("settings-save").getAttribute("aria-describedby");
            seen.undescribed = String($("settings-changes-list").children.length);
            seen.live = String($("settings-changes").all().concat($("settings-changes")).some(node =>
              node.getAttribute("role") !== null || node.getAttribute("aria-live") !== null));
            return seen;
            """);

        const string Projects = "Claude · Projects: every project → Anvil";
        const string Merge = "Claude · Merge clean and low-nit rounds of trusted authors on their own: off → on";
        const string Mode = "Game · Reviewer mode: quality → ";
        Assert.Equal(["true"], Lines(seen, "before"));
        Assert.Equal(["false", "Saving will change:|Poll every (minutes): 5 → 10"], Lines(seen, "one"));
        string[] all = Lines(seen, "all");
        Assert.Equal(4, all.Length);
        Assert.Equal([Projects, Merge], all[..2]);
        Assert.StartsWith(Mode, all[2], StringComparison.Ordinal);
        Assert.Equal("Poll every (minutes): 5 → 10", all[3]);
        Assert.Equal(all[..3], Lines(seen, "empty"));
        Assert.Equal(all[..3], Lines(seen, "word"));
        Assert.Equal(["marked"], Lines(seen, "marked"));
        Assert.Equal(["true"], Lines(seen, "after"));
        // Save is described by the list alone, which is empty while nothing differs, never by the title.
        Assert.Equal("settings-changes-list", Text(seen, "describes"));
        Assert.Equal("0", Text(seen, "undescribed"));
        Assert.Equal("false", Text(seen, "live"));
    }

    /// <summary>The list and the change that is sent name the same fields; the saved values are the new
    /// start.</summary>
    [Fact]
    public async Task TheList_IsWhatSaveSends_AndIsGoneAfterwards()
    {
        JsonElement seen = await OnThePage(SettingsSteps + One + "mode = \"local\";", """
            await loaded();
            $("field-quietMinutes").value = "7";
            await use($("field-quietMinutes"), "input");
            await flip($("field-roots-game-autoReviewTrusted"), true);
            const seen = { list: list() };
            await save();
            await until("the answer", () => $("settings-changes").hidden);
            seen.posts = posts();
            $("field-quietMinutes").value = "8";
            await use($("field-quietMinutes"), "input");
            seen.next = list();
            seen.asked = asked.length + "";
            return seen;
            """);

        Assert.Equal(["Game · Review trusted authors on their own: off → on", "Wait after a push (minutes): 5 → 7"],
            Lines(seen, "list"));
        Assert.Equal(["/api/settings {\"quietMinutes\":7,\"roots\":{\"game\":{\"autoReviewTrusted\":true}}}"],
            Lines(seen, "posts"));
        Assert.Equal(["Wait after a push (minutes): 7 → 8"], Lines(seen, "next"));
        Assert.Equal("0", Text(seen, "asked"));
    }

    /// <summary>With several machines the list compares with the chosen one, and long or odd names are capped
    /// text.</summary>
    [Fact]
    public async Task TheList_IsOfTheChosenMachine_AndShowsNamesAsCappedText()
    {
        JsonElement seen = await OnThePage(SettingsSteps + Two + """
            fleet[1].settings.roots.claude.knownProjects = ["<b>x</b>", "y".repeat(500)];
            """, """
            await loaded();
            $("field-pollMinutes").value = "10";
            await use($("field-pollMinutes"), "input");
            const seen = { laptop: list() };
            await pick($("settings-machine"), Studio);
            seen.studio = list();
            $("field-roots-claude-projects").options.forEach(option => { option.selected = true; });
            await use($("field-roots-claude-projects"), "change");
            seen.names = list();
            return seen;
            """);

        Assert.Equal(["Poll every (minutes): 5 → 10"], Lines(seen, "laptop"));
        Assert.Empty(Lines(seen, "studio"));
        string names = Assert.Single(Lines(seen, "names"));
        Assert.Contains("→ <b>x</b>, y", names, StringComparison.Ordinal);
        Assert.InRange(names.Length, 60, 200);
    }

    // --- one tap with Face ID (AC-12) ----------------------------------------------------------------

    /// <summary>Save and both ways of the switch: what is sent is the exact text that was signed.</summary>
    [Theory]
    [InlineData("save", "{\"pollMinutes\":10,\"roots\":{\"claude\":{\"projects\":[\"Größe\"]}}}")]
    [InlineData("on", "{\"enabled\":true}")]
    [InlineData("off", "{\"enabled\":false}")]
    public async Task AChange_AsksForFaceIdAtOnce_AndSendsTheSignedText(string what, string change)
    {
        JsonElement seen = await OnThePage(SettingsSteps + One + SignsSettings
            + "fleet[0].settings.roots.claude.knownProjects = [\"Größe\"]; fleet[0].settings.enabled = "
            + (what == "on" ? "false" : "true") + ";", "const what = \"" + what + "\";" + """

            await loaded();
            if (what === "save") {
              $("field-pollMinutes").value = "10";
              await use($("field-pollMinutes"), "input");
              await pick($("field-roots-claude-projects"), "Größe");
              await save();
            } else {
              await flip($("enabled"), what === "on");
            }
            await until("the change", () => sent().length > 0);
            await free();
            const options = asked[0];
            return { count: sent().length + " " + asked.length, body: sent()[0].body, signed: text64(options.challenge),
              options: [options.rpId, options.userVerification,
                ...options.allowCredentials.map(one => one.type + " " + text64(one.id))],
              errors: errors(), on: String($("enabled").checked), list: list() };
            """);

        Assert.Equal("1 1", Text(seen, "count"));
        Assert.Empty(Lines(seen, "errors"));
        Assert.Empty(Lines(seen, "list"));
        Assert.Equal(what == "off" ? "false" : "true", Text(seen, "on"));
        Assert.Equal(["mac.example.ts.net", "required", "public-key AwQF"], Lines(seen, "options"));
        using JsonDocument body = JsonDocument.Parse(Text(seen, "body"));
        Assert.Equal(["change", "faceId"], body.RootElement.EnumerateObject().Select(one => one.Name));
        string sent = body.RootElement.GetProperty("change").GetString()!;
        Assert.Equal(change, sent);
        Assert.Equal(
            ["challenge " + CodeSample.Challenge, "credentialId AwQF", "authenticatorData AQID", "clientDataJson e30",
                "signature MEUCIQ"],
            body.RootElement.GetProperty("faceId").EnumerateObject()
                .Select(one => one.Name + " " + one.Value.GetString()));
        Assert.Equal(PasskeyRules.Text(PasskeyRules.SettingsHash(System.Text.Encoding.UTF8.GetBytes(sent),
            new Guid(TapSample.Machine), CodeSample.Challenge)), Text(seen, "signed"));
    }

    /// <summary>The vector that <c>FaceIdSettingsTests</c> checks in C#.</summary>
    [Fact]
    public async Task TheHashOfAChange_IsTheOneTheWorkerChecks()
    {
        JsonElement seen = await OnThePage(SettingsSteps + One, "return { hash: text64(await settingsHash("
            + JsonSerializer.Serialize(SettingsSample.Change) + ", \"" + TapSample.Machine + "\", Challenge)) };");

        Assert.Equal(SettingsSample.Hash, Text(seen, "hash"));
    }

    /// <summary>While the prompt is open no tap, Save or switch starts and nothing in the form can be edited, also in
    /// what a refresh draws.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhileAChangeIsConfirmed_NothingElseStarts_AlsoAfterARefresh(bool isSave)
    {
        JsonElement seen = await OnThePage(SettingsSteps + Two + SignsSettings, "const isSave = "
            + (isSave ? "true" : "false") + ";" + """

            await loaded();
            let answer;
            sign = () => new Promise(done => { answer = () => done(signature); });
            const off = () => { const all = controls(), out = all.filter(one => one.disabled).length;
              return out === 0 ? "free" : out === all.length ? "locked" : out + " of " + all.length; };
            const states = [off()];
            const old = actions()[0];
            $("field-pollMinutes").value = "10";
            await use($("field-pollMinutes"), "input");
            if (isSave) { await save(); } else { await flip(inside(blocks()[1], "switch"), false); }
            await until("the prompt", () => asked.length > 0);
            states.push(off());
            await pass(120);
            await until("new rows", () => actions().length > 0 && !old.isConnected);
            states.push(off(), $("field-pollMinutes").value);
            actions().forEach(one => one.fire("click"));
            $("settings-form").fire("submit");
            const other = inside(blocks()[0], "switch");
            other.checked = false;
            other.fire("change");
            await settle();
            states.push(asked.length + " " + taps().length, String(other.checked));
            answer();
            await until("the change", () => sent().length > 0);
            await free();
            await loaded();
            states.push(off());
            return { states, sent: sent().length + "", errors: errors() };
            """);

        Assert.Equal(["free", "locked", "locked", "10", "1 0", "true", "free"], Lines(seen, "states"));
        Assert.Equal("1", Text(seen, "sent"));
        Assert.Empty(Lines(seen, "errors"));
    }

    // --- not confirmed or refused (AC-12, AC-13) -----------------------------------------------------

    /// <summary>Nothing is sent, the switch goes back, the form keeps the edit, and the page says why.</summary>
    [Theory]
    [InlineData("sign = failing(\"NotAllowedError\");", "wasn't confirmed with Face ID or Touch ID")]
    [InlineData("sign = failing(\"SecurityError\");", "couldn't confirm the change")]
    [InlineData("location.origin = \"http://127.0.0.1:5055\";", "open this page at https://mac.example.ts.net:8443")]
    [InlineData("delete globalThis.PublicKeyCredential;", "Open the page in Safari")]
    [InlineData("fleet[0].refuse[\"POST /api/prs/challenge\"] = [504, \"worker_no_answer\"];", "didn't answer")]
    public async Task AChangeThatIsNotConfirmed_SendsNothing_AndSaysSo(string change, string text)
    {
        JsonElement seen = await OnThePage(SettingsSteps + One + SignsSettings, "await loaded();\n" + change + """

            $("field-pollMinutes").value = "10";
            await use($("field-pollMinutes"), "input");
            await save();
            await until("a text", () => errors().length > 0);
            await free();
            const seen = { save: errors(), form: [shown($("settings-error")), $("field-pollMinutes").value, ...list()] };
            await flip($("enabled"), false);
            await until("a text at the switch", () => shown($("switch-error")) !== "");
            await free();
            seen.switch = [shown($("switch-error")), String($("enabled").checked)];
            seen.kept = [$("field-pollMinutes").value, ...list()];
            seen.sent = sent().map(one => one.body);
            return seen;
            """);

        Assert.Empty(Lines(seen, "sent"));
        string error = Assert.Single(Lines(seen, "save"));
        Assert.StartsWith("Nothing was saved", error, StringComparison.Ordinal);
        Assert.Contains(text, error, StringComparison.Ordinal);
        Assert.Equal([error, "10", "Poll every (minutes): 5 → 10"], Lines(seen, "form"));
        Assert.Equal([error, "true"], Lines(seen, "switch"));
        Assert.Equal(["10", "Poll every (minutes): 5 → 10"], Lines(seen, "kept"));
    }

    [Theory]
    [InlineData(SettingsErrors.DevicesUnreadable, true, "devices.json")]
    [InlineData(SettingsErrors.NoAddress, true, "devices address <address>")]
    [InlineData(SettingsErrors.NoDevice, true, "`scripts/launch-agent.sh devices confirm`")]
    [InlineData(SettingsErrors.MachineIdUnusable, true, "machine-id")]
    [InlineData(SettingsErrors.FaceIdExpired, false, "too old or used already")]
    [InlineData(SettingsErrors.FaceIdRefused, false, "didn't accept this confirmation")]
    [InlineData(SettingsErrors.RemoteSettings, false, "register a device in Settings")]
    public async Task ARefusedChange_HasItsFixedText(string code, bool atTheChallenge, string text)
    {
        JsonElement seen = await OnThePage(SettingsSteps + One + SignsSettings, "fleet[0].refuse[\"POST /api/"
            + (atTheChallenge ? "prs/challenge" : "settings") + "\"] = [409, \"" + code + "\"];" + """

            await loaded();
            $("field-pollMinutes").value = "10";
            await use($("field-pollMinutes"), "input");
            await save();
            await until("a text", () => shown($("settings-error")) !== "");
            await free();
            return { errors: errors(), form: [$("field-pollMinutes").value, ...list()], prompts: asked.length + "" };
            """);

        string error = Assert.Single(Lines(seen, "errors"));
        Assert.StartsWith("Not saved: ", error, StringComparison.Ordinal);
        Assert.Contains(text, error, StringComparison.Ordinal);
        Assert.Equal(["10", "Poll every (minutes): 5 → 10"], Lines(seen, "form"));
        Assert.Equal(atTheChallenge ? "0" : "1", Text(seen, "prompts"));
    }

    /// <summary>A device registered since the last load: the page loads the machine again, so the next tap
    /// signs.</summary>
    [Fact]
    public async Task AfterFaceIdRequired_TheNextTapSigns()
    {
        JsonElement seen = await OnThePage(SettingsSteps + One, """
            await loaded();
            fleet[0].refuse["POST /api/settings"] = [409, "face_id_required"];
            fleet[0].answer = { faceId: true, settingsFaceId: true };
            await flip($("enabled"), false);
            await until("a text", () => shown($("switch-error")) !== "");
            await loaded();
            const seen = { error: shown($("switch-error")), first: [String($("enabled").checked), asked.length + ""] };
            fleet[0].refuse = {};
            await flip($("enabled"), false);
            await until("the signed change", () => sent().length > 1);
            await free();
            seen.second = [String($("enabled").checked), asked.length + "", shown($("switch-error"))];
            seen.signed = sent().map(one => String(one.body.includes("faceId")));
            return seen;
            """);

        Assert.Equal("Not saved: settings on this machine need Face ID or Touch ID. Try again.", Text(seen, "error"));
        Assert.Equal(["true", "0"], Lines(seen, "first"));
        Assert.Equal(["false", "1", ""], Lines(seen, "second"));
        Assert.Equal(["false", "true"], Lines(seen, "signed"));
    }

    // --- Windows (AC-14) -----------------------------------------------------------------------------

    /// <summary>No list and no signature there, whatever the answer says.</summary>
    [Fact]
    public async Task OnWindows_AChangeIsNeitherListedNorSigned()
    {
        JsonElement seen = await OnThePage(SettingsSteps + OnWindows + "mode = \"local\"; fleet[0].answer.settingsFaceId = true;",
            """
            await loaded();
            $("field-pollMinutes").value = "10";
            await use($("field-pollMinutes"), "input");
            const hidden = String($("settings-changes").hidden);
            await save();
            await until("the change", () => sent().length > 0);
            return { hidden, posts: posts(), asked: asked.length + "" };
            """);

        Assert.Equal("true", Text(seen, "hidden"));
        Assert.Equal(["/api/settings {\"pollMinutes\":10}"], Lines(seen, "posts"));
        Assert.Equal("0", Text(seen, "asked"));
    }
}
