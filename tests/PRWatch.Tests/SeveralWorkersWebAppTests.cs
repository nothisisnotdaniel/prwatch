using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>The page with several paired machines (job 1090): the served <c>index.html</c>, <c>token.js</c> and
/// <c>app.js</c> run whole on <see cref="PageStandIn"/> in <c>node</c>. Two machines are "Laptop" and "Studio"; a test
/// sees what the page shows and which requests reach the server.</summary>
public sealed partial class UpdatesWebAppTests
{
    private const string Two =
        "fleet = [machine(Laptop, \"Laptop\", \"Anvil\"), machine(Studio, \"Studio\", \"Context\")];";

    private const string One = "fleet = [machine(Laptop, \"Laptop\", \"Anvil\")];";

    /// <summary>Runs <paramref name="steps"/> on the loaded page and gives what they return. <paramref name="server"/>
    /// sets the server up before the page loads.</summary>
    private const string OlderWorker = "A machine that tries to connect has a PRWatch that is too old for this page. "
        + "Update PRWatch on that machine. Taps that already wait are kept for up to 24 hours.";

    private const string OlderPage = "This page's PRWatch is too old for a machine that tries to connect. "
        + "Update PRWatch on the machine that serves this page. Taps that already wait are kept for up to 24 hours.";

    private static async Task<JsonElement> OnThePage(string server, string steps)
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();
        List<string> scripts = [];
        foreach (string script in new[] { "/room.js", "/token.js", "/app.js" })
        {
            scripts.Add(await client.GetStringAsync(script));
        }

