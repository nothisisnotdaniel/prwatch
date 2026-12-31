using System.Collections.Concurrent;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>Taps made while the worker was away (<c>docs/waiting-taps.md</c>) at the real <see cref="WorkerLink"/> and
/// <see cref="Watcher"/>, on a <see cref="WatcherRig"/> with both roots, its clock and a passkey with a real key.
/// Only the first three tests have the page server's end.</summary>
[Collection("RequestWriter")]
[UnsupportedOSPlatform("windows")]
public sealed class WaitingTapTests : IDisposable
{
    private const int PrivateFileMode = 0x180;

    private readonly WatcherRig rig = new();

    private readonly UpdateLock updateLock;

    private readonly DeviceFiles files;

    private readonly PasskeySample phone = new(CodeSample.Challenge);

    private WorkerLink link;

    /// <summary>The last byte of the next tap's <c>id</c>.</summary>
    private byte ids;

    public WaitingTapTests()
    {
        updateLock = new UpdateLock(rig.DataFolder);
        files = new DeviceFiles(rig.DataFolder, rig.Clock);
        rig.AddGame();
        TestKey.Make(rig.GameRoot, "good");
        link = NewLink();
    }

    /// <summary>A review, a consent and a merge, the last at the root that signs its request files.</summary>
    public static TheoryData<string, string, bool> Taps => new()
    {
        { RootKinds.Claude, PrActions.Review, false },
        { RootKinds.Claude, PrActions.Review, true },
        { RootKinds.Claude, PrActions.Merge, false },
        { RootKinds.Game, PrActions.Review, false },
        { RootKinds.Game, PrActions.Review, true },
        { RootKinds.Game, PrActions.Merge, false },
    };

    private static PrRequest Review => Request(RootKinds.Claude, PrActions.Review);

    private static PrRequest Merge => Request(RootKinds.Game, PrActions.Merge);

    private string UsedFile => Path.Combine(rig.DataFolder, UsedTaps.FileName);

    public void Dispose()
    {
        rig.Dispose();
    }

    // --- the whole way (AC-1) ------------------------------------------------------------------------

