using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Taps while the worker is away (<c>docs/waiting-taps.md</c>): <c>app.js</c> on the stand-in page.</summary>
public sealed partial class UpdatesWebAppTests
{
    /// <summary>The only machine is away, and the page server still has its last state. Every new <c>id</c> is
    /// <see cref="WaitingSample.Id"/>, and the page's clock starts at <see cref="WaitingSample.TappedAt"/>.</summary>
    private const string Away = Signer + One + """
        fleet[0].connected = false;
        crypto.getRandomValues = (into) => { into.set(new Uint8Array(bytes(Challenge))); return into; };
        const rows = () => document.querySelectorAll(".pr-tap").map(shown);
        const labels = () => actions().map(one => one.textContent);

        """;

    private const string AwayWithFaceId = Away
        + "fleet[0].answer = { faceId: true, settingsFaceId: true }; fleet[0].signsWaiting = true;";

    private const string KeptTap = """
        const kept = (state, error, more) => ({ root: "claude", project: "Anvil", number: 7, action: "review",
          commit: Head, tappedAt: "2026-12-28T11:00:00Z", expiresAt: "2026-12-29T11:00:00Z", state, error, ...more });

        """;

    // --- the tap (AC-14) -----------------------------------------------------------------------------

    /// <summary>AC-14: one prompt, and the signed value is the fixed one that <see cref="WaitingTapTests"/> checks in
    /// C#.</summary>
    [Theory]
    [InlineData("merge", "/api/prs/merge")]
    [InlineData("consent", "/api/prs/review")]
    [InlineData("review", "/api/prs/review")]
    public async Task ATapWhileTheWorkerIsAway_IsSignedOnce_AndWaits(string action, string route)
    {
        JsonElement seen = await OnThePage(
            AwayWithFaceId + "fleet[0].prs = [pull(\"Anvil\", { actions: [\"" + action + "\"] })];", """
            await loaded();
            await click(actions()[0]);
            await until("the row's text", () => rows().length > 0);
            const call = calls.filter(one => one.method === "POST" && !one.path.startsWith("/api/prs/challenge"))[0];
            return { count: taps().length + " " + asked.length, path: call.path, body: call.body,
              signed: text64(asked[0].challenge), errors: errors(), rows: rows(),
              sent: document.querySelectorAll(".pr-sent").map(shown) };
            """);

        Assert.Equal("1 1", Text(seen, "count"));
        Assert.StartsWith(route, Text(seen, "path"), StringComparison.Ordinal);
        Assert.Empty(Lines(seen, "errors"));
        Assert.Empty(Lines(seen, "sent"));
        Assert.Contains(" is waiting for the review worker until ", Assert.Single(Lines(seen, "rows")),
            StringComparison.Ordinal);
        JsonNode body = JsonNode.Parse(Text(seen, "body"))!;
        Assert.Equal(WaitingSample.Id, (string?)body["waiting"]!["id"]);
        Assert.Equal(WaitingSample.TappedAt, (string?)body["waiting"]!["tappedAt"]);
        Assert.Equal(WaitingSample.Id, (string?)body["faceId"]!["challenge"]);
        PrRequest request = new(RootKinds.Claude, action == "consent" ? PrActions.Review : action, "Anvil", 7,
            TapSample.Head, Consent: action == "consent");
        WaitingMark mark = new() { Id = WaitingSample.Id, TappedAt = DateTimeOffset.Parse(WaitingSample.TappedAt,
            System.Globalization.CultureInfo.InvariantCulture) };
        Assert.Equal(PasskeyRules.Text(PasskeyRules.WaitingTapHash(request, new Guid(TapSample.Machine), mark)),
            Text(seen, "signed"));
        if (action == "merge")
        {
            Assert.Equal(WaitingSample.MergeHash, Text(seen, "signed"));
        }

        // The page server takes this form.
        Assert.NotNull(TapBody.Read(request.Action, System.Text.Encoding.UTF8.GetBytes(Text(seen, "body"))));
    }

