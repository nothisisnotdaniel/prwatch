using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PRWatch.Tests;

/// <summary>Review runs without a finished round (job 504): judging, on-purpose stops, the one retry, refused
/// bases, and what a start does with an older status or a run left behind.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class FailedRunTests
{
    private const string Head = WatcherRig.ShaA;

    private const string Key = "claude/Alpha-1";

    private const string Folder = "Alpha-1";

    private static readonly DateTimeOffset Now = FakeClock.DefaultNow;

    // --- AC-1 ------------------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(null, "ok", "none", true, "no_round")]
    [InlineData("review", "ok", "current", true, "no_round")]
    [InlineData(null, "ok", "old-commented", true, "no_round")]
    [InlineData(null, "error", "current", true, "error")]
    [InlineData(null, "budget", "current", true, "budget")]
    [InlineData(null, "timeout", "none", true, "timeout")]
    [InlineData(null, "stopped", "none", true, "stopped")]
    [InlineData(null, "ok", "finished", false, "ok")]
    [InlineData(null, "error", "finished", false, "error")]
    [InlineData("merge", "ok", "current", null, "ok")]
    [InlineData("cancel", "ok", "none", null, "ok")]
    public async Task Poll_JudgesAnEndedReviewRun(string? request, string result, string round, bool? failed,
        string expected)
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        Seed(rig, Run() with { Request = request, Result = result, Reason = "why" });
        rig.Output([WatcherRig.Pr("Alpha", 1, round: Round(round))]);

        await rig.Poll();

        RunStatus run = rig.Status.Current.Runs[Key];
        Assert.Equal(failed, run.Failed);
        Assert.Equal(expected, run.Result);
        Assert.Equal(failed is false ? null : "why", run.Reason);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("failed-poll")]
    [InlineData("skipped")]
    [InlineData("other-head")]
    [InlineData("not-listed")]
    [InlineData("running")]
    public async Task Poll_JudgesNothing(string state)
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        RunStatus before = state == "running" ? Run() with { EndedAt = null } : Run();
        Seed(rig, before);
        rig.Output(
            state == "not-listed" ? [] : [WatcherRig.Pr("Alpha", 1, state == "other-head" ? WatcherRig.ShaB : Head)],
            state == "skipped" ? [new JsonObject { ["project"] = "Alpha", ["reason"] = "gh_failed" }] : []);
        if (state == "failed-poll")
        {
            FakeJobPy.SetExit(rig.Root, 1);
        }

        await rig.Poll();

        Assert.Equal(before, rig.Status.Current.Runs[Key]);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Poll_LeavesARunThatEndedDuringIt_ForTheNextPoll()
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        Seed(rig, Run() with { EndedAt = null, Result = null });
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        FakeJobPy.Hold(rig.Root);
        Task poll = rig.Poll();
        try
        {
            await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Started(rig.Root)), "the poll");
            Seed(rig, Run());
        }
        finally
        {
            FakeJobPy.Release(rig.Root);
        }

        await poll.WaitAsync(WatcherRig.Bound);

        Assert.Null(rig.Status.Current.Runs[Key].Failed);
        FakeJobPy.Unhold(rig.Root);

        await rig.Poll().WaitAsync(WatcherRig.Bound);

        Assert.True(rig.Status.Current.Runs[Key].Failed);
        Assert.Single(rig.Runner.Calls);
    }

    // --- AC-2 ------------------------------------------------------------------------------------

    private const string Waiting = "{\"requests\":[],\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":false}]}";

    // The run lasts from 09:50:00.5 to 09:58:00.
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("{\"requests\":[{\"outcome\":\"stale\",\"at\":\"2026-11-26T09:50:00Z\"}]}", false)]
    [InlineData("{\"requests\":[{\"outcome\":\"invalid\",\"at\":\"2026-11-26T09:58:00Z\"}]}", false)]
    [InlineData("{\"requests\":[{\"outcome\":\"stale\",\"at\":\"2026-11-26T09:49:59Z\"}]}", true)]
    [InlineData("{\"requests\":[{\"outcome\":\"stale\",\"at\":\"2026-11-26T09:58:01Z\"}]}", true)]
    [InlineData("{\"requests\":[{\"outcome\":\"consumed\",\"at\":\"2026-11-26T09:55:00Z\"}]}", true)]
    [InlineData("{\"requests\":[{\"outcome\":\"stale\",\"at\":7},{\"outcome\":[]},3]}", true)]
    [InlineData(Waiting, false)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":true}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":\"false\"}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + WatcherRig.ShaB + "\",\"trusted\":false}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":false,\"consent\":true}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":false,\"trustedByUser\":true}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":false,\"tests\":\"pass\"}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"" + Head + "\",\"trusted\":false},{\"headSha\":\"" + Head + "\",\"trusted\":true}]}", true)]
    [InlineData("{\"rounds\":[{\"headSha\":\"\\ud800\",\"trusted\":false}]}", true)]
    [InlineData("{\"rounds\":{},\"requests\":{}}", true)]
    [InlineData("[]", true)]
    [InlineData("not json", true)]
    [InlineData("", true)]
    [InlineData(null, true)]
    public async Task Poll_DecidesAnOnPurposeStop_FromTheStateFile(string? state, bool failed)
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        Seed(rig, Run() with { StartedAt = Now.AddMinutes(-10).AddMilliseconds(500), EndedAt = Now.AddMinutes(-2) });
        if (state is not null)
        {
            WriteState(rig.Root, state);
        }

        rig.Output([WatcherRig.Pr("Alpha", 1, round: Round("current"))]);

        await rig.Poll();

        Assert.Equal(failed, rig.Status.Current.Runs[Key].Failed);
        Assert.Equal(failed ? "no_round" : "ok", rig.Status.Current.Runs[Key].Result);
        if (state is not null)
        {
            Assert.Equal(state, File.ReadAllText(Path.Combine(rig.Root, "factory", "prs", Folder, "state.json")));
        }
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("none", false)]
    [InlineData("prs", true)]
    [InlineData("pr", true)]
    [InlineData("file", true)]
    [InlineData("folder-as-file", true)]
    [InlineData("large", true)]
    [InlineData("factory", true)]
    public async Task Poll_ReadsNoStateThroughALink_OrTooLarge(string at, bool failed)
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        Seed(rig, Run());
        string factory = Path.Combine(rig.Root, "factory");
        string file = Path.Combine(factory, "prs", Folder, "state.json");
        WriteState(rig.Root, Waiting + (at == "large" ? new string(' ', RunVerdicts.MaxStateBytes) : ""));
        string moved = Path.Combine(rig.Folder, "moved");
        switch (at)
        {
            case "factory":
                Directory.Move(factory, moved);
                Directory.CreateSymbolicLink(factory, moved);
                break;
            case "prs":
                Directory.Move(Path.Combine(factory, "prs"), moved);
                Directory.CreateSymbolicLink(Path.Combine(factory, "prs"), moved);
                break;
            case "pr":
                Directory.Move(Path.Combine(factory, "prs", Folder), moved);
                Directory.CreateSymbolicLink(Path.Combine(factory, "prs", Folder), moved);
                break;
            case "file":
                File.Move(file, moved);
                File.CreateSymbolicLink(file, moved);
                break;
            case "folder-as-file":
                File.Delete(file);
                Directory.CreateDirectory(file);
                break;
        }

        if (at == "factory")
        {
            // The poll itself may refuse such a root, so the judge is asked directly.
            Assert.False(RunVerdicts.IsStoppedOnPurpose(rig.Root, Key, Run()));
            return;
        }

        rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await rig.Poll();

        Assert.Equal(failed, rig.Status.Current.Runs[Key].Failed);
    }

    // --- AC-3, AC-4 ------------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("none", null)]
    [InlineData("current", null)]
    [InlineData("current", "review")]
    public async Task Failed_StartsOnceMore_WithTheSameRequest_AndNeverAgain(string round, string? request)
    {
        using WatcherRig rig = new();
        Seed(rig, Run() with { Request = request });
        rig.Output([WatcherRig.Pr("Alpha", 1, request: request, round: Round(round))]);

        await rig.Poll();

        Assert.Equal(new ReviewPick("claude", "Alpha", 1, Head, true, request, Retry: true, Url: WatcherRig.Url(1)),
            Assert.Single(rig.Runner.Calls));
        Assert.True(rig.Status.Current.Runs[Key].Retried);

        End(rig);
        await rig.Poll();
        rig.Open();
        await rig.Poll();

        Assert.Single(rig.Runner.Calls);
        Assert.True(rig.Status.Current.Runs[Key].Failed);
        Assert.Equal(request is not null, Assert.Single(rig.Status.Current.Prs).RequestUnused);
    }

    /// <summary>Job 1118, AC-14: an automatic review and its one retry never need Face ID, neither with a registered
    /// device nor with a separate page and none.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("nothing")]
    [InlineData("a device")]
    [InlineData("a separate page")]
    public async Task AnAutomaticReview_AndItsRetry_NeedNoFaceId(string setup)
    {
        using WatcherRig rig = new();
        FaceIdSetup.Make(rig, setup);
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        await rig.Poll();
        rig.Clock.Advance(TimeSpan.FromMinutes(10));
        await rig.Poll();
        ReviewPick first = Assert.Single(rig.Runner.Calls);
        Assert.Null(first.Request);

        Seed(rig, Run());
        await rig.Poll();

        Assert.Equal(first with { Retry = true }, rig.Runner.Calls.Last());
        Assert.Equal(2, rig.Runner.Calls.Count);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Failed_ANewerTapCounts_AndItsFailedRunIsNotRetriedAgain()
    {
        using WatcherRig rig = new();
        Seed(rig, Run() with { Request = "review", Retried = true });
        rig.Output([WatcherRig.Pr("Alpha", 1, request: "review", round: Round("current"))]);
        await rig.Poll();
        Assert.Empty(rig.Runner.Calls);

        rig.Status.Update(status => status with
        {
            Taps = status.Taps.SetItem(Key, new TapStatus { Action = "review", HeadSha = Head, At = Now }),
        });
        await rig.Poll();

        Assert.Equal(new ReviewPick("claude", "Alpha", 1, Head, true, "review", Url: WatcherRig.Url(1)),
            Assert.Single(rig.Runner.Calls));
        Assert.True(rig.Status.Current.Runs[Key].Retried);

        End(rig);
        await rig.Poll();

        Assert.True(rig.Status.Current.Runs[Key].Failed);
        Assert.Single(rig.Runner.Calls);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("untrusted")]
    [InlineData("auto-off")]
    [InlineData("quiet")]
    [InlineData("job")]
    [InlineData("check")]
    [InlineData("brake")]
    [InlineData("login")]
    [InlineData("finished")]
    [InlineData("not-failed")]
    [InlineData("merge")]
    [InlineData("retried")]
    [InlineData("no-run")]
    public async Task Failed_StartsNothing_WhileARuleHolds(string gate)
    {
        using WatcherRig rig = new();
        Seed(rig, gate == "no-run" ? null : Run() with
        {
            Retried = gate == "retried",
            Failed = gate == "not-failed" ? false : null,
            Request = gate == "merge" ? "merge" : null,
        });
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: gate != "untrusted",
            round: Round(gate == "finished" ? "finished" : "current"))]);
        switch (gate)
        {
            case "auto-off":
                rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":false}}}");
                break;
            case "quiet":
                rig.Change("{\"quietMinutes\":10}");
                break;
            case "job":
                rig.Job("001-x", "{\"project\":\"Alpha\",\"stage\":\"build\"}");
                break;
            case "check":
                rig.Check.Answer = _ => PrWaiting.Unreachable;
                break;
            case "brake":
                rig.Status.Update(status => status with
                {
                    PlanUsage = new PlanUsage
                    {
                        FiveHour = new UsageWindow { Utilization = 1, ResetsAt = Now.AddHours(1) }, At = Now,
                    },
                });
                break;
            case "login":
                rig.Status.Update(status => status with
                {
                    Login = status.Login with { State = LoginStatus.NeedsLogin },
                });
                break;
        }

        await rig.Poll();
        await rig.Poll();

        Assert.Empty(rig.Runner.Calls);
    }

    // --- AC-10 -----------------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("Alpha", "develop", false)]
    [InlineData("Alpha", "main", false)]
    [InlineData("Alpha", "feature", true)]
    [InlineData("Alpha", "Main", true)]
    [InlineData("Alpha", "Develop", true)]
    [InlineData("Alpha", "develop ", true)]
    [InlineData("Alpha", "", true)]
    [InlineData("Alpha", null, true)]
    [InlineData("factory", "main", false)]
    [InlineData("factory", "develop", false)]
    [InlineData("factory", "feature", true)]
    [InlineData("factory", "Develop", true)]
    public async Task Base_ThatIsNotTheReviewedBranch_IsRefused(string project, string? name, bool refused)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr(project, 1);
        pr["base"] = name;
        rig.Output([pr]);

        await rig.Poll();

        Assert.Equal(refused, Assert.Single(rig.Status.Current.Prs).BaseRefused);
        Assert.Equal(refused ? 0 : 1, rig.Runner.Calls.Count);
        Assert.Equal(refused ? 0 : 1, rig.Check.Calls.Count);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(null, false)]
    [InlineData("review", false)]
    [InlineData("merge", false)]
    [InlineData("cancel", true)]
    public async Task Base_Refused_StartsOnlyACancel_AndARetargetClearsIt(string? request, bool starts)
    {
        using WatcherRig rig = new();
        JsonObject pr = WatcherRig.Pr("Alpha", 1, request: request);
        pr["base"] = "SECRET-BASE-q7";
        rig.Output([pr]);

        await rig.Poll();

        Assert.Equal(starts ? 1 : 0, rig.Runner.Calls.Count);
        Assert.DoesNotContain("SECRET-BASE", File.ReadAllText(Path.Combine(rig.DataFolder, "status.json")),
            StringComparison.Ordinal);

        rig.Output([WatcherRig.Pr("Alpha", 1, request: request)]);
        await rig.Poll();

        Assert.False(Assert.Single(rig.Status.Current.Prs).BaseRefused);
        Assert.Single(rig.Runner.Calls);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Base_Missing_IsRefused_AndAFailedRunIsNotRetried()
    {
        using WatcherRig rig = new();
        Seed(rig, Run());
        JsonObject pr = WatcherRig.Pr("Alpha", 1);
        pr.Remove("base");
        rig.Output([pr]);

        await rig.Poll();
        await rig.Poll();

        Assert.True(rig.Status.Current.Runs[Key].Failed);
        Assert.Empty(rig.Runner.Calls);
    }

    // --- AC-5, AC-11 -----------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("no-lock")]
    [InlineData("left-behind")]
    [InlineData("updater")]
    [InlineData("live")]
    public async Task Start_EndsARunLeftBehind_UnlessARunHoldsTheLock(string state)
    {
        using PrWatchFactory factory = new();
        RunStatus before = Run() with { EndedAt = null, Result = null };
        string data = factory.CreateDataFolder();
        Status status = new() { Runs = ImmutableSortedDictionary<string, RunStatus>.Empty.Add(Key, before) };
        File.WriteAllBytes(Path.Combine(data, "status.json"),
            JsonSerializer.SerializeToUtf8Bytes(status, PrWatchJson.FileOptions));
        ProcessStartInfo info = new(state == "live" ? "/bin/sleep" : "/usr/bin/true");
        if (state == "live")
        {
            info.ArgumentList.Add("600");
        }

        using Process owner = Process.Start(info)!;
        try
        {
            string folder = Path.Combine(data, UpdateLock.FolderName);
            if (state != "no-lock")
            {
                Directory.CreateDirectory(folder);
            }

            if (state == "live")
            {
                File.WriteAllBytes(Path.Combine(folder, UpdateLock.MarkerName), UpdateLock.Marker(owner.Id, UpdateLock.StartTicks(owner)));
            }
            else if (state == "left-behind")
            {
                await owner.WaitForExitAsync();
                File.WriteAllBytes(Path.Combine(folder, UpdateLock.MarkerName), UpdateLock.Marker(owner.Id, 638000000000000000L));
            }

            using HttpClient client = factory.CreateClient();
            using HttpResponseMessage health = await client.GetAsync("/health");

            RunStatus run = factory.Services.GetRequiredService<StatusStore>().Current.Runs[Key];
            Assert.Equal(
                state == "live" ? before : before with { EndedAt = factory.Clock.GetUtcNow(), Result = RunStatus.Stopped },
                run);
        }
        finally
        {
            if (!owner.HasExited)
            {
                owner.Kill();
            }

            await owner.WaitForExitAsync();
        }
    }

    // --- AC-6: nothing of the reason in the logs ----------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Reason_IsInNoLogLine_AndItsSecretNowhere()
    {
        using PrWatchFactory factory = new();
        string root = TestFactoryRoot.Create(factory.TempFolder);
        FakeJobPy.Write(root, Path.Combine(factory.TempFolder, "poll-calls.jsonl"));
        FakeJobPy.SetOutput(root, "{\"prs\":[" + WatcherRig.Pr("Alpha", 1).ToJsonString() + "],\"skipped\":[]}");
        string claude = FakeClaude.Write(Path.Combine(factory.TempFolder, "claude-bin"),
            Path.Combine(factory.TempFolder, "claude-calls.jsonl"));
        FakeClaude.SetStderr(claude, "PLANTED-STDERR");
        FakeClaude.SetStream(claude, "{\"type\":\"result\",\"subtype\":\"error\",\"is_error\":true,"
            + "\"result\":\"VISIBLE-REASON ghp_PLANTED0123\",\"total_cost_usd\":0.1}");
        FakeGit.UseGh(factory, Path.Combine(factory.TempFolder, "gh-bin"));
        factory.FactoryRoot = root;
        JsonObject settings = new() { ["enabled"] = true, ["factoryRoot"] = root, ["claudePath"] = claude, ["quietMinutes"] = 0 };
        string data = factory.CreateDataFolder();
        File.WriteAllText(Path.Combine(data, SettingsStore.FileName), settings.ToJsonString());
        using RequestTests.CapturingLog log = new();
        Action<IServiceCollection>? others = factory.TestServices;
        factory.TestServices = services =>
        {
            others?.Invoke(services);
            services.AddSingleton<ILoggerProvider>(log);
        };
        using HttpClient client = factory.CreateClient();
        StatusStore store = factory.Services.GetRequiredService<StatusStore>();

        await WatcherRig.WaitFor(() => Task.FromResult(
            store.Current.Runs.TryGetValue(Key, out RunStatus? run) && run.EndedAt is not null), "the run's end");

        Assert.Equal("VISIBLE-REASON [redacted]", store.Current.Runs[Key].Reason);
        Assert.DoesNotContain("PLANTED", File.ReadAllText(Path.Combine(data, "status.json")), StringComparison.Ordinal);
        Assert.NotEmpty(log.Lines);
        Assert.All(log.Lines, line =>
        {
            Assert.DoesNotContain("PLANTED", line, StringComparison.Ordinal);
            Assert.DoesNotContain("VISIBLE-REASON", line, StringComparison.Ordinal);
        });
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task OldStatus_LoadsWithEverything_AndItsEndedRunIsJudgedAtTheNextPoll()
    {
        using WatcherRig rig = new();
        rig.Runner.Result = false;
        Seed(rig, Run());
        rig.Status.Update(status => status with
        {
            Taps = status.Taps.SetItem(Key, new TapStatus { Action = "review", HeadSha = Head, At = Now.AddHours(-1) }),
        });
        rig.Output([WatcherRig.Pr("Alpha", 1, round: Round("old-commented"))]);
        rig.Change("{\"quietMinutes\":10}");
        await rig.Poll();
        string file = Path.Combine(rig.DataFolder, "status.json");
        JsonObject old = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        JsonObject pr = old["prs"]![0]!.AsObject();
        Assert.True(pr.Remove("baseRefused"));
        Assert.True(pr["round"]!.AsObject().Remove("commented"));
        JsonObject run = old["runs"]![Key]!.AsObject();
        Assert.True(run.Remove("failed") && run.Remove("retried") && run.Remove("reason"));
        run["result"] = "ok";
        File.WriteAllText(file, old.ToJsonString());
        DateTimeOffset seen = Assert.Single(rig.Status.Current.Prs).HeadSeenAt;
        rig.Clock.Advance(TimeSpan.FromMinutes(1));

        rig.Open();

        Assert.Equal(seen, Assert.Single(rig.Status.Current.Prs).HeadSeenAt);
        Assert.Equal(Run(), rig.Status.Current.Runs[Key]);
        Assert.Single(rig.Status.Current.Taps);

        await rig.Poll();

        Assert.True(rig.Status.Current.Runs[Key].Failed);
        Assert.Equal(RunStatus.NoRound, rig.Status.Current.Runs[Key].Result);
        Assert.Equal(seen, Assert.Single(rig.Status.Current.Prs).HeadSeenAt);
    }

    private static RunStatus Run()
    {
        return new RunStatus
        {
            HeadSha = Head,
            StartedAt = Now.AddMinutes(-10),
            EndedAt = Now.AddMinutes(-2),
            ExitCode = 0,
            Result = RunStatus.Ok,
        };
    }

    private static void Seed(WatcherRig rig, RunStatus? run)
    {
        rig.Status.Update(status => status with
        {
            Runs = run is null ? status.Runs.Remove(Key) : status.Runs.SetItem(Key, run),
        });
    }

    private static void End(WatcherRig rig)
    {
        Seed(rig, rig.Status.Current.Runs[Key] with { EndedAt = rig.Clock.GetUtcNow(), Result = RunStatus.Ok });
    }

    private static JsonObject? Round(string kind)
    {
        return kind switch
        {
            "none" => null,
            "current" => WatcherRig.Round(1, Head, current: true),
            "finished" => WatcherRig.Round(1, Head, current: true, commented: true),
            _ => WatcherRig.Round(1, WatcherRig.ShaB, current: false, commented: true),
        };
    }

    private static void WriteState(string root, string content)
    {
        string folder = Path.Combine(root, "factory", "prs", Folder);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "state.json"), content);
    }
}
