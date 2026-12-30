using System.Collections.Immutable;
using System.Diagnostics;

namespace PRWatch.Tests;

/// <summary>The claim of a PR with the machine's own label (<c>docs/review-tag.md</c>), on a <see cref="FakeGitHub"/>.</summary>
public sealed class ReviewTagTests : IDisposable
{
    private const string RunKey = "claude/Alpha-1";

    private const string Foreign = "prwatch: pi 11111111";

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly string folder = Path.Combine(Path.GetTempPath(), "prwatch-tag-" + Guid.NewGuid().ToString("N"));

    private readonly FakeGitHub gitHub = new();

    public ReviewTagTests()
    {
        Directory.CreateDirectory(folder);
        gitHub.Push(1);
        gitHub.Clock.Advance(Second);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    // --- AC-1, AC-14: whole machines -----------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task TwoMachines_PickTheSamePrAtTheSameMoment_ExactlyOneReviewsIt()
    {
        using TagMachine first = new(gitHub, "studio", realRunner: false);
        using TagMachine second = new(gitHub, "pi", realRunner: false);
        first.Rig.Output([WatcherRig.Pr("Alpha", 1)]);
        second.Rig.Output([WatcherRig.Pr("Alpha", 1)]);
        // Both have looked at the PR before either sets its label, so neither sees the other's tag at its first look.
        TaskCompletionSource bothLooked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int looked = 0;
        foreach (TagMachine machine in new[] { first, second })
        {
            machine.Calls.Before = name =>
            {
                if (name != "CreateLabel")
                {
                    return Task.CompletedTask;
                }

                if (Interlocked.Increment(ref looked) == 2)
                {
                    bothLooked.SetResult();
                }

                return bothLooked.Task;
            };
        }

        Task polls = Task.WhenAll(first.Rig.Poll(), second.Rig.Poll());
        await WatcherRig.WaitFor(() => Task.FromResult(first.IsSettling() && second.IsSettling()), "both labels");
        gitHub.Clock.Advance(ReviewTag.SettleTime);
        first.Rig.Clock.Advance(ReviewTag.SettleTime);
        second.Rig.Clock.Advance(ReviewTag.SettleTime);
        await polls;

        Assert.Equal(1, first.Rig.Runner.Calls.Count + second.Rig.Runner.Calls.Count);
        bool firstWon = first.Rig.Runner.Calls.Count == 1;
        TagMachine winner = firstWon ? first : second;
        TagMachine loser = firstWon ? second : first;
        PrStatus waiting = Assert.Single(loser.Rig.Status.Current.Prs);
        Assert.Equal((PrWaiting.Tagged, winner.Name), (waiting.Waiting, waiting.WaitingOn));
        Assert.Equal([winner.Label], gitHub.LabelsOn(1));
        Assert.Null(Assert.Single(winner.Rig.Status.Current.Prs).Waiting);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task OneMachine_StartsThePrsOfBefore_InTheSameOrder()
    {
        gitHub.Push(2);
        using WatcherRig plain = new();
        using TagMachine tagged = new(gitHub, "studio", realRunner: false);
        foreach (WatcherRig rig in new[] { plain, tagged.Rig })
        {
            rig.Output([WatcherRig.Pr("Alpha", 1), WatcherRig.Pr("Alpha", 2, trusted: false, request: "review")]);
        }

        for (int poll = 0; poll < 3; poll++)
        {
            await plain.Poll();
            await tagged.Poll();
            EndRuns(plain);
            EndRuns(tagged.Rig);
            if (tagged.Rig.Runner.Claim is { } claim)
            {
                Assert.False(claim.HasEarlierRounds);
                await claim.TakeOffAsync();
            }
        }

        Assert.Equal([1, 2], plain.Runner.Calls.Select(call => call.Number).Distinct().Order());
        Assert.Equal(plain.Runner.Calls, tagged.Rig.Runner.Calls);
        Assert.Empty(gitHub.LabelsOn(1));
        Assert.Empty(gitHub.LabelsOn(2));
    }

    // --- AC-2: taking over ---------------------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, -300)]
    [InlineData(true, 300)]
    public async Task Tag_CanBeTakenOverAfter30MinutesWithoutARenewal_NotBefore(bool renewed, int clockMinutes)
    {
        Machine first = New("studio");
        Machine second = New("pi", clockMinutes);
        await first.Claim();
        ITagClaim held = first.Held!;
        if (renewed)
        {
            Advance(TimeSpan.FromMinutes(20), first, second);
            Assert.Equal(TagRenewal.Renewed, await held.RenewAsync(CancellationToken.None));
        }

        // The own claim went on for 15 s after its label was set.
        TimeSpan age = renewed ? TimeSpan.Zero : ReviewTag.SettleTime;
        Advance(ReviewTag.LiveTime - age - Second, first, second);
        TagAnswer early = await second.Claim();
        Assert.Equal((null, PrWaiting.Tagged, "studio"), (early.Claim, early.Waiting, early.Machine));

        Advance(Second, first, second);
        Assert.NotNull((await second.Claim()).Claim);
        Assert.True(held.IsOver);
    }

    // --- AC-4: never two at once ---------------------------------------------------------------------

    public static TheoryData<string, int> Stops()
    {
        TheoryData<string, int> stops = [];
        foreach ((string phase, int count) in new[] { ("claim", 8), ("again", 8), ("renew", 2), ("end", 1) })
        {
            for (int call = 1; call <= count; call++)
            {
                stops.Add(phase, call);
            }
        }

        return stops;
    }

    /// <summary>One machine stops at a call: before it, between its effect and its answer, or the call is killed and lands
    /// later. The other goes as far as it can, time passes, and the first goes on or starts again.</summary>
    [NotWindowsTheory(SkipReasons.Reviews)]
    [MemberData(nameof(Stops))]
    public async Task WhereverOneMachineStops_NeverDoBothHaveARun(string phase, int call)
    {
        int claims = 0;
        foreach (string where in new[] { "before", "after", "late" })
        {
            foreach (int seconds in new[] { 0, 16, 6 * 60, 26 * 60, 31 * 60 })
            {
                foreach (bool restarts in new[] { false, true })
                {
                    foreach (bool sameName in new[] { false, true })
                    {
                        string what = $"{phase} {call} {where} {seconds} s, restarts {restarts}, same name {sameName}";
                        claims += await PlayOut(phase, call, where, seconds, restarts, sameName, what);
                    }
                }
            }
        }

        // The table did not pass because nothing ever ran.
        Assert.True(claims >= 60, "only " + claims + " claims");
    }

    /// <summary>A take-off that was killed may land up to 15 s later, on the label of the machine's next claim: the second
    /// read comes after that, so no run starts on a tag that is about to vanish.</summary>
    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task AKilledTakeOff_ThatLandsInTheNextClaim_LeavesNoRunWithoutItsTag()
    {
        Machine first = New("studio");
        Machine second = New("pi");
        await first.Claim();
        first.StopAt(1, "late");
        await first.Held!.TakeOffAsync();
        gitHub.Clock.Advance(Second);
        first.Clock.Advance(Second);

        await first.Claim();
        gitHub.Clock.Advance(FakeGitHub.LateBy);
        bool secondRuns = (await second.Claim()).Claim is not null;

        Assert.False(first.HasRun && secondRuns);
        Assert.True(secondRuns);
    }

    // --- AC-5: a claim that can't be made ------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("ReadLabel", 1, false)]
    [InlineData("ReadPull", 1, false)]
    [InlineData("ReadLabels", 1, false)]
    [InlineData("ReadEvents", 1, false)]
    [InlineData("CreateLabel", 1, false)]
    [InlineData("AddLabel", 1, false)]
    [InlineData("ReadLabels", 2, false)]
    [InlineData("ReadEvents", 2, false)]
    [InlineData("ReadLogin", 1, true)]
    [InlineData("ReadComments", 1, true)]
    [InlineData("ReadPushes", 1, true)]
    [InlineData("ReadLogin", 2, true)]
    [InlineData("ReadComments", 2, true)]
    [InlineData("ReadPushes", 2, true)]
    public async Task AnyFailedCall_GivesNoClaim(string name, int nth, bool withRounds)
    {
        if (withRounds)
        {
            AddForeignRound();
            gitHub.Push(1);
        }

        Machine machine = New("studio");
        int count = 0;
        machine.Calls.Fails = called => called == name && ++count == nth;

        TagAnswer answer = await machine.Claim();

        Assert.Equal(nth, count);
        Assert.Equal((null, PrWaiting.TagFailed, null), (answer.Claim, answer.Waiting, answer.Machine));
        Assert.Empty(gitHub.LabelsOn(1));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("no-url")]
    [InlineData("other-url")]
    [InlineData("head")]
    [InlineData("bad-id")]
    [InlineData("open-folder")]
    [InlineData("lost-label")]
    public async Task APrOrAnIdThatDoesNotFit_GivesNoClaim(string what)
    {
        Machine machine = New("studio");
        ReviewPick pick = machine.Pick;
        switch (what)
        {
            case "no-url":
                machine.Pick = pick with { Url = null };
                break;
            case "other-url":
                machine.Pick = pick with { Url = "https://github.com/owner/other/pull/1" };
                break;
            case "head":
                machine.Pick = pick with { HeadSha = WatcherRig.ShaB };
                break;
            case "bad-id":
                Assert.True(PrivateFolder.Create(machine.Folder, ReviewTag.IdFileName, "no id\n"u8.ToArray()));
                break;
            case "open-folder":
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(machine.Folder,
                        File.GetUnixFileMode(machine.Folder) | UnixFileMode.OtherRead | UnixFileMode.OtherWrite);
                }

                break;
            default:
                // Somebody takes the label off between the two reads.
                machine.Calls.After = name =>
                {
                    if (name == "AddLabel")
                    {
                        gitHub.Untag(1, gitHub.LabelsOn(1)[0]);
                    }

                    return Task.CompletedTask;
                };
                break;
        }

        Assert.Equal(PrWaiting.TagFailed, (await machine.Claim()).Waiting);

        Assert.Null(machine.Held);
        Assert.Empty(gitHub.LabelsOn(1));
        Assert.Equal(what == "lost-label", machine.Calls.Calls.Contains("AddLabel"));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APrWithoutAClaim_KeepsItsTap_AndTheNextPrStartsInTheSamePoll(bool tagged)
    {
        gitHub.Push(2);
        using TagMachine machine = new(gitHub, "studio", realRunner: false);
        if (tagged)
        {
            gitHub.Tag(1, Foreign);
        }

        int reads = 0;
        machine.Calls.Fails = name => !tagged && name == "ReadPull" && ++reads == 1;
        machine.Rig.Output([WatcherRig.Pr("Alpha", 1, request: "review"), WatcherRig.Pr("Alpha", 2)]);
        string request = machine.PrFile(1, RequestWriter.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(request)!);
        File.WriteAllText(request, "{\"kept\":true}");
        TapStatus tap = new()
        {
            Root = "claude",
            Action = "review",
            HeadSha = WatcherRig.ShaA,
            At = FakeClock.DefaultNow,
        };
        machine.Rig.Status.Update(previous => previous with { Taps = previous.Taps.SetItem(RunKey, tap) });

        await machine.Poll();

        Status status = machine.Rig.Status.Current;
        PrStatus waiting = status.Prs.Single(pr => pr.Number == 1);
        Assert.Equal(tagged ? (PrWaiting.Tagged, "pi") : (PrWaiting.TagFailed, null), (waiting.Waiting, waiting.WaitingOn));
        Assert.Equal(2, Assert.Single(machine.Rig.Runner.Calls).Number);
        Assert.Equal(tap, status.Taps[RunKey]);
        Assert.False(status.Runs.ContainsKey(RunKey));
        Assert.Equal("{\"kept\":true}", File.ReadAllText(request));

        // The other machine is done, or GitHub answers again: the tap still starts its run.
        gitHub.Untag(1, Foreign);
        EndRuns(machine.Rig);
        await machine.Poll();
        ReviewPick last = machine.Rig.Runner.Calls[^1];
        Assert.Equal((1, "review"), (last.Number, last.Request));
        PrStatus started = machine.Rig.Status.Current.Prs.Single(pr => pr.Number == 1);
        Assert.Equal((null, null), (started.Waiting, started.WaitingOn));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task SettingsChangedDuringTheClaim_StartNothing_AndTheLabelComesOff()
    {
        using TagMachine machine = new(gitHub, "studio", realRunner: false);
        machine.Rig.Output([WatcherRig.Pr("Alpha", 1)]);
        machine.Calls.After = name =>
        {
            if (name == "AddLabel")
            {
                machine.Rig.Change("{\"enabled\":false}");
            }

            return Task.CompletedTask;
        };

        await machine.Poll();

        Assert.Contains("AddLabel", machine.Calls.Calls);
        Assert.Empty(machine.Rig.Runner.Calls);
        Assert.Empty(gitHub.LabelsOn(1));
    }

    // --- AC-6, AC-7: the run and its tag ---------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("over")]
    [InlineData("gone")]
    public async Task Run_IsKilled_WhenItsTagIsOverOrGone(string end)
    {
        using TagMachine machine = new(gitHub, "studio");
        int pid = await StartRun(machine);
        if (end == "over")
        {
            // The machine slept: no renewal came in between.
            machine.Advance(ReviewTag.RunTime);
        }
        else
        {
            gitHub.Untag(1, machine.Label);
            machine.Advance(ClaudeReviewRunner.TagRenewInterval);
        }

        await machine.WaitForEnd();

        Assert.False(WatcherRig.IsRunning(pid));
        Assert.Equal(RunStatus.Stopped, machine.Rig.Status.Current.Runs[RunKey].Result);
        Assert.Empty(gitHub.LabelsOn(1));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task ARunKilledForItsTag_IsRetriedOnce_ThroughANewClaim()
    {
        using TagMachine machine = new(gitHub, "studio");
        await StartRun(machine);
        await KillByUntagging(machine);
        Assert.False(machine.Rig.Status.Current.Runs[RunKey].Retried);

        await machine.Poll();
        await WaitForTimer(machine, ClaudeReviewRunner.TagRenewInterval);

        RunStatus retry = machine.Rig.Status.Current.Runs[RunKey];
        Assert.True(retry.Retried);
        Assert.Null(retry.EndedAt);
        Assert.Equal([machine.Label], gitHub.LabelsOn(1));

        await KillByUntagging(machine);
        await machine.Poll();

        RunStatus last = machine.Rig.Status.Current.Runs[RunKey];
        Assert.Equal((retry.StartedAt, RunStatus.Stopped, true), (last.StartedAt, last.Result, last.Failed));
        Assert.False(machine.Runner.IsBusy);
        Assert.Empty(gitHub.LabelsOn(1));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("claude")]
    [InlineData("lock")]
    public async Task ARefusalThatLasts_SetsNoLabel(string what)
    {
        using TagMachine machine = new(gitHub, "studio");
        string updater = Path.Combine(machine.Rig.DataFolder, UpdateLock.FolderName);
        if (what == "claude")
        {
            File.Delete(machine.Claude);
        }
        else
        {
            Directory.CreateDirectory(updater);
        }

        machine.Rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await machine.Poll();

        Assert.Empty(machine.Calls.Calls);
        Assert.Empty(machine.Rig.Status.Current.Runs);
        if (what == "claude")
        {
            Assert.Equal(StatusError.ClaudeNotFound, machine.Rig.Status.Current.LastError?.Code);
        }
        else
        {
            Assert.Equal(LockHolder.Updater, machine.Rig.Status.Current.UpdateLock);
            Directory.Delete(updater);
            await machine.Poll();
            Assert.Contains("AddLabel", machine.Calls.Calls);
        }
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task OneFailedRenewal_EndsNothing_AndTheNextOneCounts()
    {
        using TagMachine machine = new(gitHub, "studio");
        int pid = await StartRun(machine);
        int reads = 0;
        machine.Calls.Fails = name => name == "ReadLabels" && ++reads == 1;

        machine.Advance(ClaudeReviewRunner.TagRenewInterval);
        await WaitForTimer(machine, ClaudeReviewRunner.TagRetryInterval);
        machine.Advance(ClaudeReviewRunner.TagRetryInterval);
        await WaitForTimer(machine, ClaudeReviewRunner.TagRenewInterval);
        Assert.Contains(" #1 ", gitHub.Description(machine.Label), StringComparison.Ordinal);
        await WaitForTimer(machine, ClaudeReviewRunner.TagCheckInterval);
        // Half an hour after the claim, but not 25 minutes after the renewal.
        machine.Advance(ReviewTag.RunTime - Second);
        await WaitForTimer(machine, ClaudeReviewRunner.TagCheckInterval);

        Assert.True(WatcherRig.IsRunning(pid));
        FakeClaude.Release(machine.Claude);
        await machine.WaitForEnd();
        Assert.Equal(RunStatus.Ok, machine.Rig.Status.Current.Runs[RunKey].Result);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("done", false)]
    [InlineData("done", true)]
    [InlineData("failed", false)]
    [InlineData("stopped", false)]
    public async Task EveryEndOfARun_TakesOnlyTheOwnLabelOff_AfterTheProcessHasEnded(string end, bool takeOffFails)
    {
        using TagMachine machine = new(gitHub, "studio");
        int pid = await StartRun(machine);
        gitHub.Tag(1, Foreign);
        List<bool> running = [];
        machine.Calls.Before = name =>
        {
            if (name == "RemoveLabel")
            {
                running.Add(WatcherRig.IsRunning(pid));
            }

            return Task.CompletedTask;
        };
        machine.Calls.Fails = name => takeOffFails && name == "RemoveLabel";
        if (end == "stopped")
        {
            await machine.Runner.StopAsync(CancellationToken.None);
        }
        else
        {
            FakeClaude.SetExit(machine.Claude, end == "failed" ? 1 : 0);
            FakeClaude.Release(machine.Claude);
        }

        await machine.WaitForEnd();

        Assert.Equal([false], running);
        Assert.Equal(
            end switch { "done" => RunStatus.Ok, "failed" => RunStatus.Error, _ => RunStatus.Stopped },
            machine.Rig.Status.Current.Runs[RunKey].Result);
        string[] left = takeOffFails ? [Foreign, machine.Label] : [Foreign];
        Assert.Equal(left, gitHub.LabelsOn(1));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task ARunThatDoesNotStart_GivesTheLabelBack()
    {
        using TagMachine machine = new(gitHub, "studio", realRunner: false);
        machine.Rig.Runner.Result = false;
        machine.Rig.Output([WatcherRig.Pr("Alpha", 1)]);

        await machine.Poll();

        Assert.Single(machine.Rig.Runner.Calls);
        Assert.Empty(gitHub.LabelsOn(1));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task ALeftoverOwnLabel_DoesNotBlockItsMachine()
    {
        Machine machine = New("studio");
        await machine.Claim();
        Assert.Single(gitHub.LabelsOn(1));

        machine.Restart();

        Assert.NotNull((await machine.Claim()).Claim);
        Assert.Single(gitHub.LabelsOn(1));
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public void TryStart_WithoutAClaim_OrWithOneThatIsOver_StartsNoClaude()
    {
        using TagMachine machine = new(gitHub, "studio");
        ReviewPick pick = new("claude", "Alpha", 1, WatcherRig.ShaA, true, null);

        Assert.False(machine.Runner.TryStart(pick, new FakeClaim { Over = () => true }));
        Assert.False(machine.Runner.TryStart(pick, null));

        Assert.False(machine.Runner.IsBusy);
        Assert.Null(FakeClaude.StartedPid(machine.Claude));
        Assert.False(Path.Exists(Path.Combine(machine.Rig.DataFolder, ".update.lock")));
    }

    // --- AC-8: the label -------------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task TheGuid_SurvivesARestart_AndTwoMachinesWithOneNameHaveTwoLabels()
    {
        Machine first = New("studio");
        Machine second = New("studio");
        await first.Claim();
        string label = Assert.Single(gitHub.Labels());
        Assert.Matches("^prwatch: studio [0-9a-f]{8}$", label);
        await first.Held!.TakeOffAsync();
        first.Restart();
        await first.Claim();
        Assert.Equal([label], gitHub.Labels());

        TagAnswer answer = await second.Claim();

        Assert.Equal((null, PrWaiting.Tagged, "studio"), (answer.Claim, answer.Waiting, answer.Machine));
        await first.Held!.TakeOffAsync();
        Assert.NotNull((await second.Claim()).Claim);
        Assert.Equal(2, gitHub.Labels().Count);
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(first.Folder, ReviewTag.IdFileName)));
        }
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("pi", "prwatch: pi 3f2a91bc")]
    [InlineData("  my   pi ", "prwatch: my pi 3f2a91bc")]
    [InlineData("   ", "prwatch: worker 3f2a91bc")]
    [InlineData("a234567890123456789012345678901234567890", "prwatch: a2345678901234567890123456789012 3f2a91bc")]
    [InlineData("a23456789012345678901234567890 b34567890", "prwatch: a23456789012345678901234567890 b 3f2a91bc")]
    public void Label_HasTheNameAndEightDigits_AndFitsGitHub(string name, string expected)
    {
        string label = TagLabel.For(name, Guid.Parse("3f2a91bc-0000-4000-8000-000000000001"));

        Assert.Equal(expected, label);
        Assert.InRange(label.Length, 1, 50);
        Assert.InRange(TagLabel.Describe(Guid.Empty, int.MaxValue, FakeClock.DefaultNow).Length, 1, 100);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("prwatch: my pi 3f2a91bc", "my pi")]
    [InlineData("prwatch: <b>x</b>\u202e 3f2a91bc", null)]
    [InlineData("prwatch: 3f2a91bc", null)]
    [InlineData("prwatch: pi", null)]
    [InlineData("bug", null)]
    public void MachineOf_GivesOnlyANameThatMayBeShown(string label, string? expected)
    {
        Assert.Equal(expected, TagLabel.MachineOf(label));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("#1 2026-11-26T10:00:00Z", true)]
    [InlineData("#2 2026-11-26T10:00:00Z", false)]
    [InlineData("#1 26.11.2026 10:00:00", false)]
    [InlineData("", false)]
    public void RenewedAt_ReadsOnlyItsOwnFixedForm_ForThisPr(string end, bool read)
    {
        DateTimeOffset? at = TagLabel.RenewedAt("3f2a91bc-0000-4000-8000-000000000001 " + end, 1);

        Assert.Equal(read ? FakeClock.DefaultNow : null, at);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task ATimeInTheFuture_DoesNotKeepAnOldTagAlive()
    {
        gitHub.Tag(1, Foreign);
        gitHub.SetLabel(Foreign, TagLabel.Describe(Guid.NewGuid(), 1, FakeClock.DefaultNow.AddDays(1)));
        gitHub.Clock.Advance(ReviewTag.LiveTime);

        Assert.NotNull((await New("studio").Claim()).Claim);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task TheOwnLabelWithAnotherGuid_StartsNothing_AndWritesNothing()
    {
        Machine machine = New("studio");
        await machine.Claim();
        await machine.Held!.TakeOffAsync();
        string label = Assert.Single(gitHub.Labels());
        string other = TagLabel.Describe(Guid.NewGuid());
        gitHub.SetLabel(label, other);
        gitHub.Tag(1, label);
        machine.Restart();

        Assert.Equal(PrWaiting.TagFailed, (await machine.Claim()).Waiting);

        Assert.Null(machine.Held);
        Assert.Equal(["ReadLabel"], machine.Calls.Calls);
        Assert.Equal(other, gitHub.Description(label));
        Assert.Equal([label], gitHub.LabelsOn(1));
    }

    // --- helpers -----------------------------------------------------------------------------------------

    /// <summary>A round of another machine that worked for a minute.</summary>
    private void AddForeignRound()
    {
        gitHub.Tag(1, Foreign);
        gitHub.Clock.Advance(TimeSpan.FromMinutes(1));
        gitHub.Comment(1, "## Checks\n\n## Blocking\n\n## Nits\n");
        gitHub.Clock.Advance(Second);
        gitHub.Untag(1, Foreign);
        gitHub.Clock.Advance(Second);
    }

    private static void EndRuns(WatcherRig rig)
    {
        rig.Status.Update(previous => previous with
        {
            Runs = previous.Runs.ToImmutableSortedDictionary(run => run.Key,
                run => run.Value with { EndedAt = rig.Clock.GetUtcNow(), Result = RunStatus.Ok }),
        });
    }

    /// <summary>Takes the machine's label off by hand and waits until its next renewal has ended the run.</summary>
    private static async Task KillByUntagging(TagMachine machine)
    {
        machine.GitHub.Untag(1, machine.Label);
        machine.Advance(ClaudeReviewRunner.TagRenewInterval);
        await machine.WaitForEnd();
    }

    /// <summary>Starts a run whose <c>claude</c> waits, and gives its pid once its tag is looked after.</summary>
    private static async Task<int> StartRun(TagMachine machine)
    {
        FakeClaude.SetStream(machine.Claude, "#wait",
            "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"done\",\"total_cost_usd\":0.1}");
        machine.Rig.Output([WatcherRig.Pr("Alpha", 1)]);
        await machine.Poll();
        await machine.WaitForClaude();
        await WaitForTimer(machine, ClaudeReviewRunner.TagRenewInterval);
        await WaitForTimer(machine, ClaudeReviewRunner.TagCheckInterval);
        Assert.Contains(machine.Label, machine.GitHub.LabelsOn(1));
        return FakeClaude.StartedPid(machine.Claude)!.Value;
    }

    private static Task WaitForTimer(TagMachine machine, TimeSpan due)
    {
        return WatcherRig.WaitFor(() => Task.FromResult(machine.Rig.Clock.HasTimerIn(due)), "the timer of " + due);
    }

    private Machine New(string name, int clockMinutes = 0, FakeGitHub? hub = null, string? request = null)
    {
        return new Machine(hub ?? gitHub, folder, name, clockMinutes, request);
    }

    private static void Advance(TimeSpan by, Machine first, Machine second)
    {
        first.GitHub.Clock.Advance(by);
        first.Clock.Advance(by);
        second.Clock.Advance(by);
    }

    /// <summary>Time passes for GitHub and both machines, which then go as far as they can.</summary>
    private static async Task Pass(TimeSpan by, Machine first, Machine second, string what)
    {
        Advance(by, first, second);
        await first.Rest();
        await second.Rest();
        AtMostOne(first, second, what);
    }

    private static void AtMostOne(Machine first, Machine second, string what)
    {
        Assert.False(first.HasRun && second.HasRun, "both have a run: " + what);
    }

    /// <summary>One line of the table; gives how many claims were given.</summary>
    private async Task<int> PlayOut(string phase, int call, string where, int seconds, bool restarts, bool sameName,
        string what)
    {
        FakeGitHub hub = new();
        hub.Push(1);
        hub.Clock.Advance(Second);
        Machine first = New("studio", hub: hub, request: "merge");
        Machine second = New(sameName ? "studio" : "pi", hub: hub, request: "review");
        await Stop(first, second, phase, call, where, what);
        await second.Start();
        AtMostOne(first, second, what);
        await Pass(TimeSpan.FromSeconds(seconds), first, second, what);
        if (restarts)
        {
            first.Restart();
        }

        await first.GoOn();
        AtMostOne(first, second, what);
        await Pass(ReviewTag.SettleTime, first, second, what);
        // The last ones after a killed write has landed.
        foreach (Machine machine in new[] { first, second, first, second, first })
        {
            if (!machine.HasRun)
            {
                await machine.Start();
                AtMostOne(first, second, what);
            }

            await Pass(FakeGitHub.LateBy, first, second, what);
        }

        return first.Claims + second.Claims;
    }

    /// <summary>Brings <paramref name="first"/> to the given call of a phase, where it stops.</summary>
    private static async Task Stop(Machine first, Machine second, string phase, int call, string where, string what)
    {
        if (phase != "claim")
        {
            await first.Start();
            await Pass(ReviewTag.SettleTime, first, second, what);
            Assert.True(first.HasRun, what);
        }

        if (phase == "again")
        {
            // Its first worker crashed, so the label is still on the PR.
            first.Restart();
        }

        first.StopAt(call, where);
        if (phase is "claim" or "again")
        {
            await first.Start();
            if (!first.IsStopped)
            {
                await Pass(ReviewTag.SettleTime, first, second, what);
            }
        }
        else if (phase == "renew")
        {
            await Pass(ClaudeReviewRunner.TagRenewInterval, first, second, what);
            await first.Renew();
        }
        else
        {
            await first.End();
        }
    }

    /// <summary>One worker without its watcher: the claim, and a run that lasts until its claim is over or it is
    /// ended.</summary>
    private sealed class Machine
    {
        private readonly string name;

        private readonly string root;

        private int left;

        private string stopWhere = "";

        private Task work = Task.CompletedTask;

        private ReviewTag tag;

        private volatile TaskCompletionSource? held;

        private volatile ITagClaim? claim;

        public Machine(FakeGitHub gitHub, string parent, string name, int clockMinutes, string? request)
        {
            GitHub = gitHub;
            this.name = name;
            Folder = Path.Combine(parent, Guid.NewGuid().ToString("N"));
            Assert.True(PrivateFolder.MakeOrCheck(Folder));
            root = Path.Combine(parent, "root-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(root, "factory"));
            Clock = new FakeClock(gitHub.Clock.GetUtcNow().AddMinutes(clockMinutes));
            Pick = new ReviewPick("claude", "Alpha", 1, WatcherRig.ShaA, true, request, Url: WatcherRig.Url(1));
            Calls = gitHub.Machine();
            tag = new ReviewTag(Folder, Calls, Clock, name);
        }

        public FakeGitHub GitHub { get; }

        public string Folder { get; }

        public FakeClock Clock { get; private set; }

        public GitHubMachine Calls { get; private set; }

        public ReviewPick Pick { get; set; }

        public ITagClaim? Held => claim;

        public int Claims { get; private set; }

        public bool HasRun => claim is { IsOver: false };

        public bool IsStopped => held is not null;

        /// <summary>A whole claim, moving only this machine's clock and GitHub's over its wait.</summary>
        public async Task<TagAnswer> Claim()
        {
            claim = null;
            Task<TagAnswer> asked = Task.Run(() => tag.ClaimAsync(Pick, root, CancellationToken.None));
            await Until(() => asked.IsCompleted || Clock.HasTimer);
            if (!asked.IsCompleted)
            {
                GitHub.Clock.Advance(ReviewTag.SettleTime);
                Clock.Advance(ReviewTag.SettleTime);
            }

            TagAnswer answer = await asked.WaitAsync(WatcherRig.Bound);
            claim = answer.Claim;
            return answer;
        }

        /// <summary>Claims as far as it gets without time passing.</summary>
        public Task Start()
        {
            GitHubMachine calls = Calls;
            ReviewTag mine = tag;
            claim = null;
            return Do(async () =>
            {
                TagAnswer answer = await mine.ClaimAsync(Pick, root, CancellationToken.None);
                if (!calls.IsDead && answer.Claim is not null)
                {
                    claim = answer.Claim;
                    Claims++;
                }
            });
        }

        public Task Renew()
        {
            ITagClaim mine = claim!;
            return Do(async () =>
            {
                if (await mine.RenewAsync(CancellationToken.None) is TagRenewal.Gone or TagRenewal.Over)
                {
                    claim = null;
                    await mine.TakeOffAsync();
                }
            });
        }

        /// <summary>The run has ended, and its label comes off.</summary>
        public Task End()
        {
            ITagClaim mine = claim!;
            claim = null;
            return Do(mine.TakeOffAsync);
        }

        /// <summary>Goes on from its stop as far as it can.</summary>
        public Task GoOn()
        {
            TaskCompletionSource? stopped = held;
            held = null;
            stopped?.SetResult();
            return Rest();
        }

        /// <summary>The worker process is gone, with its run, and a new one is there on the same data folder.</summary>
        public void Restart()
        {
            Calls.IsDead = true;
            Calls = GitHub.Machine();
            // The dead one's timers are gone with it.
            Clock = new FakeClock(Clock.GetUtcNow());
            held = null;
            claim = null;
            work = Task.CompletedTask;
            tag = new ReviewTag(Folder, Calls, Clock, name);
        }

        /// <summary>Stops at the <paramref name="call"/>th call from now, once.</summary>
        public void StopAt(int call, string where)
        {
            left = call;
            stopWhere = where;
            Calls.Before = _ => --left == 0 && stopWhere == "before" ? Hold() : Task.CompletedTask;
            Calls.After = _ => left == 0 && stopWhere == "after" ? Hold() : Task.CompletedTask;
            Calls.LandsLate = _ => left == 0 && stopWhere == "late";
        }

        /// <summary>Waits until this machine has nothing to do without time passing or stands at its stop.</summary>
        public async Task Rest()
        {
            await Until(() => work.IsCompleted || IsStopped || Clock.HasTimer);
            if (work.IsCompleted)
            {
                await work;
            }
        }

        private Task Do(Func<Task> action)
        {
            work = Task.Run(action);
            return Rest();
        }

        private Task Hold()
        {
            TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
            held = stop;
            return stop.Task;
        }

        private static async Task Until(Func<bool> condition)
        {
            Stopwatch watch = Stopwatch.StartNew();
            while (!condition())
            {
                Assert.True(watch.Elapsed < WatcherRig.Bound, "a machine did not come to rest");
                await Task.Yield();
            }
        }
    }
}
