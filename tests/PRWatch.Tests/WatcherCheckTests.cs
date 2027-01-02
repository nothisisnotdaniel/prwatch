using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>The watcher's check before each start (job 497, AC-6 to AC-9), on a <see cref="WatcherRig"/> with a
/// <see cref="FakeRepositoryCheck"/> and, where nothing may start, the real runner's files.</summary>
public sealed class WatcherCheckTests
{
    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("unreachable", null)]
    [InlineData("timeout", null)]
    [InlineData("unreachable", "review")]
    [InlineData("timeout", "merge")]
    public async Task FailedCheck_StartsNothing_ShowsWaiting_AndTheNextPassingPollStartsTheSameHead(string code,
        string? request)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, request: request)]);
        string requestFile = WriteRequest(rig);
        rig.Check.Answer = _ => code;

        for (int polls = 1; polls <= 2; polls++)
        {
            await rig.Poll();

            Assert.Equal(polls, rig.Check.Calls.Count);
            Assert.Empty(rig.Runner.Calls);
            Assert.Empty(rig.Status.Current.Runs);
            Assert.Null(rig.Status.Current.Pick);
            Assert.Null(rig.Status.Current.LastError);
            Assert.Empty(rig.Ledger.Entries);
            Assert.False(Directory.Exists(Path.Combine(rig.DataFolder, ".update.lock")));
            Assert.Equal("{\"kept\":true}", File.ReadAllText(requestFile));
            PrStatus pr = Assert.Single(rig.Status.Current.Prs);
            Assert.Equal(code, pr.Waiting);
            Assert.False(pr.RequestUnused);
            using JsonDocument stored = JsonDocument.Parse(File.ReadAllBytes(rig.Status.Path));
            Assert.Equal(code, stored.RootElement.GetProperty("prs")[0].GetProperty("waiting").GetString());
        }

        rig.Open();
        Assert.Equal(code, Assert.Single(rig.Status.Current.Prs).Waiting);
        rig.Check.Answer = _ => null;
        await rig.Poll();

        Assert.Equal(new ReviewPick("claude", "Alpha", 1, WatcherRig.ShaA, true, request, Url: WatcherRig.Url(1)),
            Assert.Single(rig.Runner.Calls));
        Assert.Null(Assert.Single(rig.Status.Current.Prs).Waiting);
        Assert.Equal("Alpha", rig.Status.Current.Pick?.Project);
        Assert.Equal("{\"kept\":true}", File.ReadAllText(requestFile));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task FailedCheck_GoesOnWithTheNextProject_AndChecksAProjectOnlyOncePerPoll()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Alpha", 2), WatcherRig.Pr("Beta", 3)]);
        rig.Check.Answer = key => key == "Alpha-1" ? PrWaiting.Unreachable : null;

        await rig.Poll();

        Assert.Equal(["Alpha-1", "Beta-3"], rig.Check.Calls);
        Assert.Equal("Beta", Assert.Single(rig.Runner.Calls).Project);
        Assert.Equal(["unreachable", null, null], rig.Status.Current.Prs.Select(pr => pr.Waiting));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task EveryCheckFailing_ChecksEachProjectOnce_AndStartsNothing()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Alpha", 2), WatcherRig.Pr("Beta", 3), WatcherRig.Pr("Beta", 4)]);
        rig.Check.Answer = key => key == "Alpha-1" ? PrWaiting.Unreachable : PrWaiting.Timeout;

        await rig.Poll();

        Assert.Equal(["Alpha-1", "Beta-3"], rig.Check.Calls);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
        Assert.Equal(["unreachable", null, "timeout", null], rig.Status.Current.Prs.Select(pr => pr.Waiting));
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("busy")]
    [InlineData("brake")]
    [InlineData("login")]
    [InlineData("not-due")]
    [InlineData("disabled")]
    public async Task NoCheckRuns_WhenNothingCouldStart(string why)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: why != "not-due")]);
        Apply(rig, why);

        await rig.Poll();

        Assert.Empty(rig.Check.Calls);
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(rig.Status.Current.Pick);
        Assert.Null(Assert.Single(rig.Status.Current.Prs).Waiting);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("disabled")]
    [InlineData("project-removed")]
    [InlineData("root-unset")]
    [InlineData("brake")]
    [InlineData("login")]
    [InlineData("busy")]
    [InlineData("job-active")]
    [InlineData("new-head")]
    [InlineData("round-current")]
    [InlineData("auto-review-off")]
    [InlineData("quiet")]
    [InlineData("earlier-pr")]
    public async Task AfterAPassedCheck_NothingStarts_WhenThePrIsNoLongerTheOneToStart(string change)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: false), WatcherRig.Pr("Alpha", 2)]);
        rig.Check.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task poll = rig.Poll();
        await rig.Check.Entered.Task.WaitAsync(WatcherRig.Bound);

        // The status lock is free while the check runs: this update would block otherwise.
        Apply(rig, change);
        rig.Check.Hold.SetResult();
        await poll.WaitAsync(WatcherRig.Bound);

        Assert.Equal(["Alpha-2"], rig.Check.Calls);
        Assert.Empty(rig.Runner.Calls);
        Assert.Empty(rig.Status.Current.Runs);
        Assert.Null(rig.Status.Current.Pick);
        Assert.All(rig.Status.Current.Prs, pr => Assert.Null(pr.Waiting));
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task AfterAPassedCheck_ThePrStarts_WithTheRequestTappedDuringTheCheck()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 2)]);
        rig.Check.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task poll = rig.Poll();
        await rig.Check.Entered.Task.WaitAsync(WatcherRig.Bound);

        ChangePrs(rig, pr => pr with { Request = "review" });
        rig.Check.Hold.SetResult();
        await poll.WaitAsync(WatcherRig.Bound);

        Assert.Equal("review", Assert.Single(rig.Runner.Calls).Request);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task CancelledDuringACheck_StartsNothing()
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.Check.Hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenSource stop = new();
        Task poll = rig.Watcher.PollOnceAsync(stop.Token);
        await rig.Check.Entered.Task.WaitAsync(WatcherRig.Bound);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => poll.WaitAsync(WatcherRig.Bound));
        Assert.Empty(rig.Runner.Calls);
        Assert.Null(Assert.Single(rig.Status.Current.Prs).Waiting);
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData("same", "unreachable")]
    [InlineData("new-head", null)]
    [InlineData("round-current", null)]
    [InlineData("untrusted", null)]
    public async Task Waiting_StaysOnlyWhileTheSameHeadIsDue(string change, string? expected)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        rig.Check.Answer = _ => PrWaiting.Unreachable;
        await rig.Poll();
        Assert.Equal("unreachable", Assert.Single(rig.Status.Current.Prs).Waiting);

        // No check runs in the second poll, so only the poll itself keeps or clears the code.
        rig.Runner.IsBusy = true;
        rig.Output([WatcherRig.Pr("Alpha", 1,
            head: change == "new-head" ? WatcherRig.ShaB : WatcherRig.ShaA,
            trusted: change != "untrusted",
            round: change == "round-current" ? WatcherRig.Round(1, WatcherRig.ShaA, current: true) : null)]);
        await rig.Poll();

        Assert.Single(rig.Check.Calls);
        Assert.Equal(expected, Assert.Single(rig.Status.Current.Prs).Waiting);
    }

    private static void Apply(WatcherRig rig, string change)
    {
        switch (change)
        {
            case "disabled":
                rig.Change("{\"enabled\":false}");
                break;
            case "project-removed":
                rig.Change("{\"roots\":{\"claude\":{\"projects\":[\"Beta\"]}}}");
                break;
            case "root-unset":
                rig.Change("{\"enabled\":false,\"roots\":{\"claude\":{\"path\":null}}}");
                break;
            case "auto-review-off":
                rig.Change("{\"roots\":{\"claude\":{\"autoReviewTrusted\":false}}}");
                break;
            case "quiet":
                rig.Change("{\"quietMinutes\":10}");
                break;
            case "brake":
                rig.Status.Update(status => status with
                {
                    PlanUsage = new PlanUsage
                    {
                        FiveHour = new UsageWindow { Utilization = 1, ResetsAt = rig.Clock.GetUtcNow().AddHours(1) },
                        At = rig.Clock.GetUtcNow(),
                    },
                });
                break;
            case "login":
                rig.Status.Update(status => status with
                {
                    Login = status.Login with { State = LoginStatus.NeedsLogin },
                });
                break;
            case "busy":
                rig.Runner.IsBusy = true;
                break;
            case "job-active":
                rig.Job("1-x", "{\"project\":\"Alpha\",\"stage\":\"build\"}");
                break;
            case "new-head":
                ChangePrs(rig, pr => pr.Number == 2 ? pr with { HeadSha = WatcherRig.ShaB } : pr);
                break;
            case "round-current":
                ChangePrs(rig, pr => pr with
                {
                    Round = new RoundStatus { K = 1, HeadSha = pr.HeadSha, Current = true, Clean = false },
                });
                break;
            case "earlier-pr":
                ChangePrs(rig, pr => pr.Number == 1 ? pr with { Request = "review" } : pr);
                break;
            case "not-due":
                break;
            default:
                throw new ArgumentException(change, nameof(change));
        }
    }

    private static void ChangePrs(WatcherRig rig, Func<PrStatus, PrStatus> change)
    {
        rig.Status.Update(status => status with { Prs = [.. status.Prs.Select(change)] });
    }

    private static string WriteRequest(WatcherRig rig)
    {
        string folder = Path.Combine(rig.Root, "factory", "prs", "Alpha-1");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "request.json");
        File.WriteAllText(file, "{\"kept\":true}");
        return file;
    }
}
