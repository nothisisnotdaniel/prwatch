using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary>The watcher (backlog item 3): the poll process, its output rules, the stored PRs and skips, the pick,
/// the runner hand-off, the loop and the <c>runs</c> keys. Each test has its own temp folder, factory root, fake
/// <c>job.py</c> and clock; nothing writes into the root.</summary>
public sealed class WatcherTests
{
    private const string Sha = WatcherRig.ShaA;

    // Variables that /usr/bin/python3 on macOS (the Command Line Tools shim) adds itself.
    private static readonly string[] InterpreterVariables =
        ["SDKROOT", "LC_CTYPE", "__CF_USER_TEXT_ENCODING", "CPATH", "LIBRARY_PATH", "MANPATH"];

    // --- AC-1: the process -----------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_RunsTheFirstPython3OnTheFixedPath_WithTheFixedArgvCwdStdinAndEnvironment()
    {
        Dictionary<string, string> variables = new(StringComparer.Ordinal)
        {
            ["HOME"] = "/h-test",
            ["USER"] = "u-test",
            ["TMPDIR"] = "/t-test",
            ["SECRET_X"] = "do-not-pass",
            ["CLAUDE_CODE_OAUTH_TOKEN"] = "do-not-pass",
        };
        using WatcherRig rig = new(readVariable: Reader(variables));

        await rig.Poll();

        string expected = PollRunner.FixedPath.Split(':')
            .Select(folder => Path.Combine(folder, "python3"))
            .First(File.Exists);
        Assert.Equal(expected, PollRunner.FindPython());
        JsonElement call = Assert.Single(rig.Calls());
        string[] argv = [.. call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!)];
        Assert.Equal([Path.Combine(rig.Root, "factory", "tools", "job.py"), "pr", "poll"], argv);
        Assert.True(call.GetProperty("cwdIsRoot").GetBoolean());
        Assert.Equal("", call.GetProperty("stdin").GetString());
        JsonElement env = call.GetProperty("env");
        Assert.Equal(PollRunner.FixedPath, env.GetProperty("PATH").GetString());
        Assert.Equal("/h-test", env.GetProperty("HOME").GetString());
        Assert.Equal("u-test", env.GetProperty("USER").GetString());
        Assert.Equal("/t-test", env.GetProperty("TMPDIR").GetString());
        Assert.False(env.TryGetProperty("SECRET_X", out _));
        Assert.False(env.TryGetProperty("CLAUDE_CODE_OAUTH_TOKEN", out _));
        AssertOnly(env, ["HOME", "USER", "TMPDIR", "PATH"]);
        Assert.Null(rig.Status.Current.LastError);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_WithAReaderThatReturnsNothing_PassesOnOnlyThePath()
    {
        using WatcherRig rig = new(readVariable: name => name == "USER" ? null : "");

        await rig.Poll();

        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        Assert.Equal(PollRunner.FixedPath, env.GetProperty("PATH").GetString());
        AssertOnly(env, ["PATH"]);
        Assert.Null(rig.Status.Current.LastError);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_WithoutAReader_PassesOnTheProcessHome()
    {
        using WatcherRig rig = new();

        await rig.Poll();

        JsonElement env = Assert.Single(rig.Calls()).GetProperty("env");
        if (Environment.GetEnvironmentVariable("HOME") is { Length: > 0 } home)
        {
            Assert.Equal(home, env.GetProperty("HOME").GetString());
        }

        Assert.Equal(PollRunner.FixedPath, env.GetProperty("PATH").GetString());
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_WithAPathWithoutPython3_RunsNothing_AndRecordsPythonMissing()
    {
        string empty = Path.Combine(Path.GetTempPath(), "prwatch-nopython-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            using WatcherRig rig = new(searchPath: empty);

            await rig.Poll();

            Assert.Null(PollRunner.FindPython(empty));
            Assert.False(File.Exists(rig.CallsFile));
            Assert.Equal(StatusError.PythonMissing, rig.Status.Current.LastError?.Code);
            Assert.Null(rig.Status.Current.LastPoll);
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    // --- AC-2: failures --------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("exit", StatusError.PollFailed)]
    [InlineData("garbage", StatusError.PollOutputInvalid)]
    [InlineData("array", StatusError.PollOutputInvalid)]
    [InlineData("no-skipped", StatusError.PollOutputInvalid)]
    [InlineData("prs-object", StatusError.PollOutputInvalid)]
    [InlineData("huge", StatusError.PollOutputInvalid)]
    public async Task FailedPoll_RecordsItsCode_KeepsPrsAndLastPoll_AndPicksNothing(string kind, string code)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        await rig.Poll();
        Status before = rig.Status.Current;
        Assert.NotNull(before.Pick);
        Assert.Single(rig.Runner.Calls);
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        switch (kind)
        {
            case "exit":
                FakeJobPy.SetExit(rig.Root, 3);
                break;
            case "garbage":
                FakeJobPy.SetOutput(rig.Root, "not json at all {");
                break;
            case "array":
                FakeJobPy.SetOutput(rig.Root, "[]");
                break;
            case "no-skipped":
                FakeJobPy.SetOutput(rig.Root, "{\"prs\":[]}");
                break;
            case "prs-object":
                FakeJobPy.SetOutput(rig.Root, "{\"prs\":{},\"skipped\":[]}");
                break;
            default:
                FakeJobPy.SetOutput(rig.Root,
                    "{\"prs\":[],\"skipped\":[],\"pad\":\"" + new string('x', PollRunner.MaxOutputBytes) + "\"}");
                break;
        }

        await rig.Poll();

        Status after = rig.Status.Current;
        Assert.Equal(code, after.LastError?.Code);
        Assert.Equal(rig.Clock.GetUtcNow(), after.LastError?.At);
        Assert.Equal(before.LastPoll, after.LastPoll);
        Assert.Equal(before.RootPolls, after.RootPolls);
        Assert.Equal(before.LastPoll, after.RootPolls[RootKinds.Claude]);
        Assert.Equal(before.Prs, after.Prs);
        Assert.Null(after.Pick);
        Assert.Single(rig.Runner.Calls);
        Assert.Equal(2, rig.Calls().Count);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_OverTheTimeout_IsKilledWithItsTree_AndGivesPollTimeout()
    {
        using WatcherRig rig = new(timeout: TimeSpan.FromSeconds(1));
        FakeJobPy.SetSleep(rig.Root, 60);
        Stopwatch watch = Stopwatch.StartNew();

        await rig.Poll();

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(30));
        Assert.Equal(StatusError.PollTimeout, rig.Status.Current.LastError?.Code);
        Assert.Null(rig.Status.Current.LastPoll);
        Assert.Empty(rig.Status.Current.RootPolls);
        int pid = Assert.Single(rig.Calls()).GetProperty("pid").GetInt32();
        await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the poll to exit");
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void PollTimeout_ComesFromTheConfig_WithADefaultOf120Seconds()
    {
        IConfiguration none = new ConfigurationBuilder().Build();
        IConfiguration one = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["PollTimeoutSeconds"] = "1" })
            .Build();

        Assert.Equal(TimeSpan.FromSeconds(120), PollRunner.FromConfiguration(none).Timeout);
        Assert.Equal(TimeSpan.FromSeconds(1), PollRunner.FromConfiguration(one).Timeout);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Stderr_IsNeverStored()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        string file = File.ReadAllText(rig.Status.Path);
        Assert.DoesNotContain("FAKE-STDERR-MARKER", file, StringComparison.Ordinal);
        Assert.DoesNotContain("FAKE-STDERR-MARKER", JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.Options),
            StringComparison.Ordinal);
    }

    // --- AC-3: stored PRs ------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_KeepsOnlyValidPrs_SortedAndCapped_WithCleanedText()
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"projects\":[\"Alpha\",\"factory\"]}}}");
        JsonObject longText = WatcherRig.Pr("Alpha", 10);
        longText["title"] = new string('t', 250);
        longText["author"] = new string('a', 150);
        longText["url"] = "https://github.com/owner/repo/pull/11";
        JsonObject httpUrl = WatcherRig.Pr("Alpha", 3);
        httpUrl["url"] = "http://github.com/owner/repo/pull/3";
        JsonObject suffixUrl = WatcherRig.Pr("Alpha", 4);
        suffixUrl["url"] = "https://github.com/owner/repo/pull/4/files";
        JsonObject noTitle = WatcherRig.Pr("factory", 1, round: WatcherRig.Round(2, WatcherRig.ShaB, current: false));
        noTitle["title"] = 5;
        noTitle.Remove("author");
        List<JsonObject> prs =
        [
            longText, httpUrl, suffixUrl, noTitle,
            WatcherRig.Pr("Alpha", 2, request: "merge"),
            WatcherRig.Pr("Beta", 1),
            WatcherRig.Pr("Gamma", 1),
            WatcherRig.Pr("NotAProject", 1),
            WatcherRig.Pr("Alpha", 20, head: Sha.ToUpperInvariant()),
            WatcherRig.Pr("Alpha", 21, head: Sha[..39]),
            Set(WatcherRig.Pr("Alpha", 22), "number", 0),
            Set(WatcherRig.Pr("Alpha", 23), "number", 1_000_000_000),
            Set(WatcherRig.Pr("Alpha", 24), "number", "24"),
            Set(WatcherRig.Pr("Alpha", 25), "number", 25.5),
            Set(WatcherRig.Pr("Alpha", 26), "trusted", "yes"),
            Set(WatcherRig.Pr("Alpha", 27), "request", "approve"),
            Without(WatcherRig.Pr("Alpha", 28), "request"),
            Without(WatcherRig.Pr("Alpha", 29), "round"),
            WatcherRig.Pr("Alpha", 30, round: WatcherRig.Round(1, "nope", current: false)),
            WatcherRig.Pr("Alpha", 31, round: Without(WatcherRig.Round(1, Sha, current: false), "current")),
            WatcherRig.Pr("Alpha", 32, round: Set(WatcherRig.Round(1, Sha, current: false), "k", "1")),
            Without(WatcherRig.Pr("Alpha", 33), "trusted"),
            Set(WatcherRig.Pr("Alpha", 34), "project", null),
        ];
        rig.Output(prs);

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Equal(rig.Clock.GetUtcNow(), status.LastPoll);
        Assert.Equal(
            ["Alpha-2", "Alpha-3", "Alpha-4", "Alpha-10", "factory-1"],
            status.Prs.Select(pr => PrRules.PrFolder(pr.Project, pr.Number)));
        PrStatus capped = status.Prs[3];
        Assert.Equal(new string('t', 200), capped.Title);
        Assert.Equal(new string('a', 100), capped.Author);
        Assert.Null(capped.Url);
        Assert.Null(status.Prs[1].Url);
        Assert.Null(status.Prs[2].Url);
        Assert.Equal("https://github.com/owner/repo/pull/2", status.Prs[0].Url);
        Assert.Equal("merge", status.Prs[0].Request);
        PrStatus factory = status.Prs[4];
        Assert.Equal("", factory.Title);
        Assert.Equal("", factory.Author);
        Assert.Equal(
            new RoundStatus
            {
                K = 2, HeadSha = WatcherRig.ShaB, Current = false, Clean = false, Tests = "pass", Mergeable = true,
            },
            factory.Round);
        Assert.Equal(rig.Clock.GetUtcNow(), factory.HeadSeenAt);
        Assert.True(factory.Trusted);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_KeepsAtMost500Prs()
    {
        using WatcherRig rig = new();
        rig.Output(Enumerable.Range(1, 600).Reverse().Select(number => WatcherRig.Pr("Beta", number)));

        await rig.Poll();

        Assert.Equal(500, rig.Status.Current.Prs.Count);
        Assert.Equal(Enumerable.Range(1, 500), rig.Status.Current.Prs.Select(pr => pr.Number));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_ClearsPollErrors_ButKeepsOthers()
    {
        using WatcherRig rig = new();
        FakeJobPy.SetExit(rig.Root, 1);
        await rig.Poll();
        Assert.Equal(StatusError.PollFailed, rig.Status.Current.LastError?.Code);
        File.Delete(Path.Combine(rig.Root, "factory", "tools", "poll-exit"));

        await rig.Poll();
        Assert.Null(rig.Status.Current.LastError);

        rig.Status.RecordError(StatusError.SettingsUnreadable);
        await rig.Poll();
        Assert.Equal(StatusError.SettingsUnreadable, rig.Status.Current.LastError?.Code);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_WithAnInvalidRoot_RunsNothing_AndRecordsPollFailed()
    {
        using WatcherRig rig = new();
        File.Delete(Path.Combine(rig.Root, "factory", "modes.json"));

        await rig.Poll();

        Assert.False(File.Exists(rig.CallsFile));
        Assert.Equal(StatusError.PollFailed, rig.Status.Current.LastError?.Code);
    }

    // --- AC-4: headSeenAt ------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task HeadSeenAt_IsTheFirstPollOfTheHead_KeptWhileTheHeadStays()
    {
        using WatcherRig rig = new();
        DateTimeOffset first = rig.Clock.GetUtcNow();
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Beta", 1)]);
        await rig.Poll();

        rig.Clock.Advance(TimeSpan.FromMinutes(3));
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Beta", 1, head: WatcherRig.ShaB)]);
        await rig.Poll();

        Assert.Equal(first, rig.Status.Current.Prs[0].HeadSeenAt);
        Assert.Equal(first.AddMinutes(3), rig.Status.Current.Prs[1].HeadSeenAt);

        rig.Clock.Advance(TimeSpan.FromMinutes(3));
        rig.Open();
        await rig.Poll();
        Assert.Equal(first, rig.Status.Current.Prs[0].HeadSeenAt);
        Assert.Equal(first.AddMinutes(3), rig.Status.Current.Prs[1].HeadSeenAt);
        Assert.Equal(first.AddMinutes(6), rig.Status.Current.LastPoll);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task HeadSeenAt_SurvivesARestartOfTheHost()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-restart-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            string root = TestFactoryRoot.Create(folder);
            string calls = Path.Combine(folder, "poll-calls.jsonl");
            FakeJobPy.Write(root, calls);
            FakeJobPy.SetOutput(root, "{\"prs\":[" + WatcherRig.Pr("Alpha", 7).ToJsonString() + "],\"skipped\":[]}");
            string hash = TestFactoryRoot.Hash(root);
            using (PrWatchFactory first = new(folder, ownsFolder: false) { FactoryRoot = root })
            {
                await first.Services.GetRequiredService<Watcher>().PollOnceAsync(CancellationToken.None);
            }

            using PrWatchFactory second = new(folder, ownsFolder: false) { FactoryRoot = root };
            second.Clock.Advance(TimeSpan.FromMinutes(30));
            using HttpClient client = second.CreateTokenClient();
            await second.Services.GetRequiredService<Watcher>().PollOnceAsync(CancellationToken.None);
            using JsonDocument body = JsonDocument.Parse(await client.GetStringAsync("/api/status"));

            Assert.Equal("2026-11-26T10:30:00.000Z", body.RootElement.GetProperty("lastPoll").GetString());
            JsonElement pr = Assert.Single(body.RootElement.GetProperty("prs").EnumerateArray());
            Assert.Equal("2026-11-26T10:00:00.000Z", pr.GetProperty("headSeenAt").GetString());
            Assert.Equal(hash, TestFactoryRoot.Hash(root));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- AC-5: skipped ---------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Skipped_HoldsFixedCodes_AndJobActiveFromTheStateFiles()
    {
        using WatcherRig rig = new();
        rig.Output([], [
            Skip("Alpha", "gh is not installed"),
            Skip("Beta", "no origin remote"),
            Skip("factory", "gh pr list failed: HTTP 401 secret-ish text"),
            Skip("Alpha", "something new"),
            new JsonObject { ["project"] = "Beta", ["reason"] = 3 },
            Skip("Gamma", "no origin remote"),
            new JsonObject { ["reason"] = "no origin remote" },
        ]);
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"build\"}");
        rig.Job("2-b", "{\"project\":\"Beta\",\"stage\":\"done\"}");
        rig.Job("3-c", "{\"project\":\"Beta\",\"stage\":");
        rig.Job("4-d", "{\"project\":\"factory\",\"stage\":\"approve\"}");
        rig.Job("6-f", "{\"project\":\"Gamma\",\"stage\":\"spec\"}");
        rig.Job("7-g", "[\"Beta\",\"spec\"]");

        // The too-large (5-e) and linked (8-link) jobs of story 898 now fail closed (ActiveJobsNoFollowTests).
        await rig.Poll();

        Assert.Equal(
            [
                ("Alpha", "gh_missing"), ("Beta", "no_remote"), ("factory", "gh_failed"), ("Alpha", "unknown"),
                ("Beta", "unknown"), ("Alpha", "job_active"), ("factory", "job_active"),
            ],
            rig.Status.Current.Skipped.Select(skip => (skip.Project, skip.Reason)));
        string file = File.ReadAllText(rig.Status.Path);
        Assert.DoesNotContain("gh pr list failed", file, StringComparison.Ordinal);
        Assert.DoesNotContain("something new", file, StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("spec", true)]
    [InlineData("build", true)]
    [InlineData("review", true)]
    [InlineData("approve", true)]
    [InlineData("done", false)]
    [InlineData("merged", false)]
    public async Task JobActive_OnlyForTheBusyStages(string stage, bool active)
    {
        using WatcherRig rig = new();
        rig.Job("9-x", "{\"project\":\"Beta\",\"stage\":\"" + stage + "\"}");

        await rig.Poll();

        Assert.Equal(active, rig.Status.Current.Skipped.Contains(new SkipStatus { Project = "Beta", Reason = "job_active" }));
    }

    // --- AC-6/7: the pick and the runner ---------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("trusted", true)]
    [InlineData("round-current", false)]
    [InlineData("round-stale", true)]
    [InlineData("quiet-not-met", false)]
    [InlineData("quiet-met", true)]
    [InlineData("untrusted", false)]
    [InlineData("untrusted-review-request", true)]
    [InlineData("untrusted-merge-request", true)]
    [InlineData("auto-review-off", false)]
    [InlineData("job-active", false)]
    [InlineData("same-head-ran", false)]
    [InlineData("same-head-ran-review-request", true)]
    [InlineData("other-head-ran", true)]
    [InlineData("runner-busy", false)]
    [InlineData("brake-holding", false)]
    [InlineData("needs-login", false)]
    public async Task Pick_FollowsEachRule(string rule, bool picked)
    {
        using WatcherRig rig = new();
        JsonObject pr = rule switch
        {
            "round-current" => WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, Sha, current: true)),
            "round-stale" => WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, WatcherRig.ShaB, current: false)),
            "untrusted" => WatcherRig.Pr("Alpha", 1, trusted: false),
            "untrusted-review-request" => WatcherRig.Pr("Alpha", 1, trusted: false, request: "review"),
            "untrusted-merge-request" => WatcherRig.Pr("Alpha", 1, trusted: false, request: "merge"),
            "same-head-ran-review-request" => WatcherRig.Pr("Alpha", 1, request: "review"),
            _ => WatcherRig.Pr("Alpha", 1),
        };
        rig.Output([pr]);
        switch (rule)
        {
            case "quiet-not-met":
            case "quiet-met":
                rig.Change("{\"quietMinutes\":10}");
                break;
            case "auto-review-off":
                rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":false}}}");
                break;
            case "job-active":
                rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"review\"}");
                break;
            case "same-head-ran":
            case "same-head-ran-review-request":
                SetRun(rig, "claude/Alpha-1", Sha);
                break;
            case "other-head-ran":
                SetRun(rig, "claude/Alpha-1", WatcherRig.ShaB);
                break;
            case "runner-busy":
                rig.Runner.IsBusy = true;
                break;
            case "brake-holding":
                rig.Status.Update(status => status with
                {
                    PlanUsage = new PlanUsage { Limited = true, At = rig.Clock.GetUtcNow() },
                });
                break;
            case "needs-login":
                rig.Status.Update(status => status with { Login = new LoginStatus { State = LoginStatus.NeedsLogin } });
                break;
            default:
                break;
        }

        string hash = TestFactoryRoot.Hash(rig.Root);
        if (rule == "quiet-met")
        {
            await rig.Poll();
            Assert.Empty(rig.Runner.Calls);
            rig.Clock.Advance(TimeSpan.FromMinutes(10));
        }

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Equal(hash, TestFactoryRoot.Hash(rig.Root));
        if (picked)
        {
            ReviewPick call = Assert.Single(rig.Runner.Calls);
            Assert.Equal(("Alpha", 1, Sha), (call.Project, call.Number, call.HeadSha));
            Assert.Equal(
                new PickStatus { Project = "Alpha", Number = 1, HeadSha = Sha, At = rig.Clock.GetUtcNow() },
                status.Pick);
            Assert.Equal(Sha, status.Runs["claude/Alpha-1"].HeadSha);
            Assert.Equal(rig.Clock.GetUtcNow(), status.Runs["claude/Alpha-1"].StartedAt);
        }
        else
        {
            Assert.Empty(rig.Runner.Calls);
            Assert.Null(status.Pick);
        }
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Pick_TakesOnlyTheFirstEligiblePr_AndCallsTheRunnerOnce()
    {
        using WatcherRig rig = new();
        rig.Output([
            WatcherRig.Pr("Beta", 1),
            WatcherRig.Pr("Alpha", 5),
            WatcherRig.Pr("Alpha", 2, round: WatcherRig.Round(1, Sha, current: true)),
        ]);

        await rig.Poll();

        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(new ReviewPick("claude", "Alpha", 5, Sha, true, null, Url: WatcherRig.Url(5)), call);
        Assert.Equal(["claude/Alpha-5"], rig.Status.Current.Runs.Keys);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Runner_ReturningFalse_LeavesRunsAsTheyWere()
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        SetRun(rig, "claude/Alpha-1", WatcherRig.ShaB);
        RunStatus before = rig.Status.Current.Runs["claude/Alpha-1"];
        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Assert.Single(rig.Runner.Calls);
        Assert.Same(before, rig.Status.Current.Runs["claude/Alpha-1"]);
        Assert.Null(rig.Status.Current.Pick);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Production_RegistersTheClaudeRunner_WhichStartsNothingWhileDisabled()
    {
        using PrWatchFactory factory = new();
        using HttpClient client = factory.CreateClient();
        using HttpResponseMessage health = await client.GetAsync("/health");

        IReviewRunner runner = factory.Services.GetRequiredService<IReviewRunner>();

        Assert.IsType<ClaudeReviewRunner>(runner);
        Assert.False(runner.IsBusy);
        Assert.False(runner.TryStart(new ReviewPick("claude", "Alpha", 1, Sha, true, null)));
    }

    // --- job 425: requests in Choose ------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("none", "plain", true)]
    [InlineData("none", "round-current", false)]
    [InlineData("none", "untrusted", false)]
    [InlineData("none", "auto-review-off", false)]
    [InlineData("none", "same-head-ran", false)]
    [InlineData("none", "brake", false)]
    [InlineData("none", "needs-login", false)]
    [InlineData("none", "job-active", false)]
    [InlineData("none", "quiet", false)]
    [InlineData("review", "plain", true)]
    [InlineData("merge", "plain", true)]
    [InlineData("cancel", "plain", true)]
    [InlineData("review", "round-current", true)]
    [InlineData("merge", "round-current", true)]
    [InlineData("cancel", "round-current", true)]
    [InlineData("review", "untrusted", true)]
    [InlineData("merge", "untrusted", true)]
    [InlineData("cancel", "untrusted", true)]
    [InlineData("review", "auto-review-off", true)]
    [InlineData("merge", "auto-review-off", true)]
    [InlineData("cancel", "auto-review-off", true)]
    [InlineData("review", "same-head-ran", true)]
    [InlineData("merge", "same-head-ran", true)]
    [InlineData("cancel", "same-head-ran", true)]
    [InlineData("review", "brake", false)]
    [InlineData("merge", "brake", false)]
    [InlineData("cancel", "brake", false)]
    [InlineData("review", "needs-login", false)]
    [InlineData("merge", "needs-login", false)]
    [InlineData("cancel", "needs-login", false)]
    [InlineData("review", "job-active", false)]
    [InlineData("merge", "job-active", false)]
    [InlineData("cancel", "job-active", false)]
    [InlineData("review", "quiet", false)]
    [InlineData("merge", "quiet", false)]
    [InlineData("cancel", "quiet", false)]
    public void Choose_ARequestBypassesRoundTrustAndSameHead_ButNotBrakeLoginJobOrQuiet(
        string request, string condition, bool picked)
    {
        DateTimeOffset now = FakeClock.DefaultNow;
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = condition == "quiet" ? now.AddMinutes(-9) : now.AddMinutes(-11),
            Trusted = condition != "untrusted",
            Request = request == "none" ? null : request,
            Round = condition == "round-current"
                ? new RoundStatus { K = 1, HeadSha = Sha, Current = true, Clean = true }
                : null,
        };
        Status status = new()
        {
            Prs = [pr],
            Runs = condition == "same-head-ran"
                ? Status.Initial.Runs.SetItem("claude/Alpha-4", new RunStatus { HeadSha = Sha, ExitCode = 0 })
                : Status.Initial.Runs,
            Brake = condition == "brake" ? new BrakeStatus { Holding = true, Reason = TokenBrake.RateLimited } : new(),
            Login = condition == "needs-login" ? new LoginStatus { State = LoginStatus.NeedsLogin } : new(),
        };
        Settings settings = new() { QuietMinutes = 10, Roots = new() { Claude = new() { AutoReviewTrusted = condition != "auto-review-off" } } };
        HashSet<string> active = condition == "job-active" ? ["claude/Alpha"] : [];

        ReviewPick? pick = Watcher.Choose(status, settings, active, now);

        if (picked)
        {
            Assert.Equal(new ReviewPick("claude", "Alpha", 4, Sha, condition != "untrusted", pr.Request), pick);
        }
        else
        {
            Assert.Null(pick);
        }
    }

    // --- job 874: the brake hint changes no rule: a Merge tap still waits for the runs-per-hour brake ---

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Choose_AMergeTapForTheHead_StillWaitsWhileTheRunsPerHourBrakeHolds()
    {
        DateTimeOffset now = FakeClock.DefaultNow;
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = now.AddMinutes(-30),
            Trusted = false,
            Request = "merge",
            Round = new RoundStatus { K = 1, HeadSha = Sha, Current = true, Clean = true },
        };
        Status status = new()
        {
            Prs = [pr],
            Taps = Status.Initial.Taps.SetItem("claude/Alpha-4",
                new TapStatus { Action = "merge", HeadSha = Sha, At = now.AddMinutes(-1) }),
            Brake = new BrakeStatus { Holding = true, Reason = TokenBrake.RunsPerHour, Until = now.AddMinutes(40) },
        };

        HashSet<string> active = [];

        Assert.Null(Watcher.Choose(status, new Settings(), active, now));
        Assert.NotNull(Watcher.Choose(status with { Brake = new() }, new Settings(), active, now));
    }

    // --- job 449: each tap starts at most one run ---------------------------------------------------

    // state: what the runs and taps say about the PR's "review" request; condition: why the ordinary rules alone
    // would not pick it ("plain": trusted, auto-review on, no current round).
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("no-run", "plain", true)]
    [InlineData("no-run", "round-current", true)]
    [InlineData("no-run", "untrusted", true)]
    [InlineData("no-run", "auto-review-off", true)]
    [InlineData("run-without-request", "plain", true)]
    [InlineData("run-without-request", "round-current", true)]
    [InlineData("run-without-request", "untrusted", true)]
    [InlineData("run-without-request", "auto-review-off", true)]
    [InlineData("run-for-another-head", "plain", true)]
    [InlineData("run-for-another-head", "round-current", true)]
    [InlineData("run-for-another-head", "untrusted", true)]
    [InlineData("run-for-another-head", "auto-review-off", true)]
    [InlineData("tap-after-run", "plain", true)]
    [InlineData("tap-after-run", "round-current", true)]
    [InlineData("tap-after-run", "untrusted", true)]
    [InlineData("tap-after-run", "auto-review-off", true)]
    [InlineData("used-no-tap", "plain", false)]
    [InlineData("used-no-tap", "round-current", false)]
    [InlineData("used-no-tap", "untrusted", false)]
    [InlineData("used-no-tap", "auto-review-off", false)]
    [InlineData("used-tap-at-start", "plain", false)]
    [InlineData("used-tap-at-start", "round-current", false)]
    [InlineData("used-tap-at-start", "untrusted", false)]
    [InlineData("used-tap-at-start", "auto-review-off", false)]
    [InlineData("used-tap-before-run", "plain", false)]
    [InlineData("used-tap-before-run", "round-current", false)]
    [InlineData("used-tap-before-run", "untrusted", false)]
    [InlineData("used-tap-before-run", "auto-review-off", false)]
    [InlineData("tap-for-another-head-no-run", "plain", false)]
    [InlineData("tap-for-another-head-no-run", "untrusted", false)]
    [InlineData("tap-for-another-head-run-there", "plain", false)]
    [InlineData("tap-for-another-head-run-there", "untrusted", false)]
    [InlineData("tap-for-another-head-run-there", "round-current", false)]
    [InlineData("tap-for-another-head-run-there", "auto-review-off", false)]
    [InlineData("no-tap-run-for-another-head", "untrusted", false)]
    [InlineData("no-tap-run-for-another-head", "round-current", false)]
    public void Choose_AUsedRequest_SkipsNoRule_AnUnusedOneStillBypassesThem(
        string state, string condition, bool picked)
    {
        DateTimeOffset now = FakeClock.DefaultNow;
        DateTimeOffset started = now.AddMinutes(-5);
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = now.AddMinutes(-30),
            Trusted = condition != "untrusted",
            Request = "review",
            Round = condition == "round-current"
                ? new RoundStatus { K = 1, HeadSha = Sha, Current = true, Clean = true }
                : null,
        };
        RunStatus? run = state switch
        {
            "no-run" or "tap-for-another-head-no-run" => null,
            "tap-for-another-head-run-there" or "no-tap-run-for-another-head" =>
                new RunStatus { HeadSha = WatcherRig.ShaB, StartedAt = started, EndedAt = started, Request = "review" },
            "run-without-request" => new RunStatus { HeadSha = Sha, StartedAt = started, EndedAt = started },
            "run-for-another-head" => new RunStatus { HeadSha = WatcherRig.ShaB, StartedAt = started, Request = "review" },
            _ => new RunStatus { HeadSha = Sha, StartedAt = started, EndedAt = started, Request = "review" },
        };
        DateTimeOffset? tapped = state switch
        {
            "tap-after-run" => started.AddSeconds(1),
            "used-tap-at-start" => started,
            "used-tap-before-run" => started.AddSeconds(-1),
            "used-no-tap" or "no-tap-run-for-another-head" => null,
            _ => started.AddMinutes(-1),
        };
        string tappedHead = state.StartsWith("tap-for-another-head", StringComparison.Ordinal) ? WatcherRig.ShaB : Sha;
        Status status = new()
        {
            Prs = [pr],
            Runs = run is null ? Status.Initial.Runs : Status.Initial.Runs.SetItem("claude/Alpha-4", run),
            Taps = tapped is { } at
                ? Status.Initial.Taps.SetItem("claude/Alpha-4", new TapStatus { Action = "review", HeadSha = tappedHead, At = at })
                : Status.Initial.Taps,
        };
        Settings settings = new() { QuietMinutes = 10, Roots = new() { Claude = new() { AutoReviewTrusted = condition != "auto-review-off" } } };

        ReviewPick? pick = Watcher.Choose(status, settings, new HashSet<string>(), now);

        Assert.Equal(!picked, PrRules.IsRequestUsed(status, pr));
        if (picked)
        {
            Assert.Equal(new ReviewPick("claude", "Alpha", 4, Sha, condition != "untrusted", "review"), pick);
        }
        else
        {
            // Judged as if it had no request: the same result as the PR without one.
            ReviewPick? plain = Watcher.Choose(status with { Prs = [pr with { Request = null }] }, settings,
                new HashSet<string>(), now);
            Assert.Equal(plain, pick);
            bool ordinary = condition == "plain" && (run is null || run.HeadSha != Sha);
            Assert.Equal(ordinary, pick is not null);
            Assert.Null(pick?.Request);
        }
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Choose_AUsedRequest_OnAPrTheOrdinaryRulesPick_HandsOnNoRequest()
    {
        // A used request always has a same-head run, which the ordinary rules skip, so a used request is never
        // picked. Without that run (another PR state) the ordinary pick carries no request at all.
        DateTimeOffset now = FakeClock.DefaultNow;
        PrStatus pr = new()
        {
            Project = "Alpha",
            Number = 4,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = now.AddMinutes(-30),
            Trusted = true,
        };
        Status status = new()
        {
            Prs = [pr],
            Runs = Status.Initial.Runs.SetItem("claude/Alpha-4",
                new RunStatus { HeadSha = WatcherRig.ShaB, StartedAt = now.AddMinutes(-5), Request = "review" }),
        };
        Settings settings = new() { QuietMinutes = 10, Roots = new() { Claude = new() { AutoReviewTrusted = true } } };

        ReviewPick? pick = Watcher.Choose(status, settings, new HashSet<string>(), now);

        Assert.Equal(new ReviewPick("claude", "Alpha", 4, Sha, true, null), pick);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_ALeftoverRequestFile_StartsOneRunPerTap()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: false, request: "review")]);
        Tap(rig, "Alpha", 1, "review");

        await rig.Poll();

        ReviewPick first = Assert.Single(rig.Runner.Calls);
        Assert.Equal(new ReviewPick("claude", "Alpha", 1, Sha, false, "review", Url: WatcherRig.Url(1)), first);
        Assert.Equal("review", rig.Status.Current.Runs["claude/Alpha-1"].Request);
        EndRun(rig, "claude/Alpha-1");
        for (int poll = 0; poll < 3; poll++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(rig.Settings.Current.PollMinutes + 1));
            await rig.Poll();

            Assert.Single(rig.Runner.Calls);
            Assert.Null(rig.Status.Current.Pick);
            PrStatus pr = Assert.Single(rig.Status.Current.Prs);
            Assert.Equal("review", pr.Request);
            Assert.True(pr.RequestUnused);
        }

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Tap(rig, "Alpha", 1, "review");
        Assert.False(Assert.Single(rig.Status.Current.Prs).RequestUnused);
        rig.Clock.Advance(TimeSpan.FromMinutes(rig.Settings.Current.PollMinutes + 1));
        await rig.Poll();

        Assert.Equal(2, rig.Runner.Calls.Count);
        Assert.Equal(first, rig.Runner.Calls[1]);
        Assert.False(Assert.Single(rig.Status.Current.Prs).RequestUnused);
        EndRun(rig, "claude/Alpha-1");
        rig.Clock.Advance(TimeSpan.FromMinutes(rig.Settings.Current.PollMinutes + 1));
        await rig.Poll();

        Assert.Equal(2, rig.Runner.Calls.Count);
        Assert.True(Assert.Single(rig.Status.Current.Prs).RequestUnused);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_ALeftoverRequestFile_StartsNoRunForANewHead_UntilTheUserTapsIt()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: false, request: "review")]);
        Tap(rig, "Alpha", 1, "review");
        await rig.Poll();
        Assert.Single(rig.Runner.Calls);
        EndRun(rig, "claude/Alpha-1");

        // The author pushes; job.py still prints the leftover file's request for the new head.
        rig.Output([WatcherRig.Pr("Alpha", 1, head: WatcherRig.ShaB, trusted: false, request: "review")]);
        for (int poll = 0; poll < 3; poll++)
        {
            rig.Clock.Advance(TimeSpan.FromMinutes(rig.Settings.Current.PollMinutes + 1));
            await rig.Poll();

            Assert.Single(rig.Runner.Calls);
            Assert.True(Assert.Single(rig.Status.Current.Prs).RequestUnused);
        }

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        Tap(rig, "Alpha", 1, "review", WatcherRig.ShaB);
        rig.Clock.Advance(TimeSpan.FromMinutes(rig.Settings.Current.PollMinutes + 1));
        await rig.Poll();

        Assert.Equal(2, rig.Runner.Calls.Count);
        Assert.Equal(new ReviewPick("claude", "Alpha", 1, WatcherRig.ShaB, false, "review", Url: WatcherRig.Url(1)),
            rig.Runner.Calls[1]);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_DropsTheTapsOfClosedPrs_ButKeepsThoseOfASkippedProject()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)],
            [new JsonObject { ["project"] = "Beta", ["reason"] = "gh pr list failed: x" }]);
        rig.Runner.Result = false;
        DateTimeOffset at = rig.Clock.GetUtcNow();
        rig.Status.Update(status => status with
        {
            Taps = status.Taps
                .SetItem("claude/Alpha-1", new TapStatus { Action = "review", HeadSha = Sha, At = at })
                .SetItem("claude/Alpha-2", new TapStatus { Action = "merge", HeadSha = Sha, At = at })
                .SetItem("claude/Beta-3", new TapStatus { Action = "cancel", HeadSha = Sha, At = at }),
        });

        await rig.Poll();

        Assert.Equal(["claude/Alpha-1", "claude/Beta-3"], rig.Status.Current.Taps.Keys);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_AnUnusedRequest_ShowsRequestUnusedFalse_AndAPrWithoutARequestToo()
    {
        using WatcherRig rig = new();
        rig.Output([
            WatcherRig.Pr("Alpha", 1, trusted: false, request: "merge"),
            WatcherRig.Pr("Alpha", 2, trusted: false),
        ]);
        rig.Runner.Result = false;

        await rig.Poll();

        Assert.Equal([false, false], rig.Status.Current.Prs.Select(pr => pr.RequestUnused));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_AfterARestart_KeepsTheUsedRule_FromTheStoredRunAndTap()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: false, request: "review")]);
        Tap(rig, "Alpha", 1, "review");
        await rig.Poll();
        Assert.Single(rig.Runner.Calls);
        EndRun(rig, "claude/Alpha-1");

        rig.Open();
        Assert.Equal("review", rig.Status.Current.Runs["claude/Alpha-1"].Request);
        Assert.Single(rig.Status.Current.Taps);
        rig.Clock.Advance(TimeSpan.FromMinutes(rig.Settings.Current.PollMinutes + 1));
        await rig.Poll();

        Assert.Single(rig.Runner.Calls);
        Assert.True(Assert.Single(rig.Status.Current.Prs).RequestUnused);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_DropsTheTapsOfProjectsThatAreNotDiscovered()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.Runner.Result = false;
        rig.Status.Update(status => status with
        {
            Taps = status.Taps
                .SetItem("claude/Alpha-1", new TapStatus { Action = "review", HeadSha = Sha, At = rig.Clock.GetUtcNow() })
                .SetItem("claude/Gone-1", new TapStatus { Action = "merge", HeadSha = Sha, At = rig.Clock.GetUtcNow() }),
        });

        await rig.Poll();

        Assert.Equal(["claude/Alpha-1"], rig.Status.Current.Taps.Keys);
    }

    /// <summary>What a successful <c>POST /api/prs/&lt;action&gt;</c> stores: the noted request, the PR's
    /// request and the tap at the clock's time.</summary>
    private static void Tap(WatcherRig rig, string project, int number, string action, string head = Sha)
    {
        rig.Watcher.NoteRequest(new PrRequest("claude", action, project, number, head, false));
        DateTimeOffset at = rig.Clock.GetUtcNow();
        rig.Status.Update(status => status with
        {
            Prs = [.. status.Prs.Select(pr => pr.Project == project && pr.Number == number && pr.HeadSha == head
                ? pr with { Request = action, RequestUnused = false }
                : pr)],
            Taps = status.Taps.SetItem(PrRules.RunKey("claude", project, number),
                new TapStatus { Action = action, HeadSha = head, At = at }),
        });
    }

    /// <summary>Ends the fake run as the real runner does: its status write sets <c>endedAt</c>.</summary>
    private static void EndRun(WatcherRig rig, string key)
    {
        DateTimeOffset at = rig.Clock.GetUtcNow();
        rig.Status.Update(status => status with
        {
            Runs = status.Runs.SetItem(key, status.Runs[key] with { EndedAt = at, ExitCode = 1, Result = RunStatus.Error }),
        });
        Assert.False(rig.Runner.IsBusy);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task PollSoon_WakesTheLoopForOnePoll()
    {
        using PrWatchFactory factory = Host(out string root, out string calls, out string claude);
        WriteSettings(factory, root, claude);
        using HttpClient client = factory.CreateTokenClient();
        await WaitForRootPoll(client, RootKinds.Claude, factory.Clock.GetUtcNow());
        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(calls).Count == 1), "the first poll");

        factory.Services.GetRequiredService<Watcher>().PollSoon();

        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(calls).Count >= 2), "the woken poll");
        Assert.Equal(2, FakeJobPy.Calls(calls).Count);
    }

    // --- AC-8: the loop --------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Loop_WhenEnabledAtStart_PollsAtOnce_ThenEveryPollMinutes_ReadFresh()
    {
        using PrWatchFactory factory = Host(out string root, out string calls, out string claude);
        WriteSettings(factory, root, claude);
        string hash = TestFactoryRoot.Hash(root);
        using HttpClient client = factory.CreateTokenClient();
        DateTimeOffset start = factory.Clock.GetUtcNow();

        await WaitForRootPoll(client, RootKinds.Claude, start);
        factory.Clock.Advance(TimeSpan.FromMinutes(5));
        await WaitForRootPoll(client, RootKinds.Claude, start.AddMinutes(5));
        using (HttpResponseMessage posted = await PostSettings(client, "{\"pollMinutes\":1}"))
        {
            Assert.Equal(HttpStatusCode.OK, posted.StatusCode);
        }

        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await WaitForRootPoll(client, RootKinds.Claude, start.AddMinutes(6));

        Assert.True(FakeJobPy.Calls(calls).Count >= 3);
        Assert.Equal(hash, TestFactoryRoot.Hash(root));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Loop_WhenTheClockPassesTheDeadlineBeforeTheTimerIsArmed_StillPollsAtOnce()
    {
        using PrWatchFactory factory = Host(out string root, out _, out string claude);
        WriteSettings(factory, root, claude);
        int moved = 0;
        factory.Clock.TimerCreating = due =>
        {
            if (due == TimeSpan.FromMinutes(5) && Interlocked.Exchange(ref moved, 1) == 0)
            {
                factory.Clock.Advance(TimeSpan.FromMinutes(5));
            }
        };
        using HttpClient client = factory.CreateTokenClient();

        await WaitForRootPoll(client, RootKinds.Claude, FakeClock.DefaultNow.AddMinutes(5));

        Assert.Equal(1, Volatile.Read(ref moved));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Loop_WhenDisabled_RunsNothing_UntilEnabledThroughThePost()
    {
        using PrWatchFactory factory = Host(out string root, out string calls, out string claude);
        string hash = TestFactoryRoot.Hash(root);
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName),
            new JsonObject { ["factoryRoot"] = root, ["claudePath"] = claude }.ToJsonString());
        using HttpClient client = factory.CreateTokenClient();
        using JsonDocument first = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
        Assert.Equal(JsonValueKind.Null, first.RootElement.GetProperty("lastPoll").ValueKind);
        Assert.False(File.Exists(calls));

        using HttpResponseMessage posted = await PostSettings(client, "{\"enabled\":true}");
        Assert.Equal(HttpStatusCode.OK, posted.StatusCode);

        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(calls).Count >= 1), "the first poll");
        await WaitForRootPoll(client, RootKinds.Claude, factory.Clock.GetUtcNow());
        Assert.Equal(hash, TestFactoryRoot.Hash(root));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Loop_StoppingTheHost_KillsTheRunningPoll()
    {
        string folder = Path.Combine(Path.GetTempPath(), "prwatch-stop-" + Guid.NewGuid().ToString("N"));
        try
        {
            int pid;
            using (PrWatchFactory factory = new(folder, ownsFolder: false))
            {
                string root = TestFactoryRoot.Create(folder);
                string calls = Path.Combine(folder, "poll-calls.jsonl");
                FakeJobPy.Write(root, calls);
                FakeJobPy.SetSleep(root, 60);
                factory.FactoryRoot = root;
                WriteSettings(factory, root, TestFactoryRoot.FakeClaude(folder));
                using HttpClient client = factory.CreateTokenClient();
                await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(calls).Count >= 1), "the poll to start");
                pid = FakeJobPy.Calls(calls)[0].GetProperty("pid").GetInt32();
                Assert.True(WatcherRig.IsRunning(pid));
            }

            await WatcherRig.WaitFor(() => Task.FromResult(!WatcherRig.IsRunning(pid)), "the poll to be killed");
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    // --- Job 433: the projects setting filters the factory's own PRs -----------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ProjectsUnset_KeepsEveryProject_FactoryIncluded_AndPicksTheFirst()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("factory", 2), WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Null(rig.Settings.Current.Roots.Claude.Projects);
        Assert.Equal(["Alpha-1", "factory-2"], status.Prs.Select(pr => PrRules.PrFolder(pr.Project, pr.Number)));
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("Alpha", 1), (pick.Project, pick.Number));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ProjectsUnset_PicksAFactoryPr_AndHandsItToTheRunner()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("factory", 2)]);

        await rig.Poll();

        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("factory", 2, Sha), (pick.Project, pick.Number, pick.HeadSha));
        Assert.Equal("factory", rig.Status.Current.Pick?.Project);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(null)]
    [InlineData("review")]
    [InlineData("merge")]
    [InlineData("cancel")]
    public async Task ProjectsWithoutFactory_StoresNoFactoryPr_PicksNone_AndSkipsNoFactoryEntry(string? request)
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"projects\":[\"Alpha\"]}}}");
        rig.Output([WatcherRig.Pr("factory", 1, trusted: false, request: request)],
            [Skip("factory", "gh is not installed"), Skip("Alpha", "no origin remote")]);
        rig.Job("1-f", "{\"project\":\"factory\",\"stage\":\"build\"}");

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Empty(status.Prs);
        Assert.Null(status.Pick);
        Assert.Empty(rig.Runner.Calls);
        Assert.Equal([("Alpha", "no_remote")], status.Skipped.Select(skip => (skip.Project, skip.Reason)));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("[\"factory\"]")]
    [InlineData("[\"Alpha\",\"factory\"]")]
    public async Task ProjectsWithFactory_KeepsAndPicksFactoryPrs_AndLeavesOutOthers(string projects)
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"projects\":" + projects + "}}}");
        rig.Output([WatcherRig.Pr("Beta", 1), WatcherRig.Pr("factory", 3)]);

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Equal(["factory-3"], status.Prs.Select(pr => PrRules.PrFolder(pr.Project, pr.Number)));
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("factory", 3), (pick.Project, pick.Number));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ProjectsWithoutFactory_KeepsItsStoredRuns()
    {
        using WatcherRig rig = new();
        SetRun(rig, "claude/factory-1", Sha);
        SetRun(rig, "claude/Alpha-1", Sha);
        rig.Change("{\"roots\":{\"claude\":{\"projects\":[\"Alpha\"]}}}");
        rig.Output([]);

        await rig.Poll();

        Assert.Equal(["claude/Alpha-1", "claude/factory-1"], rig.Status.Current.Runs.Keys.Order(StringComparer.Ordinal));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void AllowedProjects_HasNoFactorySpecialCase()
    {
        string[] discovered = ["Alpha", "Beta", "factory"];

        Assert.Equal(discovered, Watcher.AllowedProjects(discovered, null).Order(StringComparer.Ordinal));
        Assert.Equal(["Alpha"], Watcher.AllowedProjects(discovered, ["Alpha", "Gamma"]));
        Assert.Equal(["factory"], Watcher.AllowedProjects(discovered, ["factory"]));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("spec")]
    [InlineData("build")]
    [InlineData("review")]
    [InlineData("approve")]
    public async Task ProjectsUnset_FactoryPrWaitsWhileAFactoryJobIsActive(string stage)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("factory", 2)]);
        rig.Job("1-f", "{\"project\":\"factory\",\"stage\":\"" + stage + "\"}");

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.Null(rig.Settings.Current.Roots.Claude.Projects);
        Assert.Equal(["factory-2"], status.Prs.Select(pr => PrRules.PrFolder(pr.Project, pr.Number)));
        Assert.Null(status.Pick);
        Assert.Empty(rig.Runner.Calls);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("done")]
    [InlineData("blocked")]
    public async Task ProjectsUnset_FactoryPrIsPickedWhenTheFactoryJobIsNotActive(string stage)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("factory", 2)]);
        rig.Job("1-f", "{\"project\":\"factory\",\"stage\":\"" + stage + "\"}");

        await rig.Poll();

        Assert.Null(rig.Settings.Current.Roots.Claude.Projects);
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("factory", 2, Sha), (pick.Project, pick.Number, pick.HeadSha));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ProjectsUnset_FactoryJobInBuildDoesNotHoldBackAnotherProject()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("factory", 2)]);
        rig.Job("1-f", "{\"project\":\"factory\",\"stage\":\"build\"}");

        await rig.Poll();

        Assert.Equal(["Alpha-1", "factory-2"],
            rig.Status.Current.Prs.Select(pr => PrRules.PrFolder(pr.Project, pr.Number)));
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("Alpha", 1), (pick.Project, pick.Number));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task ProjectsChangedBackToNull_WatchesAndPicksTheFactoryPrAgain()
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"projects\":[\"Alpha\"]}}}");
        rig.Change("{\"roots\":{\"claude\":{\"projects\":null}}}");
        rig.Output([WatcherRig.Pr("factory", 2)]);

        await rig.Poll();

        Assert.Null(rig.Settings.Current.Roots.Claude.Projects);
        Assert.Equal(["factory-2"], rig.Status.Current.Prs.Select(pr => PrRules.PrFolder(pr.Project, pr.Number)));
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("factory", 2), (pick.Project, pick.Number));
    }

    // --- AC-9: loading status.json ---------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Load_KeepsOnlyValidRunKeys_AndAPollDropsUnknownProjects()
    {
        using WatcherRig rig = new(open: false);
        string run = "{\"headSha\":\"" + Sha + "\",\"startedAt\":null,\"endedAt\":null,\"exitCode\":0,\"result\":null}";
        string[] keys = ["Alpha-1", "factory-2", "Gamma-3", "a/b-1", "..-1", "Alpha", "Alpha-0", "Alpha-x", "-1"];
        File.WriteAllText(Path.Combine(rig.DataFolder, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"runs\":{"
            + string.Join(",", keys.Select(key => JsonSerializer.Serialize(key) + ":" + run)) + "}}");
        rig.Open();
        rig.Change("{\"quietMinutes\":0}");

        Assert.Equal(["claude/Alpha-1", "claude/Gamma-3", "claude/factory-2"], rig.Status.Current.Runs.Keys);
        Assert.Equal(FakeClock.DefaultNow.AddHours(-1), rig.Status.Current.LastPoll);

        await rig.Poll();

        Assert.Equal(["claude/Alpha-1", "claude/factory-2"], rig.Status.Current.Runs.Keys);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("prs", "[{\"project\":\"Alpha\"}]")]
    [InlineData("prs", "{}")]
    [InlineData("skipped", "[{\"project\":\"Alpha\",\"reason\":\"gh is not installed\"}]")]
    [InlineData("skipped", "[{\"project\":\"Alpha\",\"reason\":\"no_remote\",\"extra\":1}]")]
    [InlineData("pick", "{\"project\":\"Alpha\",\"number\":1,\"headSha\":\"abc\",\"at\":\"2026-11-26T09:00:00.000Z\"}")]
    [InlineData("pick", "7")]
    public void Load_TurnsInvalidPrsSkippedOrPickIntoTheEmptyValue_AndLoadsTheRest(string field, string value)
    {
        using WatcherRig rig = new(open: false);
        File.WriteAllText(Path.Combine(rig.DataFolder, "status.json"),
            "{\"lastPoll\":\"2026-11-26T09:00:00.000Z\",\"runs\":{\"Alpha-1\":{}},\"" + field + "\":" + value + "}");

        rig.Open();

        Status status = rig.Status.Current;
        Assert.Empty(status.Prs);
        Assert.Empty(status.Skipped);
        Assert.Null(status.Pick);
        Assert.Equal(FakeClock.DefaultNow.AddHours(-1), status.LastPoll);
        Assert.Equal(["claude/Alpha-1"], status.Runs.Keys);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Load_KeepsValidPrsSkippedAndPick()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, WatcherRig.ShaC, current: false))],
            [Skip("Beta", "no origin remote")]);
        await rig.Poll();
        Status before = rig.Status.Current;

        rig.Open();

        Status after = rig.Status.Current;
        Assert.Equal(before.Prs, after.Prs);
        Assert.Equal(before.Skipped, after.Skipped);
        Assert.Equal(before.Pick, after.Pick);
        Assert.NotNull(after.Pick);
    }

    // --- token brake (item 5, AC-6) -------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Brake_RunsPerHourHolds_NoPickAndNoStart_UntilTheFirstPollAtUntil()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        DateTimeOffset oldest = rig.Clock.GetUtcNow().AddMinutes(-50);
        rig.Ledger.Start(oldest);
        rig.Ledger.Start(rig.Clock.GetUtcNow().AddMinutes(-20));
        rig.Ledger.Start(rig.Clock.GetUtcNow().AddMinutes(-5));

        await rig.Poll();

        using (JsonDocument file = JsonDocument.Parse(File.ReadAllBytes(rig.Status.Path)))
        {
            JsonElement brake = file.RootElement.GetProperty("brake");
            Assert.True(brake.GetProperty("holding").GetBoolean());
            Assert.Equal("runs_per_hour", brake.GetProperty("reason").GetString());
            Assert.Equal("2026-11-26T10:10:00.000Z", brake.GetProperty("until").GetString());
            Assert.Equal(JsonValueKind.Null, file.RootElement.GetProperty("pick").ValueKind);
        }

        Assert.Empty(rig.Runner.Calls);

        rig.Clock.Advance(oldest.AddHours(1) - rig.Clock.GetUtcNow() - TimeSpan.FromTicks(1));
        await rig.Poll();
        Assert.Empty(rig.Runner.Calls);
        Assert.True(rig.Status.Current.Brake.Holding);

        rig.Clock.Advance(TimeSpan.FromTicks(1));
        await rig.Poll();

        Assert.Equal(new BrakeStatus(), rig.Status.Current.Brake);
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("Alpha", 1), (call.Project, call.Number));
        Assert.NotNull(rig.Status.Current.Pick);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Brake_IsWrittenOnEveryPoll_AndLiftsWhenTheStoredOneNoLongerHolds()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.Status.Update(status => status with
        {
            Brake = new BrakeStatus
            {
                Holding = true,
                Reason = TokenBrake.RateLimited,
                Until = rig.Clock.GetUtcNow().AddHours(1),
            },
        });

        await rig.Poll();

        Assert.Equal(new BrakeStatus(), rig.Status.Current.Brake);
        Assert.Single(rig.Runner.Calls);
    }

    // --- job 426: stage, tests and mergeable ---------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("\"review\"", "review")]
    [InlineData("\"merged\"", "merged")]
    [InlineData("\"closed\"", "closed")]
    [InlineData("\"open\"", null)]
    [InlineData("\"REVIEW\"", null)]
    [InlineData("5", null)]
    [InlineData("null", null)]
    public async Task Poll_KeepsAKnownStage_ElseNull(string stage, string? expected)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        pr["stage"] = JsonNode.Parse(stage);
        rig.Output([pr]);

        await rig.Poll();

        Assert.Equal(rig.Clock.GetUtcNow(), rig.Status.Current.LastPoll);
        Assert.Equal(expected, Assert.Single(rig.Status.Current.Prs).Stage);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("\"pass\"", "pass", "true", true)]
    [InlineData("\"fail\"", "fail", "false", false)]
    [InlineData("\"none\"", "none", "null", null)]
    [InlineData("\"skipped\"", null, "\"yes\"", null)]
    [InlineData("1", null, "1", null)]
    [InlineData("null", null, "null", null)]
    public async Task Poll_KeepsKnownTestsAndABoolMergeable_ElseNull(string tests, string? expectedTests,
        string mergeable, bool? expectedMergeable)
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(2, Sha, current: true, clean: true);
        round["tests"] = JsonNode.Parse(tests);
        round["mergeable"] = JsonNode.Parse(mergeable);
        rig.Output([WatcherRig.Pr("Alpha", 1, round: round)]);

        await rig.Poll();

        Assert.Equal(rig.Clock.GetUtcNow(), rig.Status.Current.LastPoll);
        RoundStatus stored = Assert.Single(rig.Status.Current.Prs).Round!;
        Assert.Equal(expectedTests, stored.Tests);
        Assert.Equal(expectedMergeable, stored.Mergeable);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_RoundWithoutTestsOrMergeableKeys_StoresNull()
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(1, Sha, current: false);
        round.Remove("tests");
        round.Remove("mergeable");
        JsonObject pr = WatcherRig.Pr("Alpha", 1, round: round);
        pr.Remove("stage");
        rig.Output([pr]);

        await rig.Poll();

        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        Assert.Null(stored.Stage);
        Assert.Null(stored.Round!.Tests);
        Assert.Null(stored.Round.Mergeable);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_StoredStageTestsAndMergeable_SurviveARestart()
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(3, Sha, current: true, clean: true));
        pr["stage"] = "review";
        rig.Output([pr]);
        await rig.Poll();

        rig.Open();

        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        Assert.Equal("review", stored.Stage);
        Assert.Equal("pass", stored.Round!.Tests);
        Assert.True(stored.Round.Mergeable);
    }

    // --- job 552: job, release, rework and reuse ------------------------------------------------

    private const string UuidJob = "552-pr-job-labels.331ca0a7492d496a9c7ae9616c6a52e9";

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("\"123-demo-job\"", "123-demo-job")]
    [InlineData("\"" + UuidJob + "\"", UuidJob)]
    [InlineData("\"100-a-b-c-d-e\"", "100-a-b-c-d-e")]
    [InlineData("null", null)]
    [InlineData("<missing>", null)]
    [InlineData("123", null)]
    [InlineData("true", null)]
    [InlineData("{\"id\":\"123-demo\"}", null)]
    [InlineData("\"\"", null)]
    [InlineData("\"..\"", null)]
    [InlineData("\"*\"", null)]
    [InlineData("\"123-demo/x\"", null)]
    [InlineData("\"../123-demo\"", null)]
    [InlineData("\"123-Demo\"", null)]
    [InlineData("\"12-demo\"", null)]
    [InlineData("\"123-a-b-c-d-e-f\"", null)]
    [InlineData("\"123-demo.331ca0a7492d496a9c7ae9616c6a52e\"", null)]
    [InlineData("\"123-demo.331ca0a7492d396a9c7ae9616c6a52e9\"", null)]
    [InlineData("\"123-demo.331ca0a7492d496a9c7ae9616c6a52e9x\"", null)]
    [InlineData("\"123-demo\\n\"", null)]
    [InlineData("\" 123-demo\"", null)]
    public async Task Poll_KeepsOnlyAValidJob_AndAlwaysListsThePr(string json, string? expected)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, Sha, current: true));
        if (json != "<missing>")
        {
            pr["job"] = JsonNode.Parse(json);
        }

        rig.Output([pr]);
        await rig.Poll();

        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        Assert.Equal(expected, stored.Job);
        Assert.Equal("PR 1", stored.Title);
        Assert.Equal("someone", stored.Author);
        Assert.Equal(Sha, stored.HeadSha);
        Assert.Equal("https://github.com/owner/repo/pull/1", stored.Url);
        Assert.NotNull(stored.Round);
        Assert.Equal(PrRules.IsJobId(expected), expected is not null);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{\"reused\":true}", true, new string[0])]
    [InlineData("{\"reused\":true,\"reasons\":[\"x\"]}", true, new string[0])]
    [InlineData("{\"reused\":false,\"reasons\":[]}", false, new string[0])]
    [InlineData("{\"reused\":false,\"reasons\":[\"base moved\",\"tests changed\"]}", false,
        new[] { "base moved", "tests changed" })]
    [InlineData("{\"reused\":false,\"reasons\":[\"a\",1,null,\"b\",{},\"c\",\"d\",\"e\",\"f\",\"g\"]}", false,
        new[] { "a", "b", "c", "d", "e" })]
    [InlineData("{\"reused\":false,\"reasons\":[\"t\\u00e4b\\tline\\nnext\"]}", false, new[] { "t b line next" })]
    [InlineData("{\"reused\":false,\"reasons\":[\"   \",\"kept\"]}", false, new[] { "kept" })]
    public async Task Poll_KeepsAValidReuse(string json, bool reused, string[] reasons)
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(1, Sha, current: true);
        round["reuse"] = JsonNode.Parse(json);
        rig.Output([WatcherRig.Pr("Alpha", 1, round: round)]);

        await rig.Poll();

        ReuseStatus? reuse = Assert.Single(rig.Status.Current.Prs).Round?.Reuse;
        Assert.NotNull(reuse);
        Assert.Equal(reused, reuse.Reused);
        Assert.Equal(reasons, reuse.Reasons);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_SanitizesAndCapsEachReuseReason()
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(1, Sha, current: true);
        string secret = "token=" + new string('s', 40);
        round["reuse"] = new JsonObject
        {
            ["reused"] = false,
            ["reasons"] = new JsonArray(new string('x', 1000), secret),
        };
        rig.Output([WatcherRig.Pr("Alpha", 1, round: round)]);

        await rig.Poll();

        ReuseStatus reuse = Assert.Single(rig.Status.Current.Prs).Round!.Reuse!;
        Assert.Equal(2, reuse.Reasons.Count);
        Assert.Equal(RunReason.MaxLength, reuse.Reasons[0].Length);
        Assert.Equal(RunReason.Sanitize(secret), reuse.Reasons[1]);
        Assert.DoesNotContain(new string('s', 40), reuse.Reasons[1], StringComparison.Ordinal);
    }

    // --- job 572: a polled round's nits and nitsOnly ----------------------------------------------------

    // clean, nits (JSON or <missing>), nitsOnly (JSON or <missing>) → stored NitsOnly, stored Nits
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, "1", "true", true, 1)]
    [InlineData(false, "4", "true", true, 4)]
    [InlineData(false, "20", "true", true, 20)]
    [InlineData(false, "0", "true", false, 0)]
    [InlineData(false, "21", "true", false, null)]
    [InlineData(false, "-1", "true", false, null)]
    [InlineData(false, "1.5", "true", false, null)]
    [InlineData(false, "\"2\"", "true", false, null)]
    [InlineData(false, "null", "true", false, null)]
    [InlineData(false, "<missing>", "true", false, null)]
    [InlineData(false, "2", "<missing>", false, 2)]
    [InlineData(false, "2", "\"true\"", false, 2)]
    [InlineData(false, "2", "1", false, 2)]
    [InlineData(false, "2", "false", false, 2)]
    [InlineData(false, "2", "null", false, 2)]
    [InlineData(true, "2", "true", false, 2)]
    [InlineData(true, "0", "true", false, 0)]
    [InlineData(false, "<missing>", "<missing>", false, null)]
    public async Task Poll_ReadsNitsAndNitsOnly_AndKeepsThePr(bool clean, string nits, string nitsOnly, bool expectedOnly,
        int? expectedNits)
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(2, Sha, current: true, clean: clean, commented: true);
        if (nits != "<missing>")
        {
            round["nits"] = JsonNode.Parse(nits);
        }

        if (nitsOnly != "<missing>")
        {
            round["nitsOnly"] = JsonNode.Parse(nitsOnly);
        }

        rig.Output([WatcherRig.Pr("Alpha", 1, round: round)]);

        await rig.Poll();

        RoundStatus? stored = Assert.Single(rig.Status.Current.Prs).Round;
        Assert.NotNull(stored);
        Assert.Equal(2, stored.K);
        Assert.Equal(clean, stored.Clean);
        Assert.Equal(expectedOnly, stored.NitsOnly);
        Assert.Equal(expectedNits, stored.Nits);
        Assert.Equal(expectedOnly, PrRules.IsNitsOnly(stored));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_RoundBuilderNits_AreReadAsNitOnly()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1,
            round: WatcherRig.Round(1, Sha, current: true, commented: true, nits: 3, nitsOnly: true))]);

        await rig.Poll();

        RoundStatus stored = Assert.Single(rig.Status.Current.Prs).Round!;
        Assert.True(stored.NitsOnly);
        Assert.Equal(3, stored.Nits);
    }

    // --- job 576: a polled round's lowNitsOnly --------------------------------------------------------

    // clean, nits, nitsOnly, lowNitsOnly (JSON or <missing>) → stored LowNitsOnly
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(false, "2", "true", "true", true)]
    [InlineData(false, "1", "true", "true", true)]
    [InlineData(false, "20", "true", "true", true)]
    [InlineData(false, "2", "true", "<missing>", false)]
    [InlineData(false, "2", "true", "\"true\"", false)]
    [InlineData(false, "2", "true", "1", false)]
    [InlineData(false, "2", "true", "false", false)]
    [InlineData(false, "2", "true", "null", false)]
    [InlineData(false, "2", "true", "[true]", false)]
    [InlineData(true, "2", "true", "true", false)]
    [InlineData(true, "0", "false", "true", false)]
    [InlineData(false, "0", "true", "true", false)]
    [InlineData(false, "21", "true", "true", false)]
    [InlineData(false, "2", "false", "true", false)]
    [InlineData(false, "2", "<missing>", "true", false)]
    public async Task Poll_ReadsLowNitsOnly_OnlyOnANitOnlyRound(bool clean, string nits, string nitsOnly,
        string lowNitsOnly, bool expected)
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(2, Sha, current: true, clean: clean, commented: true);
        round["nits"] = JsonNode.Parse(nits);
        if (nitsOnly != "<missing>")
        {
            round["nitsOnly"] = JsonNode.Parse(nitsOnly);
        }

        if (lowNitsOnly != "<missing>")
        {
            round["lowNitsOnly"] = JsonNode.Parse(lowNitsOnly);
        }

        rig.Output([WatcherRig.Pr("Alpha", 1, round: round)]);

        await rig.Poll();

        RoundStatus stored = Assert.Single(rig.Status.Current.Prs).Round!;
        Assert.Equal(expected, stored.LowNitsOnly);
        Assert.Equal(expected, PrRules.IsLowNitsOnly(stored));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_CurrentLowNitRound_OfATrustedPr_WithAutoMergeOn_StartsNoRun()
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":true,\"autoMergeTrusted\":true}}}");
        rig.Output([WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, Sha, current: true, commented: true, nits: 2,
            nitsOnly: true, lowNitsOnly: true))]);

        await rig.Poll();

        Assert.Equal(rig.Clock.GetUtcNow(), rig.Status.Current.LastPoll);
        PrStatus pr = Assert.Single(rig.Status.Current.Prs);
        Assert.True(PrRules.IsLowNitsOnly(pr.Round));
        Assert.True(PrRules.MergesAlone(pr, rig.Settings.Current));
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Brake_RunsPerHour_StillHoldsADueTrustedPr_WithLowNitAutoMergeOn()
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":true,\"autoMergeTrusted\":true}}}");
        rig.Output([WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, WatcherRig.ShaB, current: false,
            commented: true, nits: 2, nitsOnly: true, lowNitsOnly: true))]);
        rig.Ledger.Start(rig.Clock.GetUtcNow().AddMinutes(-50));
        rig.Ledger.Start(rig.Clock.GetUtcNow().AddMinutes(-20));
        rig.Ledger.Start(rig.Clock.GetUtcNow().AddMinutes(-5));

        await rig.Poll();

        Assert.True(rig.Status.Current.Brake.Holding);
        Assert.Equal("runs_per_hour", rig.Status.Current.Brake.Reason);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("null")]
    [InlineData("<missing>")]
    [InlineData("true")]
    [InlineData("\"reused\"")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"reused\":\"true\"}")]
    [InlineData("{\"reused\":1}")]
    [InlineData("{\"reused\":null}")]
    [InlineData("{\"reused\":false}")]
    [InlineData("{\"reused\":false,\"reasons\":\"base moved\"}")]
    [InlineData("{\"reused\":false,\"reasons\":{\"a\":\"b\"}}")]
    [InlineData("{\"reused\":false,\"reasons\":null}")]
    public async Task Poll_InvalidReuse_IsNull_AndTheRoundIsKept(string json)
    {
        using WatcherRig rig = new();
        JsonObject round = WatcherRig.Round(3, Sha, current: true, clean: true, commented: true);
        if (json != "<missing>")
        {
            round["reuse"] = JsonNode.Parse(json);
        }

        rig.Output([WatcherRig.Pr("Alpha", 1, round: round)]);

        await rig.Poll();

        RoundStatus? stored = Assert.Single(rig.Status.Current.Prs).Round;
        Assert.NotNull(stored);
        Assert.Equal(3, stored.K);
        Assert.True(stored.Clean);
        Assert.True(stored.Commented);
        Assert.Null(stored.Reuse);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("{\"job\":\"123-demo-job\",\"command\":\"/factory rework 123-demo-job --from-pr\"}", true)]
    [InlineData("{\"job\":\"" + UuidJob + "\",\"command\":\"/factory rework " + UuidJob + " --from-pr\"}", true)]
    [InlineData("null", false)]
    [InlineData("<missing>", false)]
    [InlineData("\"/factory rework 123-demo-job --from-pr\"", false)]
    [InlineData("[]", false)]
    [InlineData("{\"job\":\"123-demo-job\"}", false)]
    [InlineData("{\"command\":\"/factory rework 123-demo-job --from-pr\"}", false)]
    [InlineData("{\"job\":\"123-demo-job\",\"command\":\"/factory rework 123-demo-job --from-pr \"}", false)]
    [InlineData("{\"job\":\"123-demo-job\",\"command\":\"/factory rework 124-demo-job --from-pr\"}", false)]
    [InlineData("{\"job\":\"123-demo-job\",\"command\":\"/factory rework 123-demo-job --from-pr; rm -rf ~\"}", false)]
    [InlineData("{\"job\":\"123-demo-job\",\"command\":\"/factory pr 123-demo-job\"}", false)]
    [InlineData("{\"job\":\"../x\",\"command\":\"/factory rework ../x --from-pr\"}", false)]
    [InlineData("{\"job\":5,\"command\":\"/factory rework 5 --from-pr\"}", false)]
    [InlineData("{\"job\":\"123-demo-job\",\"command\":null}", false)]
    public async Task Poll_KeepsOnlyARebuiltRework(string json, bool kept)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, Sha, current: true));
        if (json != "<missing>")
        {
            pr["rework"] = JsonNode.Parse(json);
        }

        rig.Output([pr]);
        await rig.Poll();

        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        if (kept)
        {
            Assert.NotNull(stored.Rework);
            Assert.Equal(PrRules.ReworkCommand(stored.Rework.Job), stored.Rework.Command);
        }
        else
        {
            Assert.Null(stored.Rework);
        }

        Assert.Equal("PR 1", stored.Title);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("null", false)]
    [InlineData("<missing>", false)]
    [InlineData("\"true\"", false)]
    [InlineData("1", false)]
    [InlineData("{}", false)]
    public async Task Poll_KeepsOnlyReleaseTrue(string json, bool expected)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        if (json != "<missing>")
        {
            pr["release"] = JsonNode.Parse(json);
        }

        rig.Output([pr]);
        await rig.Poll();

        Assert.Equal(expected, Assert.Single(rig.Status.Current.Prs).Release);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_ReadsJobPy555sExactShapes()
    {
        using WatcherRig rig = new();
        // As pr_poll_project prints a PR at factory develop after job 555: every key, in its order.
        const string Output = """
            {"prs": [
             {"project": "Alpha", "number": 7, "title": "552: labels", "author": "dev", "url": "https://github.com/o/r/pull/7",
              "base": "develop", "release": false, "headSha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "trusted": true,
              "job": "552-pr-job-labels.331ca0a7492d496a9c7ae9616c6a52e9", "stage": "review", "request": null,
              "round": {"k": 2, "headSha": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "current": true, "tests": "pass",
                        "mergeable": true, "commented": true, "clean": false, "problems": ["findings"],
                        "reuse": {"reused": false, "reasons": ["the base moved", "a file outside the job changed"]}},
              "rework": {"job": "552-pr-job-labels.331ca0a7492d496a9c7ae9616c6a52e9",
                         "command": "/factory rework 552-pr-job-labels.331ca0a7492d496a9c7ae9616c6a52e9 --from-pr"}},
             {"project": "Alpha", "number": 8, "title": "release v1.2.0", "author": "dev", "url": "https://github.com/o/r/pull/8",
              "base": "main", "release": true, "headSha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "trusted": true,
              "job": null, "stage": null, "request": null,
              "round": {"k": 1, "headSha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "current": true, "tests": "none",
                        "mergeable": true, "commented": true, "clean": true, "problems": [], "reuse": {"reused": true}},
              "rework": null},
             {"project": "Alpha", "number": 9, "title": "outside", "author": "x", "url": "https://github.com/o/r/pull/9",
              "base": "develop", "release": false, "headSha": "cccccccccccccccccccccccccccccccccccccccc", "trusted": false,
              "job": null, "stage": null, "request": null, "round": null, "rework": null}
            ],
             "skipped": []}
            """;
        FakeJobPy.SetOutput(rig.Root, Output);

        await rig.Poll();

        Assert.Null(rig.Status.Current.LastError);
        IReadOnlyList<PrStatus> prs = rig.Status.Current.Prs;
        Assert.Equal(3, prs.Count);
        Assert.Equal(UuidJob, prs[0].Job);
        Assert.False(prs[0].Release);
        Assert.Equal(new ReworkStatus { Job = UuidJob, Command = "/factory rework " + UuidJob + " --from-pr" },
            prs[0].Rework);
        Assert.False(prs[0].Round!.Reuse!.Reused);
        Assert.Equal(["the base moved", "a file outside the job changed"], prs[0].Round!.Reuse!.Reasons);
        Assert.Null(prs[1].Job);
        Assert.True(prs[1].Release);
        Assert.Null(prs[1].Rework);
        Assert.True(prs[1].Round!.Reuse!.Reused);
        Assert.Empty(prs[1].Round!.Reuse!.Reasons);
        Assert.Null(prs[2].Job);
        Assert.Null(prs[2].Round);
        Assert.Null(prs[2].Rework);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Pick_CarriesTheValidPolledJob_ToTheRunner()
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        pr["job"] = "123-demo-job";
        rig.Output([pr]);

        await rig.Poll();

        Assert.Equal("123-demo-job", Assert.Single(rig.Runner.Calls).Job);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Pick_WithAnInvalidJob_CarriesNoJob()
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        pr["job"] = "../123-demo-job";
        rig.Output([pr]);

        await rig.Poll();

        Assert.Null(Assert.Single(rig.Runner.Calls).Job);
    }

    /// <summary>The same polls with and without <c>job</c>, <c>release</c>, <c>rework</c> and <c>reuse</c> make the
    /// same picks and runs (only the pick's <c>Job</c> and <c>Release</c> differ).</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task NewFields_ChangeNoPickOrRun()
    {
        IReadOnlyList<ReviewPick> plain = await PicksOverPolls(withFields: false);
        IReadOnlyList<ReviewPick> labelled = await PicksOverPolls(withFields: true);

        Assert.NotEmpty(plain);
        Assert.Equal(plain, labelled.Select(pick => pick with { Job = null, Release = false }));
        Assert.All(labelled, pick => Assert.True(pick.Release));
        Assert.All(labelled.Where(pick => pick.Project == "Alpha" && pick.Number == 1),
            pick => Assert.Equal("123-demo-job", pick.Job));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void Choose_IsTheSameWithAndWithoutTheNewFields()
    {
        DateTimeOffset now = FakeClock.DefaultNow;
        Settings settings = new() { Enabled = true, QuietMinutes = 0, Roots = new() { Claude = new() { AutoReviewTrusted = true } } };
        RoundStatus round = new() { K = 1, HeadSha = Sha, Current = true, Clean = true, Commented = true };
        PrStatus[] prs =
        [
            Stored("Alpha", 1, trusted: true, round: null),
            Stored("Alpha", 2, trusted: false, round: null),
            Stored("Alpha", 3, trusted: true, round: round),
            Stored("Alpha", 4, trusted: false, round: round) with { Request = "review" },
            Stored("Alpha", 5, trusted: true, round: round) with { Request = "merge" },
        ];
        foreach (PrStatus pr in prs)
        {
            Status bare = Status.Initial with { Prs = [pr] };
            PrStatus labelled = pr with
            {
                Job = "123-demo-job",
                Release = true,
                Rework = new ReworkStatus { Job = "123-demo-job", Command = "/factory rework 123-demo-job --from-pr" },
                Round = pr.Round is null
                    ? null
                    : pr.Round with { Reuse = new ReuseStatus { Reused = false, Reasons = ["x"] } },
            };
            Status rich = Status.Initial with { Prs = [labelled] };

            ReviewPick? a = Watcher.Choose(bare, settings, new HashSet<string>(), now);
            ReviewPick? b = Watcher.Choose(rich, settings, new HashSet<string>(), now);

            Assert.Equal(a, b is null ? null : b with { Job = null, Release = false });
            Assert.Equal(a is null, b is null);
            if (b is not null)
            {
                Assert.Equal("123-demo-job", b.Job);
                Assert.True(b.Release);
            }
        }
    }

    // --- job 560: a release PR is reviewed and merges only on a tap -------------------------------

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("Alpha", "main", null, false, true)]
    [InlineData("Alpha", "main", "false", false, true)]
    [InlineData("Alpha", "main", "true", false, true)]
    [InlineData("Alpha", "develop", "true", false, true)]
    [InlineData("Alpha", "develop", "false", false, false)]
    [InlineData("Alpha", "develop", null, false, false)]
    [InlineData("Alpha", "feature", null, true, false)]
    [InlineData("Alpha", "feature", "true", true, true)]
    [InlineData("factory", "main", null, false, true)]
    [InlineData("factory", "develop", null, false, false)]
    [InlineData("factory", "feature", null, true, false)]
    public async Task Poll_ReleaseIsBaseMainOrPolledRelease_AndOnlyRefusedBasesAreRefused(string project, string branch,
        string? release, bool refused, bool expected)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr(project, 1);
        pr["base"] = branch;
        if (release is not null)
        {
            pr["release"] = JsonNode.Parse(release);
        }

        rig.Output([pr]);
        await rig.Poll();

        Assert.NotNull(rig.Status.Current.LastPoll);
        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        Assert.Equal(refused, stored.BaseRefused);
        Assert.Equal(expected, stored.Release);
        if (refused)
        {
            Assert.Empty(rig.Runner.Calls);
        }
        else
        {
            Assert.Equal(expected, Assert.Single(rig.Runner.Calls).Release);
        }
    }

    /// <summary>Job 600: a trusted <c>factory</c> PR into <c>develop</c> without a <c>release</c> field is no
    /// release and no refused base, and starts exactly one review run with the factory's review command.</summary>
    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_FactoryPrIntoDevelop_IsReviewed()
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("factory", 7);
        pr["base"] = "develop";
        rig.Output([pr]);

        await rig.Poll();

        PrStatus stored = Assert.Single(rig.Status.Current.Prs);
        Assert.False(stored.BaseRefused);
        Assert.False(stored.Release);
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.Equal("claude", pick.Root);
        Assert.Equal("factory", pick.Project);
        Assert.Equal(7, pick.Number);
        Assert.False(pick.Release);
        Assert.Single(rig.Check.Calls);
        Assert.Equal("/factory pr --headless --project factory 7", ClaudeArgs.Prompt(pick.Project, pick.Number));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_TrustedReleasePr_IsStartedUnderTheQuietRoundAndAutoReviewRules()
    {
        using WatcherRig rig = new();
        rig.Change("{\"quietMinutes\":10}");
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        pr["base"] = "main";
        rig.Output([pr]);

        // Quiet time: nothing starts while the head is fresh.
        await rig.Poll();
        Assert.Empty(rig.Runner.Calls);

        rig.Clock.Advance(TimeSpan.FromMinutes(11));
        await rig.Poll();
        ReviewPick pick = Assert.Single(rig.Runner.Calls);
        Assert.True(pick.Release);
        Assert.Null(pick.Request);

        // A finished current round starts nothing more on its own.
        JsonObject done = WatcherRig.Pr("Alpha", 1,
            round: WatcherRig.Round(1, Sha, current: true, clean: true, commented: true));
        done["base"] = "main";
        rig.Output([done]);
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Poll();
        Assert.Single(rig.Runner.Calls);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Poll_TrustedReleasePr_WithAutoReviewOff_StartsNothing()
    {
        using WatcherRig rig = new();
        rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":false}}}");
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        pr["base"] = "main";
        rig.Output([pr]);

        await rig.Poll();

        Assert.True(Assert.Single(rig.Status.Current.Prs).Release);
        Assert.Empty(rig.Runner.Calls);
    }

    private static PrStatus Stored(string project, int number, bool trusted, RoundStatus? round)
    {
        return new PrStatus
        {
            Project = project,
            Number = number,
            Title = "t",
            Author = "a",
            HeadSha = Sha,
            HeadSeenAt = FakeClock.DefaultNow - TimeSpan.FromHours(1),
            Trusted = trusted,
            Round = round,
        };
    }

    /// <summary>The picks of three polls: a new PR, then a finished round, then a review request.</summary>
    private static async Task<IReadOnlyList<ReviewPick>> PicksOverPolls(bool withFields)
    {
        using WatcherRig rig = new();
        JsonObject Label(JsonObject pr)
        {
            if (withFields)
            {
                pr["job"] = "123-demo-job";
                pr["release"] = true;
                pr["rework"] = new JsonObject
                {
                    ["job"] = "123-demo-job",
                    ["command"] = "/factory rework 123-demo-job --from-pr",
                };
                if (pr["round"] is JsonObject round)
                {
                    round["reuse"] = new JsonObject { ["reused"] = true };
                }
            }

            return pr;
        }

        rig.Output([Label(WatcherRig.Pr("Alpha", 1)), Label(WatcherRig.Pr("Alpha", 2, trusted: false))]);
        await rig.Poll();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        rig.Output([
            Label(WatcherRig.Pr("Alpha", 1, round: WatcherRig.Round(1, Sha, current: true, clean: true, commented: true))),
            Label(WatcherRig.Pr("Alpha", 2, trusted: false, request: "review")),
        ]);
        await rig.Poll();
        rig.Clock.Advance(TimeSpan.FromMinutes(5));
        await rig.Poll();
        return [.. rig.Runner.Calls];
    }

    // --- helpers ---------------------------------------------------------------------------------

    private static JsonObject Set(JsonObject item, string name, JsonNode? value)
    {
        item[name] = value;
        return item;
    }

    private static JsonObject Without(JsonObject item, string name)
    {
        item.Remove(name);
        return item;
    }

    private static JsonObject Skip(string project, string reason)
    {
        return new JsonObject { ["project"] = project, ["reason"] = reason };
    }

    private static void SetRun(WatcherRig rig, string key, string head)
    {
        rig.Status.Update(status => status with
        {
            Runs = status.Runs.SetItem(key, new RunStatus { HeadSha = head, ExitCode = 0 }),
        });
    }

    /// <summary>A host on a fresh temp folder with a factory root, the fake <c>job.py</c> and a fake
    /// <c>claude</c>.</summary>
    private static PrWatchFactory Host(out string root, out string calls, out string claude)
    {
        PrWatchFactory factory = new();
        root = TestFactoryRoot.Create(factory.TempFolder);
        calls = Path.Combine(factory.TempFolder, "poll-calls.jsonl");
        FakeJobPy.Write(root, calls);
        FakeJobPy.SetOutput(root, "{\"prs\":[" + WatcherRig.Pr("Alpha", 1).ToJsonString() + "],\"skipped\":[]}");
        claude = TestFactoryRoot.FakeClaude(factory.TempFolder);
        factory.FactoryRoot = root;
        factory.TestServices = services => services.AddSingleton<IReviewRunner>(new FakeReviewRunner());
        return factory;
    }

    private static void WriteSettings(PrWatchFactory factory, string root, string claude)
    {
        JsonObject settings = new()
        {
            ["enabled"] = true,
            ["factoryRoot"] = root,
            ["claudePath"] = claude,
            ["pollMinutes"] = 5,
        };
        File.WriteAllText(Path.Combine(factory.CreateDataFolder(), SettingsStore.FileName), settings.ToJsonString());
    }

    private static Task<HttpResponseMessage> PostSettings(HttpClient client, string json)
    {
        return client.PostAsync("/api/settings", new StringContent(json, Encoding.UTF8, "application/json"));
    }

    /// <summary>Waits until <c>/api/status</c> shows <paramref name="at"/> as root <paramref name="kind"/>'s own last
    /// good poll (<c>rootPolls.&lt;kind&gt;</c>).</summary>
    private static Task WaitForRootPoll(HttpClient client, string kind, DateTimeOffset at)
    {
        string expected = at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        return WatcherRig.WaitFor(async () =>
        {
            using JsonDocument status = JsonDocument.Parse(await client.GetStringAsync("/api/status"));
            return status.RootElement.GetProperty("rootPolls").TryGetProperty(kind, out JsonElement poll)
                && poll.ValueKind == JsonValueKind.String
                && poll.GetString() == expected;
        }, "rootPolls." + kind + " " + expected);
    }

    /// <summary>An environment reader over <paramref name="variables"/>; every other name reads as unset.</summary>
    private static Func<string, string?> Reader(IReadOnlyDictionary<string, string> variables)
    {
        return name => variables.TryGetValue(name, out string? value) ? value : null;
    }

    /// <summary>Asserts that <paramref name="env"/> holds no variable outside <paramref name="allowed"/> and the
    /// python3 shim's own.</summary>
    private static void AssertOnly(JsonElement env, string[] allowed)
    {
        foreach (JsonProperty property in env.EnumerateObject())
        {
            Assert.True(allowed.Contains(property.Name) || InterpreterVariables.Contains(property.Name),
                "passed on: " + property.Name);
        }
    }

    // --- Job 598: pr projects are reviewed while their jobs run ----------------------------------

    private const string PrRow = "{\"Alpha\":{\"merge\":\"pr\",\"note\":\"marker-598-planted\"}}";

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("spec")]
    [InlineData("build")]
    [InlineData("review")]
    [InlineData("approve")]
    public async Task PrProject_WithAnActiveJob_IsNotSkipped_AndItsPrIsPicked(string stage)
    {
        using WatcherRig rig = new();
        rig.Projects(PrRow);
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"" + stage + "\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        string projects = Path.Combine(rig.Root, "factory", "projects.json");
        byte[] before = File.ReadAllBytes(projects);
        DateTime written = File.GetLastWriteTimeUtc(projects);

        await rig.Poll();

        Status status = rig.Status.Current;
        Assert.DoesNotContain(status.Skipped, skip => skip.Reason == SkipStatus.JobActive);
        Assert.Contains(status.Prs, pr => pr.Project == "Alpha" && pr.Number == 1);
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("claude", "Alpha", 1, Sha), (call.Root, call.Project, call.Number, call.HeadSha));
        Assert.Equal(before, File.ReadAllBytes(projects));
        Assert.Equal(written, File.GetLastWriteTimeUtc(projects));
        Assert.DoesNotContain("marker-598", File.ReadAllText(rig.Status.Path), StringComparison.Ordinal);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("local")]
    [InlineData("no-row")]
    [InlineData("no-merge-key")]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("too-large")]
    [InlineData("symlink")]
    [InlineData("linked-folder")]
    [InlineData("not-an-object")]
    [InlineData("row-not-an-object")]
    [InlineData("row-twice")]
    [InlineData("merge-twice")]
    [InlineData("merge-PR")]
    [InlineData("merge-true")]
    [InlineData("merge-1")]
    [InlineData("merge-null")]
    [InlineData("lower-case-name")]
    public async Task ActiveProject_NotPr_IsSkipped_AndNotPicked(string variant)
    {
        using WatcherRig rig = new();
        string projects = Path.Combine(rig.Root, "factory", "projects.json");
        switch (variant)
        {
            case "local":
                rig.Projects("{\"Alpha\":{\"merge\":\"local\"}}");
                break;
            case "no-row":
                rig.Projects("{\"Beta\":{\"merge\":\"pr\"}}");
                break;
            case "no-merge-key":
                rig.Projects("{\"Alpha\":{\"backlog\":\"github\"}}");
                break;
            case "invalid":
                rig.Projects("{\"Alpha\":{\"merge\":\"pr\"}");
                break;
            case "too-large":
                rig.Projects("{\"Alpha\":{\"merge\":\"pr\"},\"pad\":\"" + new string('x', 70 * 1024) + "\"}");
                break;
            case "symlink":
                string outside = Path.Combine(rig.Folder, "outside-projects.json");
                File.WriteAllText(outside, "{\"Alpha\":{\"merge\":\"pr\"}}");
                File.CreateSymbolicLink(projects, outside);
                break;
            case "not-an-object":
                rig.Projects("[{\"Alpha\":{\"merge\":\"pr\"}}]");
                break;
            case "row-not-an-object":
                rig.Projects("{\"Alpha\":\"pr\"}");
                break;
            case "row-twice":
                rig.Projects("{\"Alpha\":{\"merge\":\"pr\"},\"Alpha\":{\"merge\":\"local\"}}");
                break;
            case "merge-twice":
                rig.Projects("{\"Alpha\":{\"merge\":\"local\",\"merge\":\"pr\"}}");
                break;
            case "merge-PR":
                rig.Projects("{\"Alpha\":{\"merge\":\"PR\"}}");
                break;
            case "merge-true":
                rig.Projects("{\"Alpha\":{\"merge\":true}}");
                break;
            case "merge-1":
                rig.Projects("{\"Alpha\":{\"merge\":1}}");
                break;
            case "merge-null":
                rig.Projects("{\"Alpha\":{\"merge\":null}}");
                break;
            case "lower-case-name":
                rig.Projects("{\"alpha\":{\"merge\":\"pr\"}}");
                break;
            default:
                break;
        }

        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"build\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        if (variant == "linked-folder")
        {
            await AssertLinkedFactoryFolderIsLocal(rig);
            return;
        }

        await rig.Poll();

        Assert.Contains(new SkipStatus { Project = "Alpha", Reason = SkipStatus.JobActive }, rig.Status.Current.Skipped);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
    }

    // The rig's root must keep its real factory folder (the poll runs its job.py), so the linked folder is
    // checked on the game root: its factory folder is moved aside and replaced by a link to a copy that has a
    // pr row for factory and a job. Every component below the root is opened no-follow, so neither file behind
    // the link is read: the gate fails closed (story 095) and factory is local, so it is skipped as job_active
    // and the game PR does not start.
    private static async Task AssertLinkedFactoryFolderIsLocal(WatcherRig rig)
    {
        rig.AddGame();
        rig.GameOutput([WatcherRig.Pr("factory", 1, head: WatcherRig.ShaB)]);
        string factory = Path.Combine(rig.GameRoot, "factory");
        string real = Path.Combine(rig.Folder, "game-factory-real");
        Directory.Move(factory, real);
        File.WriteAllText(Path.Combine(real, "projects.json"), "{\"factory\":{\"merge\":\"pr\"}}");
        Directory.CreateDirectory(Path.Combine(real, "jobs", "1-g"));
        File.WriteAllText(Path.Combine(real, "jobs", "1-g", "state.json"),
            "{\"project\":\"factory\",\"stage\":\"done\"}");
        Directory.CreateSymbolicLink(factory, real);

        await rig.Poll();

        Assert.Empty(rig.Status.Current.RootErrors);
        Assert.Contains(new SkipStatus { Root = "game", Project = "factory", Reason = SkipStatus.JobActive },
            rig.Status.Current.Skipped);
        Assert.DoesNotContain(rig.Runner.Calls, call => call.Root == "game");
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("base-main", null)]
    [InlineData("release-true", null)]
    [InlineData("base-main", "review")]
    [InlineData("base-main", "merge")]
    [InlineData("release-true", "merge")]
    public async Task PrProject_WithAnActiveJob_StartsNoReleasePr_UntilTheJobEnds(string kind, string? request)
    {
        using WatcherRig rig = new();
        rig.Projects(PrRow);
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"review\"}");
        JsonObject pr = WatcherRig.Pr("Alpha", 1, request: request);
        if (kind == "base-main")
        {
            pr["base"] = "main";
        }
        else
        {
            pr["release"] = true;
        }

        rig.Output([pr]);

        await rig.Poll();

        Assert.DoesNotContain(rig.Status.Current.Skipped, skip => skip.Reason == SkipStatus.JobActive);
        Assert.True(Assert.Single(rig.Status.Current.Prs).Release);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);

        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"done\"}");
        await rig.Poll();

        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("Alpha", 1, true, request), (call.Project, call.Number, call.Release, call.Request));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task PrProject_TurnedLocalDuringTheCheck_DoesNotStart()
    {
        using WatcherRig rig = new();
        rig.Projects(PrRow);
        rig.Job("1-a", "{\"project\":\"Alpha\",\"stage\":\"build\"}");
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.Check.Answer = _ =>
        {
            rig.Projects("{\"Alpha\":{\"merge\":\"local\"}}");
            return null;
        };

        await rig.Poll();

        Assert.Equal(["Alpha-1"], rig.Check.Calls);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task PrRow_OfTheClaudeRoot_DoesNotLiftTheSkipOfTheGameRoot()
    {
        using WatcherRig rig = new();
        rig.AddGame();
        rig.Projects("{\"factory\":{\"merge\":\"pr\"},\"Alpha\":{\"merge\":\"pr\"}}");
        foreach (string project in new[] { "factory", "Alpha" })
        {
            rig.Job("1-" + project, "{\"project\":\"" + project + "\",\"stage\":\"build\"}");
            string gameJob = Path.Combine(rig.GameRoot, "factory", "jobs", "1-" + project);
            Directory.CreateDirectory(gameJob);
            File.WriteAllText(Path.Combine(gameJob, "state.json"),
                "{\"project\":\"" + project + "\",\"stage\":\"build\"}");
        }

        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.GameOutput([WatcherRig.Pr("Alpha", 1, head: WatcherRig.ShaB)]);

        await rig.Poll();

        Assert.Equal(
            [("game", "Alpha"), ("game", "factory")],
            rig.Status.Current.Skipped.Where(skip => skip.Reason == SkipStatus.JobActive)
                .Select(skip => (skip.Root, skip.Project)));
        ReviewPick call = Assert.Single(rig.Runner.Calls);
        Assert.Equal(("claude", "Alpha", 1), (call.Root, call.Project, call.Number));
    }
}