        string program = PageStandIn.Program(await client.GetStringAsync("/index.html"), scripts, server, steps);
        using JsonDocument output = JsonDocument.Parse(await RunNode(program));
        return output.RootElement.Clone();
    }

    private static string Text(JsonElement seen, string name)
    {
        return seen.GetProperty(name).GetString()!;
    }

    private static string[] Lines(JsonElement seen, string name)
    {
        return [.. seen.GetProperty(name).EnumerateArray().Select(line => line.GetString()!)];
    }

    /// <summary>AC-1, AC-16, AC-19: each machine has a block with its name, connection, switch, limits, status and pull
    /// requests; the line on top counts, and the blocks' lines are no live regions.</summary>
    [Fact]
    public async Task TwoMachines_EachHaveABlock_WithTheirConnectionAndPullRequests()
    {
        JsonElement seen = await OnThePage(Two + "fleet[1].connected = false;", """
            await loaded();
            return {
              line: shown($("connection-line")), blocks: blocks().map(shown), home: shown($("home-status")),
              own: ["limits", "status-bar", "switch-row", "prs"].map(id => shown($(id))).join(""),
              roles: blocks().flatMap(block => block.all()).filter(node => node.getAttribute("role") === "status").length,
              ids: root.all().map(node => node.id).filter((id, index, all) => id !== "" && all.indexOf(id) !== index),
              regions: blocks().map(block => block.ariaLabelledByElements.map(node => node.textContent).join()),
              levels: blocks().map(block => block.querySelectorAll("h2")
                .map(heading => heading.ariaLevel || "2").join("")),
              scope: shown($("updates-scope")),
              labels: blocks().map(block => {
                const label = block.querySelector("label");
                return label.textContent + (block.contains($(label.htmlFor)) ? " (its own)" : "");
              }),
              loads: calls.filter(call => call.path.startsWith("/api/prs")).map(call => call.path.slice(-64))
                .map(id => id === Laptop ? "laptop" : id === Studio ? "studio" : id),
            };
            """);

        Assert.Equal("1 of 2 machines are connected.", Text(seen, "line"));
        string[] blocks = Lines(seen, "blocks");
        Assert.Equal(2, blocks.Length);
        Assert.StartsWith("Laptop|Laptop is connected.|Limits|", blocks[0], StringComparison.Ordinal);
        Assert.StartsWith("Studio|Studio isn't connected. Last connected ", blocks[1], StringComparison.Ordinal);
        Assert.Contains("This is the last known state.", blocks[1], StringComparison.Ordinal);
        Assert.Contains("Title of Anvil", blocks[0], StringComparison.Ordinal);
        Assert.DoesNotContain("Context", blocks[0], StringComparison.Ordinal);
        Assert.Contains("Title of Context", blocks[1], StringComparison.Ordinal);
        Assert.DoesNotContain("Anvil", blocks[1], StringComparison.Ordinal);
        Assert.Equal("", Text(seen, "home") + Text(seen, "own"));
        Assert.Equal(0, seen.GetProperty("roles").GetInt32());
        Assert.Empty(Lines(seen, "ids"));
        Assert.Equal(["Laptop", "Studio"], Lines(seen, "regions"));
        // The machine's name, then "Limits" and the project one level below it.
        Assert.Equal(["233", "233"], Lines(seen, "levels"));
        Assert.Equal("These updates are for the machine that serves this page.", Text(seen, "scope"));
        Assert.Equal(["Watch pull requests on Laptop (its own)", "Watch pull requests on Studio (its own)"],
            Lines(seen, "labels"));
        Assert.Equal(["laptop", "studio"], Lines(seen, "loads"));
    }

    /// <summary>AC-2, AC-16: with the same pull request and head on both machines, an armed button, a sent tap, an error
    /// and a switch belong to one machine only.</summary>
    [Fact]
    public async Task TheSamePullRequestOnBoth_IsTappedOnOneMachineOnly()
    {
        JsonElement seen = await OnThePage(Two + "fleet[1].prs = [pull(\"Anvil\")];", """
            await loaded();
            const seen = {};
            const labels = () => blocks().map(block => shown(block.querySelector(".pr-actions"))).join(" / ");
            await click(button(blocks()[1], "Review now"));
            await loaded();
            seen.sent = blocks().map(block => shown(block).split("|").includes("Sent")).join();
            await click(button(blocks()[0], "Merge"));
            seen.armed = labels();
            await pass(4);
            seen.stillArmed = labels();
            await click(button(blocks()[1], "Merge"));
            seen.armedOther = labels();
            seen.before = posts();
            fleet[1].refuse["POST /api/prs/merge"] = [409, "key_invalid"];
            await click(button(blocks()[1], "Tap again to merge"));
            await loaded();
            seen.errors = blocks().map(block => shown(block).includes("Not sent: the Game Factory")).join();
            await flip(blocks()[0].querySelector(".switch"), false);
            await loaded();
            seen.switches = blocks().map(block => block.querySelector(".switch").checked).join();
            seen.posts = posts();
            return seen;
            """);

        const string Body = "\"root\":\"claude\",\"project\":\"Anvil\",\"number\":7,"
            + "\"headSha\":\"0123456789abcdef0123456789abcdef01234567\"";
        const string Plain = "Review now · 0123456|Merge · 0123456";
        const string Armed = "Review now · 0123456|Tap again to merge 0123456";
        string review = "/api/prs/review?worker=studio {" + Body + ",\"consent\":false}";
        Assert.Equal("false,true", Text(seen, "sent"));
        Assert.Equal(Armed + " / " + Plain, Text(seen, "armed"));
        Assert.Equal(Armed + " / " + Plain, Text(seen, "stillArmed"));
        Assert.Equal(Plain + " / " + Armed, Text(seen, "armedOther"));
        Assert.Equal([review], Lines(seen, "before"));
        Assert.Equal("false,true", Text(seen, "errors"));
        Assert.Equal("false,true", Text(seen, "switches"));
        Assert.Equal(
            [
                review,
                "/api/prs/merge?worker=studio {" + Body + "}",
                "/api/settings?worker=laptop {\"enabled\":false}",
            ],
            Lines(seen, "posts"));
    }

    /// <summary>AC-3, AC-10, AC-17: "Turn all off" asks first, for 5 s, then names each machine that isn't off.</summary>
    [Fact]
    public async Task TurnAllOff_AsksFirst_AndNamesEachMachineThatIsNotOff()
    {
        JsonElement seen = await OnThePage(
            Two + "fleet.push(machine(\"f\".repeat(64), \"Tower\", \"Times\"));", """
            await loaded();
            const seen = {}, all = $("all-off-button");
            await click(all);
            seen.first = shown($("all-off"));
            await pass(5);
            seen.ended = shown($("all-off"));
            await click(all);
            seen.none = posts();
            fleet[1].off = "no_answer";
            fleet[2].off = "not_connected";
            await click(all);
            await loaded();
            seen.some = shown($("all-off"));
            seen.switches = blocks().map(block => block.querySelector(".switch").checked).join();
            fleet[1].off = "failed";
            fleet[2].off = "off";
            await click(all);
            await click(all);
            seen.failed = shown($("all-off-note"));
            fleet[1].off = "off";
            await click(all);
            await click(all);
            seen.done = shown($("all-off-note"));
            offline = true;
            await click(all);
            await click(all);
            seen.unknown = shown($("all-off-note"));
            seen.posts = posts();
            seen.on = root.all().filter(node => node.tag === "button" && /all on/i.test(node.textContent)).length;
            return seen;
            """);

        const string Still = " It may still start reviews.";
        string first = Text(seen, "first");
        Assert.StartsWith("Tap again to turn all off|", first, StringComparison.Ordinal);
        Assert.Contains("needs a device registered for Face ID", first, StringComparison.Ordinal);
        Assert.DoesNotContain("#", first, StringComparison.Ordinal);
        // Unarmed again, and the warning can still be read.
        Assert.Equal(first.Replace("Tap again to turn all off|", "Turn all off|", StringComparison.Ordinal),
            Text(seen, "ended"));
        Assert.Empty(Lines(seen, "none"));
        Assert.Equal("Turn all off|Studio didn't answer." + Still + "|Tower isn't connected, so nothing was sent to it."
            + Still, Text(seen, "some"));
        Assert.Equal("false,true,true", Text(seen, "switches"));
        Assert.Equal("Studio could not be turned off." + Still, Text(seen, "failed"));
        Assert.Equal("All machines are off.", Text(seen, "done"));
        Assert.Contains("Any of them may still start reviews.", Text(seen, "unknown"), StringComparison.Ordinal);
        Assert.Equal(Enumerable.Repeat("/api/workers/off {}", 4), Lines(seen, "posts"));
        Assert.Equal(0, seen.GetProperty("on").GetInt32());
    }

    /// <summary>"All machines are off." goes when a load that started after the answer shows a machine that is on, and
    /// not for a load from before it or for the last known state of a machine that is away.</summary>
    [Fact]
    public async Task TheLineThatAllAreOff_GoesWhenAMachineIsOnAgain()
    {
        JsonElement seen = await OnThePage(Two, """
            await loaded();
            const seen = {}, all = $("all-off-button"), note = () => shown($("all-off-note"));
            holds = (method, path) => path === "/api/limits?worker=" + Studio;
            await pass(30);
            await click(all);
            await click(all);
            seen.done = note();
            fleet[1].settings.enabled = true;
            held[0].go();
            await settle();
            seen.early = note() + " " + held.length;
            fleet[1].settings.enabled = false;
            holds = () => false;
            held[0].go();
            await loaded();
            await pass(30);
            seen.off = note();
            fleet[1].settings.enabled = true;
            fleet[1].connected = false;
            await pass(30);
            seen.away = note();
            fleet[1].connected = true;
            await pass(30);
            seen.on = note();
            await click(all);
            await pass(30);
            seen.warning = note();
            return seen;
            """);

        const string AllOff = "All machines are off.";
        Assert.Equal(AllOff, Text(seen, "done"));
        // The load from before the tap said "on"; the one that follows it is still open.
        Assert.Equal(AllOff + " 1", Text(seen, "early"));
        Assert.Equal(AllOff, Text(seen, "off"));
        Assert.Equal(AllOff, Text(seen, "away"));
        Assert.Equal("", Text(seen, "on"));
        Assert.StartsWith("This turns every connected machine off", Text(seen, "warning"), StringComparison.Ordinal);
    }

    /// <summary>The warning before a Remove goes with its machine, also after the 5 s, and leaves no empty list
    /// behind.</summary>
    [Fact]
    public async Task TheWarningBeforeARemove_GoesWhenTheListChanges()
    {
        JsonElement seen = await OnThePage(Two, """
            await loaded();
            const seen = {};
            await click(button($("paired-list"), "Remove Studio"));
            await pass(30);
            seen.kept = shown($("paired-note"));
            fleet = [fleet[0]];
            await pass(30);
            seen.changed = shown($("paired"));
            await click(button($("paired-list"), "Remove Laptop"));
            await pass(5);
            fleet = [];
            await pass(30);
            seen.empty = shown($("paired"));
            return seen;
            """);

        Assert.StartsWith("Studio goes on reviewing", Text(seen, "kept"), StringComparison.Ordinal);
        Assert.Equal("Paired machines|Laptop|Remove Laptop", Text(seen, "changed"));
        Assert.Equal("", Text(seen, "empty"));
    }

    /// <summary>AC-5, AC-19: before the first worker the page says so once, and nowhere that it is loading; without the
    /// page server <c>home-status</c> says that.</summary>
    [Fact]
    public async Task WithoutAWorker_ThePageSaysOnlyOnceThatThereIsNoData()
    {
        JsonElement seen = await OnThePage("", """
            await loaded();
            const seen = { page: shown($("home")), status: $("home-status").textContent, all: shown($("all-off")) };
            offline = true;
            await pass(30);
            seen.offline = shown($("home-status"));
            offline = false;
            await pass(30);
            seen.again = $("home-status").textContent;
            return seen;
            """);

        string page = Text(seen, "page");
        Assert.StartsWith("No data yet. The page fills in when a worker connects.|", page, StringComparison.Ordinal);
        Assert.Equal(2, page.Split("No data ").Length);
        Assert.Equal("", Text(seen, "status") + Text(seen, "all") + Text(seen, "again"));
        Assert.Equal("Can't reach PRWatch.", Text(seen, "offline"));
    }

    /// <summary>AC-6, AC-14, AC-19: the live regions are on the page and shown at the moment their text is set, and a
    /// refresh that brings nothing new writes nothing.</summary>
    [Fact]
    public async Task TheLiveRegions_AreShownBeforeTheirText_AndWrittenOnlyOnAChange()
    {
        JsonElement seen = await OnThePage("""
            const regions = ["connection-line", "other-version", "pairing"];
            const written = () => writes.splice(0).filter(write => regions.includes(write.id))
              .map(write => write.id + (write.shown ? "" : " (hidden)") + ": " + write.text);
            """, """
            const seen = { start: regions.map(id => $(id).getAttribute("role") + " " + isShown($(id))) };
            await loaded();
            seen.first = written();
            pairing = { name: "Laptop", code: "12345678", needsConfirm: false };
            await pass(30);
            seen.code = written();
            seen.block = shown($("pairing"));
            await pass(60);
            seen.same = written();
            pairing = null;
            fleet = [machine(Laptop, "Laptop", "Anvil")];
            olderWorkerAt = "2026-12-28T12:00:00Z";
            await pass(30);
            seen.connected = written();
            await pass(30);
            fleet.push(machine(Studio, "Studio", "Context"));
            olderWorkerAt = null;
            await pass(30);
            seen.two = written();
            await pass(30);
            seen.sameTwo = written();
            seen.end = regions.map(id => isShown($(id))).join();
            return seen;
            """);

        Assert.Equal(["status true", "status true", "status true"], Lines(seen, "start"));
        Assert.Equal(["connection-line: No data yet. The page fills in when a worker connects."], Lines(seen, "first"));
        Assert.StartsWith("pairing: Laptop wants to pair", Assert.Single(Lines(seen, "code")), StringComparison.Ordinal);
        Assert.StartsWith("Laptop wants to pair|Code: 12345678|", Text(seen, "block"), StringComparison.Ordinal);
        Assert.Empty(Lines(seen, "same"));
        Assert.Equal(
            [
                "connection-line: Laptop is connected.",
                "other-version: " + OlderWorker,
                "pairing: ",
            ],
            Lines(seen, "connected"));
        Assert.Equal(["connection-line: 2 of 2 machines are connected.", "other-version: "], Lines(seen, "two"));
        Assert.Empty(Lines(seen, "sameTwo"));
        Assert.Equal("true,true,true", Text(seen, "end"));
    }

    /// <summary>Job 1140, AC-10: a text for each side that is too old, also on a page with its own worker, whose region
    /// has its name and card only while there is one.</summary>
    [Theory]
    [InlineData("several")]
    [InlineData("local")]
    public async Task AMachineThatDoesNotFit_IsNamedByTheSideThatIsTooOld(string mode)
    {
        JsonElement seen = await OnThePage(One + "mode = \"" + mode + "\";", """
            const seen = {}, at = "2026-12-28T12:00:00Z";
            const now = () => [$("other-version").textContent, $("connection").ariaLabel || "",
              String($("connection").classList.contains("connection-filled"))];
            await loaded();
            seen.none = now();
            olderWorkerAt = at;
            await pass(30);
            seen.worker = now();
            olderPageAt = at;
            await pass(30);
            seen.both = now();
            olderWorkerAt = null;
            await pass(30);
            seen.page = now();
            olderPageAt = null;
            await pass(30);
            seen.again = now();
            return seen;
            """);

        string[] without = mode == "local" ? ["", "", "false"] : ["", "Review worker", "true"];
        Assert.Equal(without, Lines(seen, "none"));
        Assert.Equal([OlderWorker, "Review worker", "true"], Lines(seen, "worker"));
        Assert.Equal([OlderWorker + " " + OlderPage, "Review worker", "true"], Lines(seen, "both"));
        Assert.Equal([OlderPage, "Review worker", "true"], Lines(seen, "page"));
        Assert.Equal(without, Lines(seen, "again"));
    }

    /// <summary>AC-7, AC-15: one machine uses the page's own elements, and its id goes along when the server gives
    /// it; a server without <c>workers</c>, and one on this machine, get no id.</summary>
    [Theory]
    [InlineData("several", true)]
    [InlineData("old", false)]
    [InlineData("local", false)]
    public async Task OneMachine_LooksAsBefore_AndIsNamedOnlyWhenItsIdIsKnown(string mode, bool named)
    {
        JsonElement seen = await OnThePage(One + "mode = \"" + mode + "\";", """
            await loaded();
            const hidden = ["machines", "all-off", "settings-choice", "updates-scope"].filter(id => !$(id).hidden);
            const list = shown($("prs")), paired = !$("paired").hidden, line = shown($("connection-line"));
            await click(button($("prs"), "Review now"));
            await flip($("enabled"), false);
            await loaded();
            return { hidden, list, paired, line, region: $("connection").ariaLabel || "",
              levels: $("home").querySelectorAll("h2").filter(heading => heading.ariaLevel !== null).length,
              save: $("settings-save").textContent, posts: posts(),
              switched: $("enabled").checked === false,
              queries: [...new Set(calls.filter(call => !/connection|update/.test(call.path))
                .map(call => call.path.split("?")[1] || ""))] };
            """);

        Assert.Empty(Lines(seen, "hidden"));
        Assert.Contains("Title of Anvil", Text(seen, "list"), StringComparison.Ordinal);
        Assert.Equal(mode == "local" ? "" : "Laptop is connected.", Text(seen, "line"));
        Assert.Equal(mode == "local" ? "" : "Review worker", Text(seen, "region"));
        Assert.Equal(0, seen.GetProperty("levels").GetInt32());
        Assert.Equal("Save settings", Text(seen, "save"));
        Assert.Equal(named, seen.GetProperty("paired").GetBoolean());
        Assert.True(seen.GetProperty("switched").GetBoolean());
        Assert.Equal(2, Lines(seen, "posts").Length);
        // The very first requests may go out before the list is known, but never with a wrong id.
        Assert.Equal([named ? "worker=a1b2c3" + new string('0', 58) : ""], Lines(seen, "queries"));
    }

    /// <summary>AC-15: both codes say that nothing was sent, and the list of machines is loaded again.</summary>
    [Theory]
    [InlineData(400, "worker_required")]
    [InlineData(404, "unknown_worker")]
    public async Task ATapForAnUnclearMachine_SaysThatNothingWasSent_AndLoadsTheList(int status, string code)
    {
        JsonElement seen = await OnThePage(Two + "const refused = [" + status + ", \"" + code + "\"];", """
            await loaded();
            const lists = () => calls.filter(call => call.path === "/api/connection").length;
            const seen = {}, before = lists();
            fleet[0].refuse = { "POST /api/prs/review": refused, "POST /api/settings": refused };
            await click(button(blocks()[0], "Review now"));
            await loaded();
            seen.tap = shown(blocks()[0].all().find(node => node.textContent.startsWith("Nothing was sent")) || null);
            seen.tapLists = lists() - before;
            await flip(blocks()[0].querySelector(".switch"), false);
            await loaded();
            seen.change = shown(blocks()[0].all().find(node => node.textContent.startsWith("Nothing was sent")) || null);
            seen.changeLists = lists() - before;
            fleet = [fleet[1]];
            await pass(30);
            seen.left = shown($("machines-error")) + shown($("connection-line"));
            seen.other = shown($("request-error")) + shown($("switch-error"));
            return seen;
            """);

        Assert.StartsWith("Nothing was sent", Text(seen, "tap"), StringComparison.Ordinal);
        Assert.StartsWith("Nothing was sent", Text(seen, "change"), StringComparison.Ordinal);
        Assert.Equal(1, seen.GetProperty("tapLists").GetInt32());
        Assert.Equal(2, seen.GetProperty("changeLists").GetInt32());
        // The machine is gone: its error stays readable under its name, and not as the other machine's.
        Assert.StartsWith("Laptop: Nothing was sent", Text(seen, "left"), StringComparison.Ordinal);
        Assert.EndsWith("Studio is connected.", Text(seen, "left"), StringComparison.Ordinal);
        Assert.Equal("", Text(seen, "other"));
    }

    /// <summary>AC-9, AC-16: a machine that doesn't answer holds up only itself: it has one loading request open, and a
    /// refresh skips it.</summary>
    [Fact]
    public async Task ASlowMachine_HoldsUpOnlyItself_AndHasOneLoadOpen()
    {
        JsonElement seen = await OnThePage(Two + "holds = (method, path) => path.endsWith(Laptop);", """
            await settle();
            const seen = { studio: shown(blocks()[1]), open: [held.length] };
            const studioLoads = () => calls.filter(call => call.path === "/api/prs?worker=" + Studio).length;
            const before = studioLoads();
            await pass(60);
            seen.open.push(held.length);
            seen.refreshed = studioLoads() - before;
            await click(button(blocks()[1], "Review now"));
            seen.sent = shown(blocks()[1]).split("|").includes("Sent");
            while (held.length > 0) {
              seen.open.push(held.length);
              held[0].go();
              await settle();
            }
            await loaded();
            seen.laptop = shown(blocks()[0]);
            fleet[0].hasState = false;
            fleet[0].connected = false;
            holds = () => false;
            await pass(30);
            seen.away = shown(blocks()[0]);
            return seen;
            """);

        Assert.Contains("Title of Context", Text(seen, "studio"), StringComparison.Ordinal);
        Assert.All(seen.GetProperty("open").EnumerateArray(), open => Assert.Equal(1, open.GetInt32()));
        Assert.Equal(2, seen.GetProperty("refreshed").GetInt32());
        Assert.True(seen.GetProperty("sent").GetBoolean());
        Assert.Contains("Title of Anvil", Text(seen, "laptop"), StringComparison.Ordinal);
        Assert.Contains("There is no data until it connects.", Text(seen, "away"), StringComparison.Ordinal);
        Assert.DoesNotContain("Can't load this machine", Text(seen, "away"), StringComparison.Ordinal);
    }

    /// <summary>AC-16: Settings has a choice of machine, Save names it, and an answer that comes after the choice changed
    /// never fills the form. A refused change shows its text at its own machine.</summary>
    [Fact]
    public async Task Settings_AreThoseOfTheChosenMachine()
    {
        JsonElement seen = await OnThePage(Two + """
            fleet[0].settings.pollMinutes = 11;
            fleet[1].settings.pollMinutes = 22;
            holds = (method, path) => method === "GET" && path === "/api/settings?worker=" + Laptop;
            """, """
            await settle();
            const seen = { choices: $("settings-machine").options.map(option => option.textContent) };
            const poll = $("field-pollMinutes"), save = $("settings-save");
            seen.empty = poll.value;
            await pick($("settings-machine"), Studio);
            seen.studio = poll.value + " " + save.textContent;
            held[0].go();
            await loaded();
            seen.late = poll.value;
            await pick($("settings-machine"), Laptop);
            seen.laptop = poll.value + " " + save.textContent;
            await pick($("settings-machine"), Studio);
            poll.value = "30";
            await pass(30);
            seen.typed = poll.value;
            await use($("settings-form"), "submit");
            await loaded();
            seen.refused = shown($("settings-error"));
            holds = (method) => method === "POST";
            await use($("settings-form"), "submit");
            await pick($("settings-machine"), Laptop);
            held[0].go();
            await loaded();
            seen.form = shown($("settings-error")) + poll.value;
            seen.blocks = blocks().map(block => shown(block).includes("Not saved: the review worker runs on another")).join();
            seen.posts = posts();
            fleet[1].refuse["POST /api/settings"] = [400, "invalid_settings", { fields: ["pollMinutes"] }];
            await pick($("settings-machine"), Studio);
            poll.value = "31";
            await use($("settings-form"), "submit");
            await pick($("settings-machine"), Laptop);
            held[0].go();
            await loaded();
            seen.invalid = shown(blocks()[1]);
            seen.unmarked = shown($("settings-error")) + shown($("error-pollMinutes"));
            return seen;
            """);

        const string Refused = "Not saved: the review worker runs on another machine";
        const string Change = "/api/settings?worker=studio {\"pollMinutes\":30}";
        Assert.Equal(["Laptop", "Studio"], Lines(seen, "choices"));
        Assert.Equal("", Text(seen, "empty"));
        Assert.Equal("22 Save settings of Studio", Text(seen, "studio"));
        Assert.Equal("22", Text(seen, "late"));
        Assert.Equal("11 Save settings of Laptop", Text(seen, "laptop"));
        Assert.Equal("30", Text(seen, "typed"));
        Assert.StartsWith(Refused, Text(seen, "refused"), StringComparison.Ordinal);
        Assert.Equal("11", Text(seen, "form"));
        Assert.Equal("false,true", Text(seen, "blocks"));
        Assert.Equal([Change, Change], Lines(seen, "posts"));
        Assert.Contains("The settings weren't saved: some of them are not valid.", Text(seen, "invalid"),
            StringComparison.Ordinal);
        Assert.DoesNotContain("marked fields", Text(seen, "invalid"), StringComparison.Ordinal);
        Assert.Equal("", Text(seen, "unmarked"));
    }

    /// <summary>The answer to a Remove: the focus stays in the list, a refusal is readable without any machine left, and
    /// both answers go when the list gains a machine.</summary>
    [Fact]
    public async Task TheAnswerToARemove_StaysReadable_UntilTheListGainsAMachine()
    {
        JsonElement seen = await OnThePage(Two, """
            await loaded();
            const seen = {}, studio = fleet[1];
            await click(button($("paired-list"), "Remove Studio"));
            await click(button($("paired-list"), "Tap again"));
            await loaded();
            seen.focus = document.activeElement.id;
            await pass(30);
            seen.removed = shown($("paired-note"));
            fleet.push(studio);
            await pass(30);
            seen.back = shown($("paired-note"));
            fleet = [fleet[0]];
            await pass(30);
            await click(button($("paired-list"), "Remove Laptop"));
            fleet = [];
            await click(button($("paired-list"), "Tap again"));
            await loaded();
            seen.gone = shown($("paired"));
            fleet = [studio];
            await pass(30);
            seen.gained = shown($("paired"));
            return seen;
            """);

        Assert.Equal("paired-title", Text(seen, "focus"));
        Assert.Equal("Studio was removed.", Text(seen, "removed"));
        Assert.Equal("", Text(seen, "back"));
        Assert.Equal("Paired machines|This machine isn't paired any more.", Text(seen, "gone"));
        Assert.Equal("Paired machines|Studio|Remove Studio", Text(seen, "gained"));
    }

    /// <summary>AC-17: Remove asks first, with the warning, and the last machine's says what the next pairing needs. The
    /// machine that stays then uses the page's own elements.</summary>
    [Fact]
    public async Task Remove_AsksFirst_AndTheOtherMachineStays()
    {
        JsonElement seen = await OnThePage(Two, """
            await loaded();
            const seen = {};
            const studio = button($("paired-list"), "Remove Studio");
            await click(studio);
            seen.warning = shown($("paired-note"));
            await pass(5);
            seen.ended = studio.textContent + shown($("paired-note"));
            await click(studio);
            await click(button($("paired-list"), "Remove Laptop"));
            seen.moved = [...$("paired-list").querySelectorAll("button")].map(one => one.textContent);
            seen.none = posts();
            await click(studio);
            await click(studio);
            await loaded();
            seen.removed = shown($("paired-note"));
            seen.paired = shown($("paired-list"));
            seen.page = shown($("home"));
            seen.blocks = String(blocks().length) + shown($("machines"));
            await click(button($("paired-list"), "Remove Laptop"));
            seen.last = shown($("paired-note"));
            await click(button($("paired-list"), "Tap again"));
            await loaded();
            seen.line = shown($("connection-line"));
            seen.prs = shown($("prs"));
            seen.posts = posts();
            return seen;
            """);

        const string Warning = " goes on reviewing until PRWatch restarts there, so turn it off first.";
        Assert.Equal("Studio" + Warning, Text(seen, "warning"));
        // Unarmed again, and the warning can still be read.
        Assert.Equal("Remove Studio" + "Studio" + Warning, Text(seen, "ended"));
        Assert.Equal(["Tap again to remove Laptop", "Remove Studio"], Lines(seen, "moved"));
        Assert.Empty(Lines(seen, "none"));
        Assert.Equal("Studio was removed.", Text(seen, "removed"));
        Assert.Equal("Laptop|Remove Laptop", Text(seen, "paired"));
        Assert.StartsWith("Laptop is connected.|", Text(seen, "page"), StringComparison.Ordinal);
        Assert.Contains("Title of Anvil", Text(seen, "page"), StringComparison.Ordinal);
        Assert.DoesNotContain("Title of Context", Text(seen, "page"), StringComparison.Ordinal);
        Assert.Equal("0", Text(seen, "blocks"));
        Assert.Equal("Laptop" + Warning + " It is the last paired machine: the next one to pair needs no confirmation.",
            Text(seen, "last"));
        Assert.Equal("No data yet. The page fills in when a worker connects.", Text(seen, "line"));
        Assert.DoesNotContain("Title of", Text(seen, "prs"), StringComparison.Ordinal);
        Assert.Equal(
            [
                "/api/workers/remove {\"worker\":\"d4e5f6" + new string('0', 58) + "\"}",
                "/api/workers/remove {\"worker\":\"a1b2c3" + new string('0', 58) + "\"}",
            ],
            Lines(seen, "posts").Select(post => post.Replace("\"studio\"", "\"d4e5f6" + new string('0', 58) + "\"",
                StringComparison.Ordinal)));
    }

    /// <summary>AC-12, AC-18: markup from a machine is text (the stand-in refuses <c>innerHTML</c>), a name that isn't
    /// one is never shown, equal names get the first 6 digits of the id, and an id that isn't 64 hex digits isn't
    /// used.</summary>
    [Fact]
    public async Task TextsOfEveryMachine_AreOnlyText()
    {
        JsonElement seen = await OnThePage("""
            const markup = "<img src=x onerror=alert(1)>";
            fleet = [
              machine(Laptop, "Mini", "Anvil", { prs: [pull("Anvil", { title: markup, author: markup, url: "javascript:1" })] }),
              machine(Studio, "mini", "Context"),
              machine("f".repeat(64), markup, "Times"),
              machine("../../x", "Path", "Hearth"),
            ];
            """, """
            await loaded();
            const nodes = blocks().flatMap(block => block.all());
            return {
              names: blocks().map(block => shown(inside(block, "machine-name"))),
              title: shown(blocks()[0]).includes("#7 " + markup),
              images: nodes.filter(node => node.tag === "img").length,
              links: blocks()[0].querySelectorAll("a").length,
              attributes: root.all().filter(node => [...node.attributes].some(([name, value]) =>
                name !== "value" && (value.includes("<img") || value.includes("../")))).length,
              markups: shown($("home")).split(markup).length - 1,
              paths: calls.filter(call => call.path.includes("..") || call.path.includes("<")).length,
            };
            """);

        Assert.Equal(["Mini (a1b2c3)", "mini (d4e5f6)", "Machine ffffff"], Lines(seen, "names"));
        Assert.True(seen.GetProperty("title").GetBoolean());
        // The title and the author, and never the name.
        Assert.Equal(2, seen.GetProperty("markups").GetInt32());
        foreach (string none in new[] { "images", "links", "attributes", "paths" })
        {
            Assert.Equal(0, seen.GetProperty(none).GetInt32());
        }
    }
}
