using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch.Tests;

/// <summary>The watcher with two factory roots (job 573): one poll per root in its own folder, status keys per kind, a
/// failing root that leaves the other one working, the base rule per kind, the shared brake and login, and a
/// <c>game</c> PR that starts as a <c>claude</c> PR does (job 574). Each test has its own temp folder with both roots, each with its own fake
/// <c>job.py</c> and calls file; the poll is driven directly (<see cref="WatcherRig.Poll"/>), never by a
/// delay.</summary>
public sealed class WatcherRootTests
{
    private const string Sha = WatcherRig.ShaA;

    // --- AC-4: one poll per root, keys per kind -----------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_WithBothRoots_RunsOnePollPerRootInItsFolder_AndKeepsFactory3OfEachRootApart()
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([WatcherRig.Pr("factory", 3)]);
        rig.GameOutput([WatcherRig.Pr("factory", 3, head: WatcherRig.ShaB)]);

        await rig.Poll();

        JsonElement claudeCall = Assert.Single(rig.Calls());
        Assert.True(claudeCall.GetProperty("cwdIsRoot").GetBoolean());
        Assert.Equal([Path.Combine(rig.Root, "factory", "tools", "job.py"), "pr", "poll"],
            claudeCall.GetProperty("argv").EnumerateArray().Select(item => item.GetString()));
        JsonElement gameCall = Assert.Single(rig.GameCalls());
        Assert.True(gameCall.GetProperty("cwdIsRoot").GetBoolean());
        Assert.Equal([Path.Combine(rig.GameRoot, "factory", "tools", "job.py"), "pr", "poll"],
            gameCall.GetProperty("argv").EnumerateArray().Select(item => item.GetString()));

        Status status = rig.Status.Current;
        Assert.Equal(
            [("claude", "factory", 3, Sha), ("game", "factory", 3, WatcherRig.ShaB)],
            status.Prs.Select(pr => (pr.Root, pr.Project, pr.Number, pr.HeadSha)));
        Assert.Empty(status.RootErrors);
        // AC-1 (job 882): each root's own last good poll, and lastPoll the newest of them.
        Assert.Equal(["claude", "game"], status.RootPolls.Keys);
        Assert.Equal(rig.Clock.GetUtcNow(), status.RootPolls["claude"]);
        Assert.Equal(rig.Clock.GetUtcNow(), status.RootPolls["game"]);
        Assert.Equal(rig.Clock.GetUtcNow(), status.LastPoll);