    /// <summary>AC-1.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AReview_AConsentAndAMerge_MadeWhileTheWorkerIsAway_EachRunOnceWhenItIsBack()
    {
        await Arrange();
        PrRequest consent = new(RootKinds.Claude, PrActions.Review, "Beta", 3, WatcherRig.ShaA, Consent: true);
        WaitingTaps page = NewPage();
        foreach (PrRequest request in new[] { Review, consent, Merge })
        {
            Assert.Null(page.Keep(null, Tap(request)));
            rig.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        rig.Clock.Advance(TimeSpan.FromHours(3));
        PageEnd worker = new(link);
        using (CancellationTokenSource gone = new())
        {
            Task sending = page.SendAsync(null, worker, gone.Token);
            await WaitForTry();
            Assert.Equal([RequestErrors.NotYet, RequestErrors.NotYet, RequestErrors.NotYet], worker.Answers);
            Assert.Empty(rig.Status.Current.Taps);

            await PollFiles();
            Assert.Empty(rig.Runner.Calls);
            rig.Clock.Advance(WaitingTaps.SendEvery);
            await WatcherRig.WaitFor(() => Task.FromResult(page.For(null)!.Value.IsEmpty), "the empty file");
            await gone.CancelAsync();
            await sending.WaitAsync(WatcherRig.Bound);
        }

        for (int run = 1; run <= 3; run++)
        {
            await PollFiles();
            Assert.Equal(run, rig.Runner.Calls.Count);
            EndRun(rig.Runner.Calls[^1]);
        }

        // Back again, with nothing left to send.
        using (CancellationTokenSource gone = new())
        {
            int before = worker.Answers.Count;
            Task sending = page.SendAsync(null, worker, gone.Token);
            await PollFiles();
            await PollFiles();
            await gone.CancelAsync();
            await sending.WaitAsync(WatcherRig.Bound);
            Assert.Equal(before, worker.Answers.Count);
        }

        Assert.Equal(
            [("Alpha", 1, PrActions.Review), ("Beta", 3, PrActions.Review), ("Kessa", 2, PrActions.Merge)],
            rig.Runner.Calls.Select(call => (call.Project, call.Number, call.Request))
                .OrderBy(call => call.Project, StringComparer.Ordinal));
        Assert.All(rig.Status.Current.Runs.Values, run => Assert.NotNull(run.EndedAt));
    }

    /// <summary>AC-1, AC-11: the worker carried the tap out and its answer got lost. The page server sends the tap
    /// again, and it doesn't count again.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ATapWhoseAnswerWasLost_StillRunsOnce()
    {
        await Arrange();
        WaitingTaps page = NewPage();
        Assert.Null(page.Keep(null, Tap(Review)));
        PageEnd worker = new(link);
        using CancellationTokenSource gone = new();
        Task sending = page.SendAsync(null, worker, gone.Token);
        await WaitForTry();
        await PollFiles();
        worker.LosesAnswers = true;
        rig.Clock.Advance(WaitingTaps.SendEvery);
        await WaitForTry();
        Assert.Equal([RequestErrors.NotYet, null], worker.Answers);
        Assert.Null(Assert.Single(page.For(null)!.Value).Error);
        await PollFiles();
        EndRun(Assert.Single(rig.Runner.Calls));

        worker.LosesAnswers = false;
        rig.Clock.Advance(WaitingTaps.SendEvery);
        await WatcherRig.WaitFor(() => Task.FromResult(page.For(null)!.Value[0].Error is not null), "the last answer");

        Assert.Equal(RequestErrors.TapUsed, page.For(null)!.Value[0].Error);
        await PollFiles();
        Assert.Single(rig.Runner.Calls);
        await gone.CancelAsync();
        await sending.WaitAsync(WatcherRig.Bound);
    }

    /// <summary>Job 1140, AC-3: a tap made while the link numbers differ waits, reaches nobody, and runs once when both
    /// fit again.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ATapMadeWhileTheLinkNumbersDiffer_RunsOnce_WhenBothFitAgain()
    {
        await Arrange();
        using PrWatchFactory page = new()
        {
            WithoutWorker = true,
            TestServices = services => services.AddSingleton<TimeProvider>(rig.Clock),
        };
        using HttpClient client = page.CreateTokenClient();
        PageEnd worker = new(link) { BeforeAnswer = () => rig.Clock.Advance(TimeSpan.FromMilliseconds(1)) };
        await using (WorkerSession first = await WorkerSession.StartAsync(page, worker, rig.Clock, LinkProtocol.Number))
        {
            await WaitForStatus(client, HttpStatusCode.OK);
        }

        await WaitForStatus(client, HttpStatusCode.ServiceUnavailable);
        await using (WorkerSession other =
            await WorkerSession.StartAsync(page, worker, rig.Clock, LinkProtocol.Number + 1, connects: false))
        {
            await WatcherRig.WaitFor(() => Task.FromResult(other.Log.Lines.Any(
                line => line.Contains(RemoteCommands.PageOlderText, StringComparison.Ordinal))), "the refusal");
            using StringContent body = new(Encoding.UTF8.GetString(Tap(Review).Write()), Encoding.UTF8,
                "application/json");
            using HttpResponseMessage kept = await client.PostAsync(PrWatchApp.ReviewRoute, body);
            Assert.True(kept.StatusCode == HttpStatusCode.Accepted, await kept.Content.ReadAsStringAsync());

            await WatcherRig.WaitFor(
                () => Task.FromResult(rig.Clock.HasTimerIn(PageConnection.RetryDelay)), "the wait before the next try");
            rig.Clock.Advance(TimeSpan.FromHours(1));
            DateTimeOffset now = rig.Clock.GetUtcNow();
            await WatcherRig.WaitFor(async () => (DateTimeOffset?)JsonNode.Parse(
                await client.GetStringAsync(PrWatchApp.ConnectionRoute))!["olderPageAt"] == now, "the next refusal");

            Assert.Empty(worker.Answers);
            Assert.Empty(rig.Status.Current.Taps);
            Assert.False(File.Exists(RequestFile(Review)));
            Assert.Equal("waiting", (string?)Assert.Single(JsonNode.Parse(
                await client.GetStringAsync(PrWatchApp.WaitingTapsRoute))!["taps"]!.AsArray())!["state"]);
        }

        await using (WorkerSession again =
            await WorkerSession.StartAsync(page, worker, rig.Clock, LinkProtocol.Number))
        {
            // The answer to the tap has as much time as there is between two tries. Only the next try is due that long
            // after the answer.
            await WatcherRig.WaitFor(() => Task.FromResult(
                !worker.Answers.IsEmpty && rig.Clock.HasTimerIn(WaitingTaps.SendEvery)), "the next try");
            Assert.Equal([RequestErrors.NotYet], worker.Answers);
            await PollFiles();
            rig.Clock.Advance(WaitingTaps.SendEvery);
            await WatcherRig.WaitFor(async () =>
                await client.GetStringAsync(PrWatchApp.WaitingTapsRoute) == "{\"taps\":[]}", "the end of the tap");
            Assert.Equal([RequestErrors.NotYet, null], worker.Answers);
            Assert.True(File.Exists(RequestFile(Review)));
            Assert.Single(rig.Status.Current.Taps);
        }

        await WaitForStatus(client, HttpStatusCode.ServiceUnavailable);
        await using (WorkerSession last = await WorkerSession.StartAsync(page, worker, rig.Clock, LinkProtocol.Number))
        {
            await WaitForStatus(client, HttpStatusCode.OK);
            Assert.Equal(2, worker.Answers.Count);
            await PollFiles();
            EndRun(Assert.Single(rig.Runner.Calls));
            await PollFiles();
            Assert.Single(rig.Runner.Calls);
        }
    }

    // --- one tap at the worker (AC-5) ----------------------------------------------------------------

    /// <summary>AC-5, steps 5 and 7: with the clock of the worker, and signed where a live tap is.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [MemberData(nameof(Taps))]
    public async Task AWaitingTap_IsCarriedOutAsALiveOne_AfterAPollThatBeganAfterItCame(string root, string action,
        bool consent)
    {
        await Arrange();
        PrRequest request = Request(root, action, consent);
        TapBody tap = Tap(request);
        rig.Clock.Advance(TimeSpan.FromHours(23));
        await AssertRefused(RequestErrors.NotYet, tap);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();

        RequestAnswer answer = await Send(tap);

        Assert.Null(answer.Error);
        Assert.Equal(request, answer.Accepted);
        TapStatus stored = Assert.Single(rig.Status.Current.Taps).Value;
        Assert.Equal((action, WatcherRig.ShaA, rig.Clock.GetUtcNow()), (stored.Action, stored.HeadSha, stored.At));
        JsonNode file = JsonNode.Parse(File.ReadAllBytes(RequestFile(request)))!;
        Assert.Equal((action, consent), ((string)file["action"]!, (bool)file["consent"]!));
        bool signed = root == RootKinds.Game && (consent || action == PrActions.Merge);
        Assert.Equal(signed, file["mac"] is not null);
        await AssertRefused(RequestErrors.TapUsed, tap);
    }

    /// <summary>AC-5, step 1.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("{\"id\":\"ID\"}")]
    [InlineData("{\"tappedAt\":\"2026-11-26T10:00:00.000Z\"}")]
    [InlineData("{\"id\":\"ID\",\"tappedAt\":\"2026-11-26T10:00:00.000Z\",\"more\":\"x\"}")]
    [InlineData("{\"id\":\"ID\",\"id\":\"ID\",\"tappedAt\":\"2026-11-26T10:00:00.000Z\"}")]
    [InlineData("{\"id\":\"AAAA\",\"tappedAt\":\"2026-11-26T10:00:00.000Z\"}")]
    [InlineData("{\"id\":7,\"tappedAt\":\"2026-11-26T10:00:00.000Z\"}")]
    [InlineData("{\"id\":\"ID\",\"tappedAt\":\"2026-11-26T10:00:00Z\"}")]
    [InlineData("{\"id\":\"ID\",\"tappedAt\":\"2026-11-26T10:00:00.000+00:00\"}")]
    [InlineData("{\"id\":\"ID\",\"tappedAt\":\"2026-11-26 10:00:00.000Z\"}")]
    [InlineData("{\"id\":\"ID\",\"tappedAt\":1795687200000}")]
    public async Task AWrongForm_IsInvalid(string waiting)
    {
        await Arrange();
        string id = NewMark().Id;
        string body = Encoding.UTF8.GetString(Tap(Review).Write());
        string mark = body[body.IndexOf("\"waiting\":", StringComparison.Ordinal)..];

        await AssertRefused(RequestErrors.Invalid, PrActions.Review, body.Replace(mark,
            "\"waiting\":" + waiting.Replace("ID", id, StringComparison.Ordinal) + "}", StringComparison.Ordinal));

        Assert.False(File.Exists(UsedFile));
    }

    /// <summary>AC-5, step 1, and AC-10: a Cancel never waits.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ACancelWithWaiting_IsInvalid()
    {
        await Arrange();

        await AssertRefused(RequestErrors.Invalid, Tap(Request(RootKinds.Claude, PrActions.Cancel)));
    }

    /// <summary>AC-2, AC-5, step 2: every signed value, and it is checked before anything that would be
    /// saved.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("root")]
    [InlineData("project")]
    [InlineData("number")]
    [InlineData("commit")]
    [InlineData("action")]
    [InlineData("consent")]
    [InlineData("time")]
    [InlineData("id")]
    [InlineData("id and challenge")]
    [InlineData("challenge")]
    [InlineData("machine")]
    [InlineData("signature")]
    [InlineData("another device")]
    public async Task AChangedSignedValue_IsRefused(string value)
    {
        await Arrange();
        TapBody good = Tap(Review);
        WaitingMark other = NewMark();
        TapBody changed = value switch
        {
            "root" => good with { Request = Review with { Root = RootKinds.Game } },
            "project" => good with { Request = Review with { Project = "Beta" } },
            "number" => good with { Request = Review with { Number = 2 } },
            "commit" => good with { Request = Review with { HeadSha = WatcherRig.ShaB } },
            "action" => good with { Request = Review with { Action = PrActions.Merge } },
            "consent" => good with { Request = Review with { Consent = true } },
            "time" => good with
            {
                Waiting = good.Waiting! with { TappedAt = good.Waiting.TappedAt + TimeSpan.FromMilliseconds(1) },
            },
            "id" => good with { Waiting = good.Waiting! with { Id = other.Id } },
            "id and challenge" => good with
            {
                Waiting = good.Waiting! with { Id = other.Id },
                FaceId = good.FaceId! with { Challenge = other.Id },
            },
            "challenge" => good with { FaceId = good.FaceId! with { Challenge = other.Id } },
            "machine" => Tap(Review, machine: Guid.NewGuid()),
            "signature" => good with { FaceId = good.FaceId! with { Signature = Tap(Review).FaceId!.Signature } },
            _ => Tap(Review, by: new PasskeySample(CodeSample.Challenge)),
        };

        await AssertRefused(RequestErrors.FaceIdRefused, changed);

        Assert.False(File.Exists(UsedFile));
        Assert.Null(await Run(good));
    }

    /// <summary>AC-5, step 2: needed exactly when a live tap needs one.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task WithoutASignature_ATapCountsOnlyBeforeADeviceIsRegistered_AndFromThisMachine()
    {
        await Poll();
        TapBody tap = new() { Request = Review, Waiting = NewMark() };
        await AssertRefused(RequestErrors.NoAddress, tap, TapOrigin.Remote);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        Assert.Null((await Send(tap)).Error);

        SaveSetup();
        await AssertRefused(RequestErrors.FaceIdRequired, tap with { Waiting = NewMark() });
    }

    /// <summary>AC-5, step 2: the devices at the moment when the tap comes.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ADeviceThatWasRemovedSinceTheTap_DoesNotCount()
    {
        await Arrange();
        TapBody tap = Tap(Review);
        Assert.True(files.SaveList(
            [new PasskeySample(CodeSample.Challenge, "iPad").Device(rig.Clock.GetUtcNow())]));

        await AssertRefused(RequestErrors.FaceIdRefused, tap);
    }

    /// <summary>AC-5, step 4: at 24 hours to the millisecond.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ATap_CountsUntilJustBeforeItIs24HoursOld()
    {
        await Arrange();
        TapBody last = Tap(Review);
        TapBody late = Tap(Merge);
        await AssertRefused(RequestErrors.NotYet, last);
        await AssertRefused(RequestErrors.NotYet, late);
        await Poll();
        rig.Clock.Advance(WaitingMark.Lifetime - TimeSpan.FromMilliseconds(1));
        Assert.Null((await Send(last)).Error);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));