    /// <summary>AC-14: without Face ID a Merge keeps its second tap, and only the refusal makes it a waiting
    /// one.</summary>
    [Theory]
    [InlineData("merge", "Merge", true)]
    [InlineData("consent", "", true)]
    [InlineData("review", "Review", false)]
    public async Task WithoutFaceId_TheTapIsSentAgain_WithWaiting(string action, string label, bool hasSecondTap)
    {
        JsonElement seen = await OnThePage(
            Away + "fleet[0].prs = [pull(\"Anvil\", { actions: [\"" + action + "\"] })];", """
            await loaded();
            const first = labels()[0];
            await click(actions()[0]);
            const after = String(taps().length > 0);
            if (after === "false") { await click(actions()[0]); }
            await until("the row's text", () => rows().length > 0);
            return { first, after, taps: calls.filter(one => one.method === "POST").map(one => one.body),
              asked: asked.length + "", errors: errors() };
            """);

        Assert.StartsWith(label, Text(seen, "first"), StringComparison.Ordinal);
        Assert.Equal(hasSecondTap ? "false" : "true", Text(seen, "after"));
        Assert.Equal("0", Text(seen, "asked"));
        Assert.Empty(Lines(seen, "errors"));
        string[] taps = Lines(seen, "taps");
        Assert.Equal(2, taps.Length);
        JsonObject again = JsonNode.Parse(taps[1])!.AsObject();
        Assert.Equal(WaitingSample.Id, (string?)again["waiting"]!["id"]);
        Assert.True(again.Remove("waiting"));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(taps[0]), again));
    }

    /// <summary>AC-14: any other refusal isn't sent again.</summary>
    [Fact]
    public async Task ATapThatIsRefusedForAnotherReason_IsNotSentAgain()
    {
        JsonElement seen = await OnThePage(
            Signer + One + "fleet[0].refuse[\"POST /api/prs/review\"] = [504, \"worker_no_answer\"];", """
            await loaded();
            await click(button($("home"), "Review"));
            await ended();
            return { taps: taps(), errors: errors() };
            """);

        Assert.DoesNotContain("waiting", Assert.Single(Lines(seen, "taps")), StringComparison.Ordinal);
        Assert.Single(Lines(seen, "errors"));
    }

    /// <summary>AC-14: with and without Face ID.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACancelWhileTheWorkerIsAway_SaysThatItWasNotSent(bool faceId)
    {
        JsonElement seen = await OnThePage(
            (faceId ? AwayWithFaceId : Away) + "fleet[0].prs = [pull(\"Anvil\", { actions: [\"cancel\"] })];", """
            await loaded();
            await click(actions()[0]);
            await until("a text", () => errors().length > 0);
            return { errors: errors(), asked: asked.length + "", rows: rows(),
              waiting: calls.filter(one => one.body.includes("waiting")).map(one => one.path) };
            """);

        Assert.Matches("^(Not sent: |Nothing was sent: )", Assert.Single(Lines(seen, "errors")));
        Assert.Equal("0", Text(seen, "asked"));
        Assert.Empty(Lines(seen, "waiting"));
        Assert.Empty(Lines(seen, "rows"));
    }

    /// <summary>AC-14: the form and the switch.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ASettingsChangeWhileTheWorkerIsAway_SaysThatItWasNotSaved(bool isSwitch)
    {
        JsonElement seen = await OnThePage(SettingsSteps + One + AwaySettings, (isSwitch
            ? "await loaded();\nawait flip($(\"enabled\"), false);\nconst place = \"switch-error\";"
            : "await loaded();\n$(\"field-pollMinutes\").value = \"10\";\n"
                + "await use($(\"field-pollMinutes\"), \"input\");\nawait save();\nconst place = null;") + """

            const texts = () => place === null ? errors() : [shown($(place))].filter(text => text !== "");
            await until("a text", () => texts().length > 0);
            const seen = { texts: texts(), asked: asked.length + "", sent: sent().map(one => one.body) };
            // Back again, the settings load after a load that failed, and the text goes.
            fleet[0].connected = true;
            machines[0].settingsFailure = "failed";
            await pass(120);
            await until("no text", () => !texts().some(text => text.startsWith("Nothing was saved: ")));
            return seen;
            """);

        Assert.Contains(Lines(seen, "texts"),
            text => text.StartsWith("Nothing was saved: the review worker isn't connected", StringComparison.Ordinal));
        Assert.Equal("0", Text(seen, "asked"));
        Assert.Empty(Lines(seen, "sent"));
    }

    // --- what the page shows (AC-4, AC-15) -----------------------------------------------------------

    /// <summary>AC-4, AC-15.</summary>
    [Fact]
    public async Task ARow_SaysWhatBecameOfItsTap()
    {
        JsonElement seen = await OnThePage(Away + KeptTap + "fleet[0].waitingTaps = [kept(\"waiting\", null)];", """
            await loaded();
            const seen = { waiting: rows(), whileAway: labels(), until: formatUntil("2026-12-29T11:00:00Z") };
            fleet[0].waitingTaps = [kept("expired", "tap_expired", { action: "merge" })];
            await pass(120);
            await until("the expired text", () => rows().some(text => text.includes("expired")));
            seen.expired = rows();
            seen.afterwards = labels();
            fleet[0].waitingTaps = [];
            await pass(120);
            await until("no text", () => rows().length === 0);
            return seen;
            """);

        Assert.Equal(["Your Review tap for commit 0123456 is waiting for the review worker until "
            + Text(seen, "until") + "."], Lines(seen, "waiting"));
        Assert.Empty(Lines(seen, "whileAway"));
        Assert.Equal(["Your Merge tap for commit 0123456 expired after 24 hours. Tap again if you still want it."],
            Lines(seen, "expired"));
        Assert.Equal(2, Lines(seen, "afterwards").Length);
    }

    /// <summary>AC-15: a Cancel stays, and with the worker there so does every other button.</summary>
    [Theory]
    [InlineData(false, "Cancel")]
    [InlineData(true, "Review,Merge,Cancel")]
    public async Task APullRequestWithAWaitingTap_OffersNoOther_OnlyWhileTheWorkerIsAway(bool connected, string labels)
    {
        JsonElement seen = await OnThePage(Away + KeptTap + "fleet[0].waitingTaps = [kept(\"waiting\", null)];"
            + "fleet[0].prs = [pull(\"Anvil\", { actions: [\"review\", \"merge\", \"cancel\"] })];"
            + "fleet[0].connected = " + (connected ? "true" : "false") + ";", """
            await loaded();
            return { labels: labels(), rows: rows() };
            """);

        Assert.Equal(connected, Assert.Single(Lines(seen, "rows")).EndsWith(
            ". It counts after the next successful check of GitHub, while PRWatch is on.", StringComparison.Ordinal));
        string[] shown = Lines(seen, "labels");
        string[] expected = labels.Split(',');
        Assert.Equal(expected.Length, shown.Length);
        Assert.All(expected.Zip(shown), pair => Assert.StartsWith(pair.First, pair.Second, StringComparison.Ordinal));
    }

    /// <summary>AC-15: one fixed text per code, and no text of the page server's.</summary>
    [Fact]
    public async Task EachCodeThatEndsATap_HasItsOwnText()
    {
        string[] codes = [.. RequestErrors.All.Except([RequestErrors.NotYet, RequestErrors.TapExpired]), "<b>x</b>"];
        JsonElement seen = await OnThePage(Away + KeptTap + "const codes = " + JsonSerializer.Serialize(codes) + """
            ;
            fleet[0].prs = codes.map((code, index) => pull("Anvil", { number: index + 1 }));
            fleet[0].waitingTaps = codes.map((code, index) => kept("ended", code, { number: index + 1 }));
            """, """
            await loaded();
            return { rows: rows() };
            """);

        string[] rows = Lines(seen, "rows");
        Assert.Equal(codes.Length, rows.Length);
        Assert.Equal(rows.Length, rows.Distinct().Count());
        // A used tap may have started, with only its answer lost: its text never says that nothing did.
        int used = Array.IndexOf(codes, RequestErrors.TapUsed);
        Assert.Equal("Your Review tap for commit 0123456 reached the review worker before, and a tap never counts twice. "
            + "It may have started: check the pull request before you tap again.", rows[used]);
        Assert.All(rows.Where((_, index) => index != used), text => Assert.StartsWith(
            "Your Review tap for commit 0123456 didn't start anything: ", text, StringComparison.Ordinal));
        Assert.EndsWith(": the worker's machine refused it. Tap again if you still want it.", rows[^1],
            StringComparison.Ordinal);
        Assert.All(rows, text => Assert.DoesNotContain("take back", text, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>AC-15: in the block of its own machine, as text.</summary>
    [Fact]
    public async Task ATapWithoutARow_ShowsInTheBlockOfItsMachine()
    {
        JsonElement seen = await OnThePage(Signer + Two + KeptTap + """
            fleet[1].connected = false;
            fleet[1].hasState = false;
            fleet[1].waitingTaps = [kept("waiting", null, { root: "game", project: "<b>Alpha</b>", number: 12 })];
            """, """
            await loaded();
            return { laptop: shown(blocks()[0]), studio: shown(blocks()[1]),
              bold: document.querySelectorAll("b").length + "" };
            """);

        Assert.DoesNotContain("tap for commit", Text(seen, "laptop"), StringComparison.Ordinal);
        Assert.Contains("Your taps without a loaded pull request", Text(seen, "studio"), StringComparison.Ordinal);
        Assert.Contains("<b>Alpha</b> · #12|Your Review tap for commit 0123456 is waiting", Text(seen, "studio"),
            StringComparison.Ordinal);
        Assert.Equal("0", Text(seen, "bold"));
    }

    /// <summary>AC-13, AC-15.</summary>
    [Fact]
    public async Task AnUnusableListOfTaps_IsSaid()
    {
        JsonElement seen = await OnThePage(
            Away + "fleet[0].refuse[\"GET /api/waiting-taps\"] = [500, \"waiting_unreadable\"];", """
            await loaded();
            return { errors: errors() };
            """);

        Assert.StartsWith("PRWatch can't use its list of waiting taps", Assert.Single(Lines(seen, "errors")),
            StringComparison.Ordinal);
    }

    private const string AwaySettings = "fleet[0].connected = false; fleet[0].signsWaiting = true;"
        + "fleet[0].answer = { faceId: true, settingsFaceId: true };";
}