        // The claude PR starts first (table order, one start per poll); its run is stored under its own key, and the
        // game PR's key stays free.
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("claude", "factory", 3, Sha), (pick.Root, pick.Project, pick.Number, pick.HeadSha));
        Assert.True(rig.Status.Current.Runs.ContainsKey("claude/factory-3"));
        Assert.False(rig.Status.Current.Runs.ContainsKey("game/factory-3"));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_WithOnlyTheClaudeRoot_NeverRunsTheGameFake()
    {
        using WatcherRig rig = new();

        await rig.Poll();

        Assert.Single(rig.Calls());
        Assert.Empty(rig.GameCalls());
    }

    // --- AC-5: one failing root ---------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("exit")]
    [InlineData("invalid-json")]
    public async Task Poll_AFailingGameRoot_IsShownInRootErrors_TheClaudeRootGoesOn_AndAGoodPollClearsIt(string how)
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.GameOutput([WatcherRig.Pr("Gamma", 2)]);
        await rig.Poll();
        Assert.Single(rig.Runner.Calls);
        DateTimeOffset first = rig.Clock.GetUtcNow();
        FailPoll(rig.GameRoot, how);
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Beta", 5)]);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));

        await rig.Poll();

        Status failed = rig.Status.Current;
        StatusError error = Assert.Single(failed.RootErrors, entry => entry.Key == "game").Value;
        Assert.Contains(error.Code, StatusError.PollCodes);
        Assert.False(failed.RootErrors.ContainsKey("claude"));
        // The claude root was polled and updated, and its new PR started; the game root kept its last PRs.
        Assert.Equal(rig.Clock.GetUtcNow(), failed.LastPoll);
        Assert.Contains(failed.Prs, pr => pr is { Root: "claude", Project: "Beta", Number: 5 });
        Assert.Contains(failed.Prs, pr => pr is { Root: "game", Project: "Gamma", Number: 2 });
        Assert.Equal(["Alpha", "Beta"], rig.Runner.Calls.Select(pick => pick.Project));
        // AC-3, AC-8 (job 882): the failed root keeps its old time, the other root's time moves on.
        Assert.Equal(first, failed.RootPolls["game"]);
        Assert.Equal(first.AddMinutes(1), failed.RootPolls["claude"]);
        Assert.Equal(first.AddMinutes(1), failed.LastPoll);

        FakeJobPy.SetExit(rig.GameRoot, 0);
        rig.GameOutput([]);
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await rig.Poll();

        Assert.Empty(rig.Status.Current.RootErrors);
        Assert.DoesNotContain(rig.Status.Current.Prs, pr => pr.Root == "game");
        Assert.Equal(rig.Clock.GetUtcNow(), rig.Status.Current.RootPolls["game"]);
    }

    /// <summary>AC-8 (job 882): a root that never polled well and fails gets no <c>rootPolls</c> entry, and a second
    /// failed poll changes neither its <c>rootErrors</c> entry's code nor <c>rootPolls</c>; the other root's time is
    /// set.</summary>
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("exit")]
    [InlineData("invalid-json")]
    [InlineData("invalid-root")]
    public async Task Poll_ARootThatNeverPolledWell_HasNoRootPollsEntry(string how)
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([]);
        if (how == "invalid-root")
        {
            File.Delete(Path.Combine(rig.GameRoot, "factory", "tools", "job.py"));
        }
        else
        {
            FailPoll(rig.GameRoot, how);
        }

        await rig.Poll();
        string code = rig.Status.Current.RootErrors["game"].Code;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Equal(["claude"], status.RootPolls.Keys);
        Assert.Equal(rig.Clock.GetUtcNow(), status.RootPolls["claude"]);
        Assert.Equal(code, status.RootErrors["game"].Code);
    }

    /// <summary>AC-9 (job 882): after the game path is removed from the settings, the next poll leaves no
    /// <c>rootPolls</c> or <c>rootErrors</c> entry for it.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_AfterTheGameRootIsRemoved_LeavesNoRootPollsEntryForIt()
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([]);
        rig.GameOutput([]);
        await rig.Poll();
        Assert.Equal(["claude", "game"], rig.Status.Current.RootPolls.Keys);

        rig.Change("{\"roots\":{\"game\":{\"path\":null}}}");
        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Equal(["claude"], status.RootPolls.Keys);
        Assert.Empty(status.RootErrors);
        Assert.Equal(rig.Clock.GetUtcNow(), status.RootPolls["claude"]);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_AFailingClaudeRoot_StartsNothingOfIt_ButTheGameRootIsPolled()
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        FakeJobPy.SetExit(rig.Root, 1);
        rig.GameOutput([WatcherRig.Pr("Gamma", 2)]);

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.True(status.RootErrors.ContainsKey("claude"));
        Assert.False(status.RootErrors.ContainsKey("game"));
        Assert.Contains(status.Prs, pr => pr is { Root: "game", Project: "Gamma", Number: 2 });
        // Nothing of the failed claude root starts; the game root goes on (job 574: its PRs start).
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("game", "Gamma", 2), (pick.Root, pick.Project, pick.Number));
    }

    // --- job 574, AC-7: a due game PR starts as a claude PR does ------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_ADueGamePr_IsChecked_Picked_AndStarted_UnderItsOwnKey()
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.GameOutput([WatcherRig.Pr("Kessa", 2)]);

        await rig.Poll();

        Assert.Equal(["Kessa-2"], rig.Check.Calls);
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(new ReviewPick("game", "Kessa", 2, Sha, true, null, Url: WatcherRig.Url(2)), pick);
        Status status = rig.Status.Current;
        Assert.Equal(("game", "Kessa", 2), (status.Pick?.Root, status.Pick?.Project, status.Pick?.Number));
        Assert.True(status.Runs.ContainsKey("game/Kessa-2"));
        Assert.False(status.Runs.ContainsKey("claude/Kessa-2"));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("review")]
    [InlineData("merge")]
    [InlineData("cancel")]
    public async Task Poll_AGamePrWithARequest_HandsTheRequestToTheRun(string request)
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.GameOutput([WatcherRig.Pr("Kessa", 3, request: request)]);

        await rig.Poll();

        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("game", "Kessa", 3, request), (pick.Root, pick.Project, pick.Number, pick.Request));
        Assert.Equal(request, rig.Status.Current.Runs["game/Kessa-3"].Request);
    }

    // --- AC-9: the base rule per kind ----------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("game", "Gamma", "develop", false)]
    [InlineData("game", "Gamma", "main", false)]
    [InlineData("game", "factory", "develop", false)]
    [InlineData("game", "factory", "main", false)]
    [InlineData("game", "Gamma", "feature", true)]
    [InlineData("game", "factory", "release", true)]
    [InlineData("game", "Gamma", null, true)]
    [InlineData("claude", "Alpha", "develop", false)]
    [InlineData("claude", "factory", "main", false)]
    [InlineData("claude", "factory", "develop", false)]
    [InlineData("claude", "factory", "feature", true)]
    public async Task Poll_JudgesTheBaseByThePrsKind(string kind, string project, string? branch, bool refused)
    {
        using WatcherRig rig = new();
        rig.AddGame();
        JsonObject pr = WatcherRig.Pr(project, 1);
        pr["base"] = branch;
        if (kind == "game")
        {
            rig.GameOutput([pr]);
        }
        else
        {
            rig.Output([pr]);
        }

        await rig.Poll();

        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        Assert.Equal(kind, stored.Root);
        Assert.Equal(refused, stored.BaseRefused);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("develop", true)]
    [InlineData("main", true)]
    [InlineData("Develop", false)]
    [InlineData("feature", false)]
    [InlineData(null, false)]
    public void IsBase_ForTheGameKind_TakesExactlyDevelopOrMain_ForEveryProject(string? branch, bool expected)
    {
        Assert.Equal(expected, PrRules.IsBase("game", "Gamma", branch));
        Assert.Equal(expected, PrRules.IsBase("game", "factory", branch));
    }

    // --- AC-10: shared brake and login, pick order ---------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("needs-login")]
    [InlineData("brake")]
    public async Task Poll_ALoginOrBrakeState_BlocksTheStartsOfBothRoots(string condition)
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.GameOutput([WatcherRig.Pr("Gamma", 2)]);
        if (condition == "needs-login")
        {
            rig.Status.Update(status => status with { Login = new LoginStatus { State = LoginStatus.NeedsLogin } });
        }
        else
        {
            rig.Status.Update(status => status with
            {
                PlanUsage = new PlanUsage { Limited = true, At = rig.Clock.GetUtcNow() },
            });
        }

        await rig.Poll();

        Assert.Equal(2, rig.Status.Current.Prs.Count);
        Assert.Empty(rig.Runner.Calls);
        Assert.Empty(rig.Check.Calls);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Choose_GoesThroughTheRootsInTableOrder_ThenThePrOrder()
    {
        DateTimeOffset now = FakeClock.DefaultNow;
        PrStatus game = Due("game", "Alpha", 1, now);
        PrStatus claudeB = Due("claude", "Beta", 7, now);
        PrStatus claudeA = Due("claude", "Alpha", 9, now);
        Status status = new() { Prs = [game, claudeB, claudeA] };
        Settings settings = new() { QuietMinutes = 10 };

        ReviewPick? pick = Watcher.Choose(status, settings, new HashSet<string>(StringComparer.Ordinal), now);

        Assert.Equal(new ReviewPick("claude", "Beta", 7, Sha, true, null), pick);
        Assert.Equal(new ReviewPick("game", "Alpha", 1, Sha, true, null), Watcher.Choose(status with { Prs = [game] },
            settings, new HashSet<string>(StringComparer.Ordinal), now));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Choose_AnActiveJobBlocksOnlyThatProjectOfItsOwnRoot()
    {
        DateTimeOffset now = FakeClock.DefaultNow;
        Status status = new() { Prs = [Due("claude", "Alpha", 1, now)] };
        Settings settings = new() { QuietMinutes = 10 };

        Assert.Null(Watcher.Choose(status, settings, new HashSet<string>(["claude/Alpha"]), now));
        Assert.NotNull(Watcher.Choose(status, settings, new HashSet<string>(["game/Alpha"]), now));
    }

    // --- AC-7: PrRules.MayAutoMerge per kind ---------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("claude", null, true)]
    [InlineData("claude", true, true)]
    [InlineData("claude", false, false)]
    [InlineData("game", true, true)]
    [InlineData("game", null, false)]
    [InlineData("game", false, false)]
    [InlineData("wood", true, false)]
    [InlineData("wood", null, false)]
    public void MayAutoMerge_FollowsTheKindsCiRule(string kind, bool? ci, bool expected)
    {
        Assert.Equal(expected, PrRules.MayAutoMerge(kind, ci));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{}", null)]
    [InlineData("{\"ci\":true}", true)]
    [InlineData("{\"ci\":false}", false)]
    [InlineData("{\"ci\":null}", false)]
    [InlineData("{\"ci\":\"true\"}", false)]
    [InlineData("{\"ci\":1}", false)]
    public void ReadCi_IsNullOnlyWhenMissing_AndTrueOnlyForJsonTrue(string json, bool? expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal(expected, PrRules.ReadCi(document.RootElement));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(null, null)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("null", false)]
    [InlineData("\"true\"", false)]
    public async Task Poll_HandsThePolledCiOnToThePick(string? ci, bool? expected)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        if (ci is not null)
        {
            pr["ci"] = JsonNode.Parse(ci);
        }

        rig.Output([pr]);

        await rig.Poll();

        Assert.Equal(expected, Assert.Single(rig.Status.Current.Prs).Ci);
        Assert.Equal(expected, Assert.Single(rig.Runner.Calls).Ci);
    }

    private static PrStatus Due(string root, string project, int number, DateTimeOffset now)
    {
        return new PrStatus
        {
            Root = root,
            Project = project,
            Number = number,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = now.AddMinutes(-11),
            Trusted = true,
        };
    }

    private static void FailPoll(string root, string how)
    {
        if (how == "exit")
        {
            FakeJobPy.SetExit(root, 1);
        }
        else
        {
            FakeJobPy.SetOutput(root, "{\"prs\": [");
        }
    }
}