        await AssertRefused(RequestErrors.TapExpired, late);
        await AssertRefused(RequestErrors.TapUsed, late);
    }

    /// <summary>AC-5, step 4: five minutes ahead to the millisecond.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ATapMoreThanFiveMinutesAheadOfTheWorkersClock_IsRefusedForGood()
    {
        await Arrange();
        DateTimeOffset now = rig.Clock.GetUtcNow();
        TapBody ahead = Tap(Review, now + WaitingMark.MaxClockGap + TimeSpan.FromMilliseconds(1));

        await AssertRefused(RequestErrors.NotYet, Tap(Review, now + WaitingMark.MaxClockGap));
        await AssertRefused(RequestErrors.TapClock, ahead);

        rig.Clock.Advance(TimeSpan.FromMinutes(1));
        await AssertRefused(RequestErrors.TapUsed, ahead);
    }

    /// <summary>AC-5, step 5: the poll that ran when the tap came may have read the pull request before.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task APollThatBeganBeforeTheTapCame_IsNotEnough()
    {
        await Arrange();
        FakeJobPy.Hold(rig.Root);
        Task polling = rig.Poll();
        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Started(rig.Root)), "the poll");
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        FakeJobPy.Release(rig.Root);
        await polling.WaitAsync(WatcherRig.Bound);
        FakeJobPy.Unhold(rig.Root);

        await AssertRefused(RequestErrors.NotYet, tap);

        await Poll();
        Assert.Null((await Send(tap)).Error);
    }

    /// <summary>AC-5, step 5: a failed poll, or one of the other root only, leaves the tap waiting.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AFailedPollOfTheTapsRoot_LeavesItWaiting()
    {
        await Arrange();
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        FakeJobPy.SetExit(rig.Root, 1);
        await rig.Poll();
        Assert.Equal([RootKinds.Claude], rig.Status.Current.RootErrors.Keys);

        await AssertRefused(RequestErrors.NotYet, tap);

        FakeJobPy.SetExit(rig.Root, 0);
        await Poll();
        Assert.Null((await Send(tap)).Error);
    }

    /// <summary>AC-5, step 5: the first receipt asks for a poll, but only while PRWatch is on.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ATapThatCame_BringsAPollWhilePrWatchIsOn_AndWaitsWhileItIsOff()
    {
        await Arrange();
        rig.Change("{\"enabled\":false}");
        await rig.Watcher.StartAsync(CancellationToken.None);
        try
        {
            TapBody whileOff = Tap(Merge);
            await AssertRefused(RequestErrors.NotYet, whileOff);
            Assert.Single(rig.Calls());
            rig.Change("{\"enabled\":true}");
            await WaitForAnswer(whileOff);
            int calls = rig.Calls().Count;

            // The clock stands still, so no poll is due.
            TapBody whileOn = Tap(Review);
            Assert.Equal(RequestErrors.NotYet, (await Send(whileOn)).Error);
            await WaitForAnswer(whileOn);
            Assert.True(rig.Calls().Count > calls);
        }
        finally
        {
            await rig.Watcher.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>AC-5, step 6: what the user did last wins, also a Cancel.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(PrActions.Cancel)]
    [InlineData(PrActions.Merge)]
    public async Task ALaterLiveTap_ReplacesAWaitingOne(string later)
    {
        await Arrange();
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Null((await SendLive(Request(RootKinds.Claude, later))).Error);

        await AssertRefused(RequestErrors.TapReplaced, tap);
        await AssertRefused(RequestErrors.TapUsed, tap);
    }

    /// <summary>AC-5, step 6: the live tap comes between the check and the file.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ALiveTapWhileAWaitingOneIsJudged_Wins()
    {
        await Arrange();
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        rig.Clock.Advance(TimeSpan.FromSeconds(1));
        link.BeforeStore = () =>
        {
            link.BeforeStore = null;
            Assert.Null(SendLive(Request(RootKinds.Claude, PrActions.Merge)).GetAwaiter().GetResult().Error);
        };

        Assert.Equal(RequestErrors.TapReplaced, (await Send(tap)).Error);

        Assert.Equal(PrActions.Merge, Assert.Single(rig.Status.Current.Taps).Value.Action);
        Assert.Equal(PrActions.Merge, (string?)JsonNode.Parse(File.ReadAllBytes(RequestFile(Review)))!["action"]);
    }

    /// <summary>AC-5, step 6: with a device whose clock runs ahead, the worker's own order decides, before the fresh
    /// poll, after it, and between the check and the file.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("before the poll")]
    [InlineData("after the poll")]
    [InlineData("before the file")]
    public async Task ACancelAfterTheReceipt_Wins_AlsoWhenTheTapsTimeIsAhead(string when)
    {
        await Arrange();
        TapBody tap = Tap(Review, rig.Clock.GetUtcNow() + TimeSpan.FromMinutes(4));
        await AssertRefused(RequestErrors.NotYet, tap);
        if (when == "before the poll")
        {
            Cancel();
        }

        await Poll();
        if (when == "after the poll")
        {
            Cancel();
        }
        else if (when == "before the file")
        {
            link.BeforeStore = () =>
            {
                link.BeforeStore = null;
                Cancel();
            };
        }

        Assert.Equal(RequestErrors.TapReplaced, (await Send(tap)).Error);

        TapStatus last = Assert.Single(rig.Status.Current.Taps).Value;
        Assert.Equal(PrActions.Cancel, last.Action);
        Assert.True(last.At < tap.Waiting!.TappedAt);
        Assert.Equal(PrActions.Cancel, (string?)JsonNode.Parse(File.ReadAllBytes(RequestFile(Review)))!["action"]);
        await AssertRefused(RequestErrors.TapUsed, tap);

        void Cancel()
        {
            Assert.Null(SendLive(Request(RootKinds.Claude, PrActions.Cancel)).GetAwaiter().GetResult().Error);
        }
    }

    /// <summary>AC-5, step 6: an earlier tap doesn't replace a later one.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AnEarlierTap_DoesNotReplaceAWaitingOne()
    {
        await Arrange();
        Assert.Null((await SendLive(Request(RootKinds.Claude, PrActions.Merge))).Error);
        rig.Clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Null(await Run(Tap(Review)));

        Assert.Equal(PrActions.Review, Assert.Single(rig.Status.Current.Taps).Value.Action);
    }

    /// <summary>AC-2, AC-5, step 7, AC-6: each is final.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("gone", RequestErrors.UnknownPr)]
    [InlineData("new commit", RequestErrors.Stale)]
    [InlineData("other base", RequestErrors.BaseRefused)]
    [InlineData("short", RequestErrors.KeyInvalid)]
    [InlineData("key 0644", RequestErrors.KeyNotPrivate)]
    public async Task WhatChangedSinceTheTap_IsSeenByTheWorker_AndTheTapStaysDead(string change, string error)
    {
        await Arrange();
        TapBody tap = Tap(Merge);
        await AssertRefused(RequestErrors.NotYet, tap);
        bool isKey = error is RequestErrors.KeyInvalid or RequestErrors.KeyNotPrivate;
        if (isKey)
        {
            Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
            TestKey.Make(rig.GameRoot, change);
        }

        JsonObject pr = WatcherRig.Pr("Kessa", 2, change == "new commit" ? WatcherRig.ShaB : WatcherRig.ShaA,
            trusted: false);
        if (change == "other base")
        {
            pr["base"] = "elsewhere";
        }

        rig.GameOutput(change == "gone" ? [] : [pr]);
        await rig.Poll();
        await AssertRefused(error, tap);

        // Everything is again as it was when the user tapped.
        if (isKey)
        {
            Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
            TestKey.Make(rig.GameRoot, "good");
        }

        await Poll();
        Assert.Equal(WatcherRig.ShaA, rig.Status.Current.Prs.Single(item => item.Project == "Kessa").HeadSha);
        await AssertRefused(RequestErrors.TapUsed, tap);
    }

    /// <summary>AC-5: where several codes fit, the first one is the answer.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task TheFirstCodeThatFits_IsTheAnswer()
    {
        await Arrange();
        TapBody tap = Tap(Review);
        Assert.Null(await Run(tap));
        rig.Clock.Advance(TimeSpan.FromDays(1));
        rig.Output([]);
        await rig.Poll();

        await AssertRefused(RequestErrors.Invalid, tap with { Request = Review with { Project = "NotAProject" } });
        await AssertRefused(RequestErrors.FaceIdRefused, tap with { Request = Review with { Number = 2 } });
        await AssertRefused(RequestErrors.TapUsed, tap);
        TapBody old = Tap(Review, rig.Clock.GetUtcNow() - WaitingMark.Lifetime);
        await AssertRefused(RequestErrors.TapExpired, old);
        TapBody gone = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, gone);
        await rig.Poll();
        await AssertRefused(RequestErrors.UnknownPr, gone);
    }

    // --- each tap once (AC-2, AC-6) ------------------------------------------------------------------

    /// <summary>AC-6: also a worker that dies between the two never runs a tap twice.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task TheTapIsSavedAsUsed_BeforeTheRequestFileIsWritten()
    {
        await Arrange();
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        Assert.False(File.Exists(UsedFile));
        await Poll();
        link.BeforeStore = () =>
        {
            Assert.Equal([tap.Waiting!.Id], UsedIds());
            Assert.False(File.Exists(RequestFile(Review)));
            throw new IOException("the worker dies here");
        };
        await Assert.ThrowsAsync<IOException>(() => Send(tap));

        Restart();
        await Poll();

        await AssertRefused(RequestErrors.TapUsed, tap);
        await Poll();
        Assert.Empty(rig.Runner.Calls);
    }

    /// <summary>AC-6: after a restart the tap still counts at most once, and it needs a new poll first.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ARestartOfTheWorker_ForgetsNoUsedTap()
    {
        await Arrange();
        TapBody used = Tap(Review);
        TapBody waits = Tap(Merge);
        Assert.Null(await Run(used));
        await AssertRefused(RequestErrors.NotYet, waits);
        Assert.Equal(PrivateFileMode, RemoteSamples.Mode(UsedFile));

        Restart();

        await AssertRefused(RequestErrors.TapUsed, used);
        await AssertRefused(RequestErrors.NotYet, waits);
        await Poll();
        Assert.Null((await Send(waits)).Error);
    }

    /// <summary>AC-6: a file that can't be read lets nothing count, and stays as it is.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("broken")]
    [InlineData("link")]
    [InlineData("dangling link")]
    [InlineData("fifo")]
    [InlineData("folder")]
    [InlineData("wrong mode")]
    public async Task AnUnreadableListOfUsedTaps_LetsNoTapCount(string how)
    {
        await Arrange();
        Assert.Null(await Run(Tap(Merge)));
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        RemoteSamples.Spoil(rig.DataFolder, UsedTaps.FileName, how);

        await AssertRefused(RequestErrors.UsedTapsUnusable, tap);
        await AssertRefused(RequestErrors.UsedTapsUnusable, tap);

        Assert.Equal(how == "folder", Directory.Exists(UsedFile));
        if (how == "broken")
        {
            Assert.Equal("{", File.ReadAllText(UsedFile));
        }
    }

    /// <summary>AC-6: content that is JSON but no list of used taps.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"taps\":null}")]
    [InlineData("{\"taps\":[null]}")]
    [InlineData("{\"taps\":[{\"id\":\"AAAA\",\"tappedAt\":\"2026-11-26T10:00:00+00:00\"}]}")]
    public async Task AnInvalidListOfUsedTaps_LetsNoTapCount(string content)
    {
        await Arrange();
        Assert.True(PrivateFolder.Replace(rig.DataFolder, UsedTaps.FileName, Encoding.UTF8.GetBytes(content)));

        await AssertRefused(RequestErrors.UsedTapsUnusable, Tap(Review));

        Assert.Equal(content, File.ReadAllText(UsedFile));
    }

    /// <summary>AC-6: no entry is there yet, and none can be made.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AListOfUsedTapsThatCannotBeSaved_LetsNoTapCount()
    {
        string folder = Path.Combine(rig.Folder, "used");
        Assert.True(PrivateFolder.MakeOrCheck(folder));
        link = NewLink(folder);
        await Arrange();
        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        Directory.Delete(folder, recursive: true);

        await AssertRefused(RequestErrors.UsedTapsUnusable, tap);

        Assert.True(PrivateFolder.MakeOrCheck(folder));
        Assert.Null((await Send(tap)).Error);
    }

    /// <summary>AC-6: 48 hours after the tap its entry makes room.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task AFullListOfUsedTaps_LetsNoTapCount_UntilTheOldOnesGo()
    {
        await Arrange();
        DateTimeOffset at = rig.Clock.GetUtcNow();
        UsedTaps used = new(rig.DataFolder, rig.Clock);
        JsonArray entries = [];
        for (int i = 0; i < UsedTaps.MaxEntries - 1; i++)
        {
            entries.Add(new JsonObject { ["id"] = PasskeyRules.Text(Bytes(i + 1000)), ["tappedAt"] = at });
        }

        Assert.True(PrivateFolder.Replace(rig.DataFolder, UsedTaps.FileName,
            Encoding.UTF8.GetBytes(new JsonObject { ["taps"] = entries }.ToJsonString())));
        Assert.Null(used.Take(NewMark(at)));
        rig.Clock.Advance(UsedTaps.Kept);

        TapBody tap = Tap(Review);
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        await AssertRefused(RequestErrors.UsedTapsUnusable, tap);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Null(await Run(tap));
        Assert.Equal([tap.Waiting!.Id], UsedIds());
    }

    // --- live taps (AC-7) ----------------------------------------------------------------------------

    /// <summary>AC-7: the two kinds of signature are for different texts.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ASignatureOfOneKind_IsRefusedAsTheOther()
    {
        await Arrange();
        TapChallenge open = await Challenge();
        WaitingMark mark = NewMark();
        byte[] live = PasskeyRules.TapHash(Review, open.Machine, open.Challenge);
        byte[] waiting = PasskeyRules.WaitingTapHash(Review, open.Machine, mark);

        await AssertRefused(RequestErrors.FaceIdRefused, new TapBody
        {
            Request = Review,
            Waiting = mark with { Id = open.Challenge },
            FaceId = Read(phone.FaceId(open.Challenge, live)),
        });
        await AssertRefused(RequestErrors.FaceIdExpired, new TapBody
        {
            Request = Review, FaceId = Read(phone.FaceId(mark.Id, waiting)),
        });
        await AssertRefused(RequestErrors.FaceIdRefused, new TapBody
        {
            Request = Review, FaceId = Read(phone.FaceId(open.Challenge, waiting)),
        });
        Assert.False(File.Exists(UsedFile));
    }

    /// <summary>AC-7: a live tap needs no new poll and leaves no entry, whatever is wrong with the list.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ALiveTap_DoesNotLookAtTheUsedTaps()
    {
        await Arrange();
        Assert.True(PrivateFolder.Replace(rig.DataFolder, UsedTaps.FileName, "{"u8.ToArray()));

        Assert.Null((await SendLive(Merge)).Error);

        Assert.Equal("{", File.ReadAllText(UsedFile));
    }

    // --- the text that is signed ---------------------------------------------------------------------

    /// <summary>The vector that <c>WaitingTapWebAppTests</c> has for <c>app.js</c>.</summary>
    [Fact]
    public void TheHashOfAWaitingTap_IsTheOneThePageSigns()
    {
        PrRequest request = new(RootKinds.Claude, PrActions.Merge, "Anvil", 7, TapSample.Head, Consent: false);
        WaitingMark mark = new()
        {
            Id = WaitingSample.Id,
            TappedAt = WaitingMark.Time(WaitingSample.TappedAt)!.Value,
        };

        Assert.Equal(WaitingSample.MergeHash,
            PasskeyRules.Text(PasskeyRules.WaitingTapHash(request, new Guid(TapSample.Machine), mark)));
    }

    // --- helpers -------------------------------------------------------------------------------------

    private static PrRequest Request(string root, string action, bool consent = false)
    {
        return root == RootKinds.Game
            ? new PrRequest(root, action, "Kessa", 2, WatcherRig.ShaA, consent)
            : new PrRequest(root, action, "Alpha", 1, WatcherRig.ShaA, consent);
    }

    private static byte[] Bytes(int number)
    {
        byte[] bytes = new byte[32];
        BitConverter.TryWriteBytes(bytes, number);
        return bytes;
    }

    private static TapFaceId Read(JsonObject faceId)
    {
        return TapBody.ReadFaceId(JsonSerializer.SerializeToElement(faceId))!;
    }

    /// <param name="usedFolder">The folder of the used taps, when it isn't the data folder.</param>
    private WorkerLink NewLink(string? usedFolder = null)
    {
        return new WorkerLink(rig.Settings, rig.Status, rig.Ledger, updateLock, rig.Watcher, rig.Clock,
            new DeviceRequests(rig.DataFolder, "mac", rig.Clock, DeviceRandom.Secure),
            new UsedTaps(usedFolder ?? rig.DataFolder, rig.Clock));
    }

    private void Restart()
    {
        rig.Open();
        link = NewLink();
    }

    /// <summary>The page server's end, with its own data folder.</summary>
    private WaitingTaps NewPage()
    {
        string folder = Path.Combine(rig.Folder, "page");
        Assert.True(PrivateFolder.MakeOrCheck(folder));
        return new WaitingTaps(new WaitingTapsFile(folder), rig.Clock);
    }

    /// <summary>Both roots' pull requests, the address and the registered phone.</summary>
    private async Task Arrange()
    {
        await Poll();
        SaveSetup();
    }

    private void SaveSetup()
    {
        Assert.True(files.SaveAddress(PageAddress.Read(PasskeySample.Address)!));
        Assert.True(files.SaveList([phone.Device(rig.Clock.GetUtcNow())]));
    }

    private async Task Poll()
    {
        rig.Output([WatcherRig.Pr("Alpha", 1, trusted: false)]);
        rig.GameOutput([WatcherRig.Pr("Kessa", 2, trusted: false)]);
        await rig.Poll();
        Assert.Equal(2, rig.Status.Current.Prs.Count);
    }

    /// <summary>Polls as the factory answers: each pull request with the action of its request file, and with a
    /// finished round once it ran.</summary>
    private async Task PollFiles()
    {
        rig.Output([Factory(Review), Factory(Review with { Project = "Beta", Number = 3 })]);
        rig.GameOutput([Factory(Merge)]);
        await rig.Poll();
        Assert.Equal(3, rig.Status.Current.Prs.Count);
    }

    private JsonObject Factory(PrRequest of)
    {
        string file = RequestFile(of);
        bool ran = rig.Runner.Calls.Any(call => call.Project == of.Project);
        return WatcherRig.Pr(of.Project, of.Number, trusted: false,
            request: File.Exists(file) ? (string?)JsonNode.Parse(File.ReadAllBytes(file))!["action"] : null,
            round: ran ? WatcherRig.Round(1, WatcherRig.ShaA, current: true, clean: true, commented: true) : null);
    }

    /// <summary>Ends a run as the factory and the runner do: the request file is taken and the run has its
    /// end.</summary>
    private void EndRun(ReviewPick run)
    {
        string root = run.Root == RootKinds.Game ? rig.GameRoot : rig.Root;
        File.Delete(Path.Combine(root, "factory", "prs", run.Project + "-" + run.Number, RequestWriter.FileName));
        string key = PrRules.RunKey(run.Root, run.Project, run.Number);
        rig.Status.Update(previous => previous with
        {
            Runs = previous.Runs.SetItem(key, previous.Runs[key] with
            {
                EndedAt = rig.Clock.GetUtcNow(), ExitCode = 0, Result = RunStatus.Ok,
            }),
        });
    }

    private WaitingMark NewMark(DateTimeOffset? at = null)
    {
        ids++;
        return new WaitingMark { Id = PasskeyRules.Text(Bytes(ids)), TappedAt = at ?? rig.Clock.GetUtcNow() };
    }

    /// <summary>A waiting tap of now that is signed as the page has it signed.</summary>
    private TapBody Tap(PrRequest request, DateTimeOffset? at = null, Guid? machine = null, PasskeySample? by = null)
    {
        WaitingMark mark = NewMark(at);
        return new TapBody
        {
            Request = request,
            Waiting = mark,
            FaceId = Read((by ?? phone).FaceId(mark.Id,
                PasskeyRules.WaitingTapHash(request, machine ?? Machine(), mark))),
        };
    }

    private Guid Machine()
    {
        return link.GetStateAsync().GetAwaiter().GetResult().WaitingSetup!.Machine;
    }

    private async Task<TapChallenge> Challenge()
    {
        DeviceAnswer answer = await link.RegisterDeviceAsync(
            new DeviceCommand { Action = DeviceCommand.Tap, Body = [] });
        Assert.Null(answer.Error);
        return answer.Tap!;
    }

    private async Task<RequestAnswer> SendLive(PrRequest request)
    {
        TapChallenge open = await Challenge();
        return await Send(new TapBody
        {
            Request = request,
            FaceId = Read(phone.FaceId(open.Challenge,
                PasskeyRules.TapHash(request, open.Machine, open.Challenge))),
        });
    }

    private Task<RequestAnswer> Send(TapBody tap, TapOrigin origin = TapOrigin.Local)
    {
        return link.SubmitRequestAsync(
            new RequestCommand { Action = tap.Request.Action, Body = tap.Write() }, origin);
    }

    /// <summary>Sends a tap, polls and sends it again; gives the last answer's code.</summary>
    private async Task<string?> Run(TapBody tap)
    {
        await AssertRefused(RequestErrors.NotYet, tap);
        await Poll();
        return (await Send(tap)).Error;
    }

    private Task AssertRefused(string code, TapBody tap, TapOrigin origin = TapOrigin.Local)
    {
        return AssertRefused(code, tap.Request.Action, Encoding.UTF8.GetString(tap.Write()), origin);
    }

    /// <summary>Refused with this code, and no request file, no part of the status and no run came or
    /// changed.</summary>
    private async Task AssertRefused(string code, string action, string body, TapOrigin origin = TapOrigin.Local)
    {
        string before = Effects();

        RequestAnswer answer = await link.SubmitRequestAsync(
            new RequestCommand { Action = action, Body = Encoding.UTF8.GetBytes(body) }, origin);

        Assert.Equal(code, answer.Error);
        Assert.Null(answer.Accepted);
        Assert.Equal(before, Effects());
    }

    private string Effects()
    {
        IEnumerable<string> requests = new[] { rig.Root, rig.GameRoot }
            .Select(root => Path.Combine(root, "factory", "prs"))
            .Where(Directory.Exists)
            .SelectMany(prs => Directory.EnumerateFiles(prs, "*", SearchOption.AllDirectories))
            .Order(StringComparer.Ordinal)
            .Select(file => file + " " + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))));
        return string.Join('\n', requests) + "\n" + rig.Runner.Calls.Count + "\n"
            + JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions);
    }

    /// <summary>Waits until the watcher's own poll lets <paramref name="tap"/> count.</summary>
    private Task WaitForAnswer(TapBody tap)
    {
        return WatcherRig.WaitFor(async () =>
        {
            RequestAnswer answer = await Send(tap);
            Assert.True(answer.Error is null or RequestErrors.NotYet, answer.Error);
            return answer.Error is null;
        }, "the poll that the tap asked for");
    }

    /// <summary>Waits until the page server sent what waits and set the time of its next try.</summary>
    private Task WaitForTry()
    {
        return WatcherRig.WaitFor(() => Task.FromResult(rig.Clock.HasTimerIn(WaitingTaps.SendEvery)), "the next try");
    }

    private IEnumerable<string> UsedIds()
    {
        return JsonNode.Parse(File.ReadAllBytes(UsedFile))!["taps"]!.AsArray().Select(entry => (string)entry!["id"]!);
    }

    private string RequestFile(PrRequest request)
    {
        return Path.Combine(request.Root == RootKinds.Game ? rig.GameRoot : rig.Root, "factory", "prs",
            request.Project + "-" + request.Number, RequestWriter.FileName);
    }

    /// <summary>Waits until the page server has a worker, or has none.</summary>
    private static Task WaitForStatus(HttpClient client, HttpStatusCode status)
    {
        return WatcherRig.WaitFor(async () =>
        {
            using HttpResponseMessage response = await client.GetAsync(PrWatchApp.StatusRoute);
            return response.StatusCode == status;
        }, "the status " + status);
    }

    /// <summary>The worker program's own end of the connection to a page server in memory, from its start to its
    /// end.</summary>
    private sealed class WorkerSession : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();

        private readonly PageConnection connection;

        private Task running = Task.CompletedTask;

        private WorkerSession(PrWatchFactory page, IWorkerLink worker, FakeClock clock, int number)
        {
            connection = new PageConnection(() => worker, page.TokenFile, DevOptions.DefaultPort, clock,
                Log.CreateLogger(""))
            {
                Number = number,
                Open = (_, token, sent, _) => LinkTries.OpenAsync(page.Server, LinkTries.Loopback, LinkProtocol.Route,
                    sent, headers => headers.Authorization = "Bearer " + token),
            };
        }

        public RequestTests.CapturingLog Log { get; } = new();

        /// <summary>Starts a worker. When it <paramref name="connects"/>, the place of the one before may still be
        /// taken: its tries go on until it has it.</summary>
        public static async Task<WorkerSession> StartAsync(PrWatchFactory page, IWorkerLink worker, FakeClock clock,
            int number, bool connects = true)
        {
            WorkerSession session = new(page, worker, clock, number);
            Task connecting = session.connection.ConnectAsync(session.stop.Token);
            session.running = connecting;
            if (connects)
            {
                await WatcherRig.WaitFor(() =>
                {
                    if (!connecting.IsCompleted && clock.HasTimerIn(PageConnection.RetryDelay))
                    {
                        clock.Advance(PageConnection.RetryDelay);
                    }

                    return Task.FromResult(connecting.IsCompleted);
                }, "the connection");
                await connecting;
                session.running = session.connection.ServeAsync(session.stop.Token);
            }

            return session;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            try
            {
                await running.WaitAsync(WatcherRig.Bound);
            }
            catch (OperationCanceledException)
            {
                // It never connected.
            }

            connection.Dispose();
            stop.Dispose();
        }
    }

    /// <summary>The page server's connection to the worker, whose answers can get lost.</summary>
    private sealed class PageEnd : IWorkerLink
    {
        private readonly WorkerLink worker;

        public PageEnd(WorkerLink worker)
        {
            this.worker = worker;
        }

        /// <summary>The code of each answer, <c>null</c> for a tap that was carried out.</summary>
        public ConcurrentQueue<string?> Answers { get; } = new();

        public bool LosesAnswers { get; set; }

        /// <summary>Called when a tap has come, before it is answered.</summary>
        public Action? BeforeAnswer { get; init; }

        public Task<WorkerState> GetStateAsync()
        {
            return worker.GetStateAsync();
        }

        public async Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
        {
            BeforeAnswer?.Invoke();
            RequestAnswer answer = await worker.SubmitRequestAsync(command, TapOrigin.Local);
            Answers.Enqueue(answer.Error);
            return LosesAnswers ? throw new WorkerLinkException(LinkErrors.NoAnswer) : answer;
        }

        public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
        {
            throw new NotSupportedException();
        }

        public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
        {
            throw new NotSupportedException();
        }
    }
}

/// <summary>One waiting tap with a known hash, for the worker and the page: the merge of
/// <see cref="TapSample"/>.</summary>
internal static class WaitingSample
{
    /// <summary>The bytes 0 to 31.</summary>
    public const string Id = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    public const string TappedAt = "2026-12-28T12:00:00.000Z";

    public const string MergeHash = "wKbNwHa-RbF3v5HpTsoJZ7HqnYFqwcFlUCYsNsxu5fM";
}
