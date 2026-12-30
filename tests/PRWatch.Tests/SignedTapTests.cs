using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>What becomes of a signed tap (job 1071, <c>docs/signed-requests.md</c>): where it came from, when it
/// expires, what counts as used, and the removal of its expired file. The worker's own stores on a
/// <see cref="WatcherRig"/> and its clock.</summary>
[Collection("RequestWriter")]
[UnsupportedOSPlatform("windows")]
public sealed class SignedTapTests : IDisposable
{
    private const string Key = "game/Kessa-2";

    private const string Address = "https://page.tailnet.ts.net";

    private static readonly TimeSpan Day = TimeSpan.FromHours(24);

    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);

    private readonly WatcherRig rig = new();

    private readonly UpdateLock updateLock;

    private int keyReads;

    public SignedTapTests()
    {
        updateLock = new UpdateLock(rig.DataFolder);
        rig.AddGame();
        TestKey.Make(rig.GameRoot, "good");
        string folder = TestKey.Folder(rig.GameRoot);
        RequestSigner.BeforeKeyRead = read =>
        {
            if (read == folder)
            {
                Interlocked.Increment(ref keyReads);
            }
        };
    }

    private string RequestFile => Path.Combine(rig.GameRoot, "factory", "prs", "Kessa-2", "request.json");

    public void Dispose()
    {
        RequestSigner.BeforeKeyRead = null;
        rig.Dispose();
    }

    // --- where a tap came from (AC-6, AC-13) -------------------------------------------------------

    /// <summary>AC-6 and AC-12: a tap that isn't proven local is refused while there is any key, and changes
    /// nothing.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("good")]
    [InlineData("short")]
    [InlineData("key 0644")]
    [InlineData("linked folder")]
    public async Task RemoteMergeOrConsent_WhileAKeyExists_IsRefused(string key)
    {
        Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
        TestKey.Make(rig.GameRoot, key);
        await PollWith(null);
        string before = JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions);

        foreach (RequestCommand command in new[] { Command("merge"), Command("review", consent: true) })
        {
            Assert.Equal(RequestErrors.RemoteTap, (await Link().SubmitRequestAsync(command, TapOrigin.Remote)).Error);
            Assert.Equal(RequestErrors.RemoteTap, (await Link().SubmitRequestAsync(command)).Error);
        }

        Assert.False(File.Exists(RequestFile));
        Assert.Equal(before, JsonSerializer.Serialize(rig.Status.Current, PrWatchJson.FileOptions));
    }

    /// <summary>The remote taps that need no signature go through unsigned.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("merge", false, "no folder")]
    [InlineData("review", true, "no key")]
    [InlineData("review", false, "good")]
    [InlineData("cancel", false, "good")]
    [InlineData("cancel", false, "short")]
    public async Task RemoteTap_ThatNeedsNoSignature_IsWrittenUnsigned(string action, bool consent, string key)
    {
        Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
        TestKey.Make(rig.GameRoot, key);
        await PollWith(null);

        RequestAnswer answer = await Link().SubmitRequestAsync(Command(action, consent), TapOrigin.Remote);

        Assert.NotNull(answer.Accepted);
        Assert.Equal(["action", "headSha", "consent"], FileKeys());
    }

    /// <summary>AC-13: the connection decides, not the message.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(false, "good", null)]
    [InlineData(false, "short", RequestErrors.KeyInvalid)]
    [InlineData(false, "no folder", null)]
    [InlineData(true, "good", RequestErrors.RemoteTap)]
    [InlineData(true, "short", RequestErrors.RemoteTap)]
    [InlineData(true, "no folder", null)]
    public async Task TapOverAConnection_IsRemoteOnlyThroughASetAddress(bool remote, string key, string? error)
    {
        Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
        TestKey.Make(rig.GameRoot, key);
        await PollWith(null);
        Pages pages = new(rig.DataFolder, Link);
        if (remote)
        {
            pages.SetAddress(Address);
        }

        using CancellationTokenSource stop = new();
        await pages.Connection.ConnectAsync(stop.Token).WaitAsync(WatcherRig.Bound);
        Task serving = pages.Connection.ServeAsync(stop.Token);
        (string address, FakeSocket socket) = Assert.Single(pages.Sockets());
        Assert.Equal(remote ? Address : "loopback", address);
        await pages.SkipProof(socket, remote);

        socket.Say(new LinkCall { Id = 5, Request = Command("merge") });
        LinkAnswer answer = await socket.NextSentAsync<LinkAnswer>();

        Assert.Equal(5, answer.Id);
        Assert.Equal(error, answer.Request!.Error);
        Assert.Equal(error is null, File.Exists(RequestFile));
        await pages.Stop(stop, serving);
    }

    /// <summary>Job 1083, AC-1, AC-4, AC-5, AC-6: the connection decides who may change what. A path is refused from
    /// either side; a remote page server may only switch PRWatch off. A refusal changes nothing.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(false, "{\"enabled\":false}", null)]
    [InlineData(false, "{\"enabled\":true}", null)]
    [InlineData(false, "{\"pollMinutes\":9}", null)]
    [InlineData(false, "{\"claudePath\":\"/bin/sh\"}", SettingsErrors.PathsOnlyOnMachine)]
    [InlineData(false, "{\"roots\":{\"claude\":{\"path\":\"/tmp\"}}}", SettingsErrors.PathsOnlyOnMachine)]
    [InlineData(true, "{\"enabled\":false}", null)]
    [InlineData(true, " { \"enabled\" : false } ", null)]
    [InlineData(true, "{\"enabled\":true}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"enabled\":true,\"enabled\":false}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"enabled\":false,\"enabled\":false}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"enabled\":false,\"pollMinutes\":9}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"enabled\":false,\"origin\":\"Local\"}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"pollMinutes\":9}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"claudePath\":\"/bin/sh\"}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{\"roots\":{\"claude\":{\"path\":\"/tmp\"}}}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{}", SettingsErrors.RemoteSettings)]
    [InlineData(true, "[]", SettingsErrors.RemoteSettings)]
    [InlineData(true, "{not json", SettingsErrors.RemoteSettings)]
    [InlineData(true, "", SettingsErrors.RemoteSettings)]
    public async Task SettingsChangeOverAConnection_IsRemoteOnlyThroughASetAddress(bool remote, string body, string? error)
    {
        string file = Path.Combine(rig.DataFolder, SettingsStore.FileName);
        byte[] before = File.ReadAllBytes(file);
        Settings settings = rig.Settings.Current;
        rig.Status.Update(status => status with { Login = status.Login with { State = LoginStatus.NeedsLogin } });
        Pages pages = new(rig.DataFolder, Link);
        if (remote)
        {
            pages.SetAddress(Address);
        }

        using CancellationTokenSource stop = new();
        await pages.Connection.ConnectAsync(stop.Token).WaitAsync(WatcherRig.Bound);
        Task serving = pages.Connection.ServeAsync(stop.Token);
        (string address, FakeSocket socket) = Assert.Single(pages.Sockets());
        Assert.Equal(remote ? Address : "loopback", address);
        await pages.SkipProof(socket, remote);

        socket.Say(new LinkCall { Id = 6, Settings = new SettingsCommand { Body = Encoding.UTF8.GetBytes(body) } });
        LinkAnswer answer = await socket.NextSentAsync<LinkAnswer>();

        Assert.Equal(6, answer.Id);
        Assert.Equal(error, answer.Settings!.Error);
        if (error is null)
        {
            Assert.Equal(LoginStatus.Unknown, rig.Status.Current.Login.State);
            Assert.NotNull(answer.Settings.Saved);
        }
        else
        {
            Assert.Null(answer.Settings.Saved);
            Assert.Same(settings, rig.Settings.Current);
            Assert.Equal(before, File.ReadAllBytes(file));
            Assert.Equal(LoginStatus.NeedsLogin, rig.Status.Current.Login.State);
        }

        await pages.Stop(stop, serving);
    }

    /// <summary>AC-13: a call from a remote connection that is carried out only after the worker went back to its own
    /// machine's page server is still a remote one.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task TapTakenFromARemoteConnection_StaysRemote_AfterTheSwitchToTheLocalPage()
    {
        await PollWith(null);
        HeldLink held = new(Link());
        Pages pages = new(rig.DataFolder, () => held);
        pages.SetAddress(Address);
        using CancellationTokenSource stop = new();
        await pages.Connection.ConnectAsync(stop.Token).WaitAsync(WatcherRig.Bound);
        Task serving = pages.Connection.ServeAsync(stop.Token);
        (_, FakeSocket first) = Assert.Single(pages.Sockets());
        await pages.SkipProof(first, remote: true);
        first.Say(new LinkCall { Id = 1, Request = Command("merge") });
        await held.Entered.Task.WaitAsync(WatcherRig.Bound);

        pages.RemoveAddress();
        await WatcherRig.WaitFor(() =>
        {
            if (pages.Sockets().Count < 2 && pages.Clock.HasTimer)
            {
                pages.Clock.Advance(PageConnection.AddressEvery);
            }

            return Task.FromResult(pages.Sockets().Count == 2);
        }, "the connection to the local page server");
        (string address, FakeSocket second) = pages.Sockets()[1];
        Assert.Equal("loopback", address);
        second.Say(new LinkCall { Id = 2 });
        Assert.Equal(2, (await second.NextSentAsync<LinkAnswer>()).Id);
        held.Go.SetResult();

        RequestAnswer answer = await held.Answered.Task.WaitAsync(WatcherRig.Bound);
        Assert.Equal(RequestErrors.RemoteTap, answer.Error);
        Assert.False(File.Exists(RequestFile));
        await pages.Stop(stop, serving);
    }

    // --- only a tap signs (AC-7, AC-14) ------------------------------------------------------------

    /// <summary>AC-14 and AC-7: polls, an automatic run, a retry and a restart write no request file and never read the
    /// key, and an expired tap is not signed again.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task OnlyATap_ReadsTheKeyAndWritesAFile()
    {
        await PollWith(null, trusted: true);
        Assert.Null(Assert.Single(rig.Runner.Calls).Request);
        Assert.False(Directory.Exists(Path.Combine(rig.GameRoot, "factory", "prs")));
        await Tap("merge");
        Assert.Equal(1, keyReads);
        byte[] signed = File.ReadAllBytes(RequestFile);
        EndRun(RunStatus.Error);

        rig.Clock.Advance(TimeSpan.FromHours(1));
        await PollWith("merge", trusted: true);
        Assert.Equal(PrActions.Merge, rig.Runner.Calls[^1].Request);
        EndRun(RunStatus.Error);
        rig.Clock.Advance(TimeSpan.FromHours(2));
        await PollWith("merge", trusted: true);
        rig.Open();
        await PollWith("merge", trusted: true);
        Assert.Equal(signed, File.ReadAllBytes(RequestFile));

        rig.Clock.Advance(Day);
        await PollWith("merge", trusted: true);
        await PollWith(null, trusted: true);
        Assert.False(File.Exists(RequestFile));
        Assert.Equal(1, keyReads);
    }

    // --- expiry (AC-7, AC-15, AC-16) ---------------------------------------------------------------

    /// <summary>AC-7, AC-15 and AC-16: not at exactly 24 h but a second later, also while off and after a restart, with
    /// the taps the PR would have without a request.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("merge", false, "merge")]
    [InlineData("review", true, "consent")]
    public async Task SignedTap_ExpiresAfter24Hours(string action, bool consent, string expired)
    {
        await PollWith(null);
        JsonObject untapped = await View();
        await Tap(action, consent);
        rig.Clock.Advance(Day);
        Assert.Null(await Expired());
        JsonObject waiting = await View();
        Assert.Null(waiting["requestExpired"]);
        Assert.Empty(waiting["actions"]!.AsArray());

        rig.Clock.Advance(Second);
        rig.Change("{\"enabled\":false}");
        Assert.Equal(expired, await Expired());
        rig.Open();
        Assert.Equal(expired, await Expired());

        JsonObject view = await View();
        Assert.Equal(expired, view["requestExpired"]!.GetValue<string>());
        Assert.Null(view["brakeWait"]);
        Assert.NotEmpty(view["actions"]!.AsArray());
        Assert.Equal(untapped["actions"]!.ToJsonString(), view["actions"]!.ToJsonString());
        Assert.All(rig.Status.Current.Prs, pr => Assert.Null(pr.RequestExpired));
    }

    /// <summary>AC-16: an expired request starts no run; at exactly 24 h it still does.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    public async Task ExpiredRequest_StartsNoRun(int secondsOver, int runs)
    {
        await PollWith(null);
        await Tap("merge");
        rig.Clock.Advance(Day + TimeSpan.FromSeconds(secondsOver));

        await PollWith("merge");

        Assert.Equal(runs, rig.Runner.Calls.Count);
    }

    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("merge", false)]
    [InlineData("review", true)]
    [InlineData("cancel", false)]
    public async Task UnsignedTap_NeverExpires(string action, bool consent)
    {
        Directory.Delete(TestKey.Folder(rig.GameRoot), recursive: true);
        await PollWith(null);
        await Tap(action, consent);

        rig.Clock.Advance(Day * 30);

        Assert.Null(await Expired());
    }

    /// <summary>AC-15: a run that was handed a request for that head at or after the tap used it; no other run
    /// did.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("merge", WatcherRig.ShaA, 0, false)]
    [InlineData("merge", WatcherRig.ShaA, 60, false)]
    [InlineData("merge", WatcherRig.ShaA, -1, true)]
    [InlineData(null, WatcherRig.ShaA, 60, true)]
    [InlineData("merge", WatcherRig.ShaB, 60, true)]
    public async Task ARunHandedTheRequest_UsedTheTap(string? request, string head, int secondsAfterTap, bool expired)
    {
        await PollWith(null);
        await Tap("merge");
        rig.Status.Update(status => status with
        {
            Runs = status.Runs.SetItem(Key, new RunStatus
            {
                Root = RootKinds.Game,
                HeadSha = head,
                Request = request,
                StartedAt = rig.Clock.GetUtcNow().AddSeconds(secondsAfterTap),
            }),
        });

        rig.Clock.Advance(Day + Second);

        Assert.Equal(expired ? "merge" : null, await Expired());
    }

    /// <summary>AC-15: a poll within the 24 h that lists the PR without a request found the file taken; one that ended
    /// later, or still lists the request, did not.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData(null, 1, false)]
    [InlineData(null, 86_400, false)]
    [InlineData(null, 86_401, true)]
    [InlineData("merge", 1, true)]
    public async Task APollWithoutTheRequest_FoundTheTapUsed(string? request, int secondsAfterTap, bool expired)
    {
        rig.Runner.IsBusy = true;
        await PollWith(null);
        await Tap("merge");
        rig.Clock.Advance(TimeSpan.FromSeconds(secondsAfterTap));
        await PollWith(request);
        rig.Open();
        rig.Clock.Advance(Day);

        Assert.Equal(expired ? "merge" : null, await Expired());
    }

    /// <summary>AC-15: a poll that began before the tap says nothing about it.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task APollThatStartedBeforeTheTap_DoesNotUseIt()
    {
        rig.Runner.IsBusy = true;
        await PollWith(null);
        FakeJobPy.Hold(rig.GameRoot);
        try
        {
            Task poll = rig.Poll();
            await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Started(rig.GameRoot)), "the held poll");
            await Tap("merge");
            FakeJobPy.Release(rig.GameRoot);
            await poll.WaitAsync(WatcherRig.Bound);
        }
        finally
        {
            FakeJobPy.Release(rig.GameRoot);
        }

        rig.Clock.Advance(Day + Second);

        Assert.Equal("merge", await Expired());
    }

    /// <summary>AC-16: a new head or a new tap takes the line away.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ANewTapOrANewHead_EndsTheExpiry()
    {
        await PollWith(null);
        await Tap("merge");
        rig.Clock.Advance(Day + Second);
        Assert.Equal("merge", await Expired());

        await Tap("merge");
        Assert.Null(await Expired());
        rig.Clock.Advance(Day + Second);
        Assert.Equal("merge", await Expired());

        await PollWith(null, head: WatcherRig.ShaB);
        Assert.Null(await Expired());
    }

    // --- the expired file (AC-17) ------------------------------------------------------------------

    /// <summary>AC-17: the file is gone before anything starts, and the automatic review runs in the same poll.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task GoodPoll_RemovesTheExpiredFile_AndTheAutomaticRunStarts()
    {
        rig.Runner.IsBusy = true;
        await PollWith(null, trusted: true);
        await Tap("merge");
        rig.Clock.Advance(Day);
        await PollWith("merge", trusted: true);
        Assert.True(File.Exists(RequestFile));
        rig.Clock.Advance(Second);
        rig.Runner.IsBusy = false;

        await PollWith("merge", trusted: true);

        Assert.False(File.Exists(RequestFile));
        Assert.Null(Assert.Single(rig.Runner.Calls).Request);
    }

    /// <summary>AC-17: every file that isn't surely PRWatch's own expired one stays.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("unsigned")]
    [InlineData("not JSON")]
    [InlineData("fresh")]
    [InlineData("exactly 24 h")]
    [InlineData("other time form")]
    [InlineData("extra key")]
    [InlineData("too large")]
    [InlineData("link")]
    [InlineData("folder")]
    public async Task GoodPoll_LeavesAnyOtherFile(string kind)
    {
        await PollWith(null);
        await Tap("merge");
        JsonObject signed = (JsonObject)JsonNode.Parse(File.ReadAllText(RequestFile))!;
        rig.Clock.Advance(Day + TimeSpan.FromHours(1));
        string text = signed.ToJsonString();
        switch (kind)
        {
            case "unsigned":
                text = "{\"action\":\"merge\",\"headSha\":\"" + WatcherRig.ShaA + "\",\"consent\":false}";
                break;
            case "not JSON":
                text = "{";
                break;
            case "fresh":
                signed["issuedAt"] = RequestWriter.IssuedAt(rig.Clock.GetUtcNow());
                text = signed.ToJsonString();
                break;
            case "exactly 24 h":
                signed["issuedAt"] = RequestWriter.IssuedAt(rig.Clock.GetUtcNow() - Day);
                text = signed.ToJsonString();
                break;
            case "other time form":
                signed["issuedAt"] = "2026-01-01 00:00:00";
                text = signed.ToJsonString();
                break;
            case "extra key":
                signed["note"] = "x";
                text = signed.ToJsonString();
                break;
            case "too large":
                text += new string(' ', RequestWriter.MaxFileBytes);
                break;
        }

        string target = Path.Combine(rig.Folder, "target.json");
        File.WriteAllText(target, text);
        File.Delete(RequestFile);
        if (kind == "link")
        {
            File.CreateSymbolicLink(RequestFile, target);
        }
        else if (kind == "folder")
        {
            Directory.CreateDirectory(RequestFile);
        }
        else
        {
            File.Move(target, RequestFile);
        }

        await PollWith("merge");

        Assert.True(Path.Exists(RequestFile));
        Assert.Empty(rig.Status.Current.RootErrors);
        if (kind != "folder")
        {
            Assert.Equal(text, File.ReadAllText(RequestFile));
        }
    }

    /// <summary>AC-17: not while a run of the PR goes, not for an unsigned last tap, not for a PR the poll no longer
    /// lists.</summary>
    [NotWindowsTheory(SkipReasons.Taps)]
    [InlineData("run")]
    [InlineData("later unsigned tap")]
    [InlineData("not listed")]
    public async Task GoodPoll_LeavesTheExpiredFile_WhenItMayStillMatter(string why)
    {
        await PollWith(null);
        await Tap("merge");
        byte[] file = File.ReadAllBytes(RequestFile);
        rig.Clock.Advance(Day + Second);
        switch (why)
        {
            case "run":
                rig.Status.Update(status => status with
                {
                    Runs = status.Runs.SetItem(Key, new RunStatus
                    {
                        Root = RootKinds.Game, HeadSha = WatcherRig.ShaA, StartedAt = rig.Clock.GetUtcNow(),
                    }),
                });
                break;
            case "later unsigned tap":
                await Tap("cancel");
                File.WriteAllBytes(RequestFile, file);
                break;
        }

        if (why == "not listed")
        {
            rig.GameOutput([]);
            await rig.Poll();
        }
        else
        {
            await PollWith("merge");
        }

        Assert.Equal(file, File.ReadAllBytes(RequestFile));
    }

    /// <summary>AC-17: a removal that fails stops neither the poll nor the automatic run.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task FailedRemoval_StopsNothing()
    {
        await PollWith(null);
        await Tap("merge");
        rig.Clock.Advance(Day + Second);
        string folder = Path.GetDirectoryName(RequestFile)!;
        UnixFileMode mode = File.GetUnixFileMode(folder);
        File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            await PollWith("merge", trusted: true);

            Assert.True(File.Exists(RequestFile));
            Assert.Empty(rig.Status.Current.RootErrors);
            Assert.Null(Assert.Single(rig.Runner.Calls).Request);
        }
        finally
        {
            File.SetUnixFileMode(folder, mode);
        }
    }

    /// <summary>AC-17: a tap sent between the check and the removal waits for it, so its new file stays. The removal is
    /// held until the tap is blocked or done, and what it saw is judged after the poll: an exception in the hook would
    /// only fail the removal.</summary>
    [NotWindowsFact(SkipReasons.Taps)]
    public async Task ATapDuringTheRemoval_KeepsItsNewFile()
    {
        await PollWith(null);
        await Tap("merge");
        byte[] old = File.ReadAllBytes(RequestFile);
        rig.Clock.Advance(Day + Second);
        rig.Runner.IsBusy = true;
        Thread? atTheGate = null;
        WorkerLink link = Link();
        link.BeforeStore = () => Volatile.Write(ref atTheGate, Thread.CurrentThread);
        Task<RequestAnswer>? tap = null;
        bool? settled = null;
        bool? tapDone = null;
        byte[]? heldFile = null;
        rig.Watcher.BeforeRemove = () =>
        {
            Task<RequestAnswer> sent = Task.Run(() => link.SubmitRequestAsync(Command("merge"), TapOrigin.Local));
            tap = sent;
            settled = SpinWait.SpinUntil(
                () => sent.IsCompleted
                    || (Volatile.Read(ref atTheGate)?.ThreadState.HasFlag(ThreadState.WaitSleepJoin) ?? false),
                WatcherRig.Bound);
            tapDone = sent.IsCompleted;
            heldFile = File.ReadAllBytes(RequestFile);
        };

        await PollWith("merge");

        Assert.NotNull(tap);
        Assert.NotNull((await tap.WaitAsync(WatcherRig.Bound)).Accepted);
        Assert.True(settled);
        Assert.False(tapDone, "the tap was stored during the removal");
        Assert.Equal(old, heldFile);
        Assert.NotEqual(old, File.ReadAllBytes(RequestFile));
        Assert.Null(await Expired());
    }

    // --- helpers -----------------------------------------------------------------------------------

    private WorkerLink Link()
    {
        return new WorkerLink(rig.Settings, rig.Status, rig.Ledger, updateLock, rig.Watcher, rig.Clock,
            new DeviceRequests(rig.DataFolder, null, "mac", rig.Clock, DeviceRandom.Secure));
    }

    private static RequestCommand Command(string action, bool consent = false)
    {
        JsonObject body = new()
        {
            ["root"] = RootKinds.Game, ["project"] = "Kessa", ["number"] = 2, ["headSha"] = WatcherRig.ShaA,
        };
        if (action == "review")
        {
            body["consent"] = consent;
        }

        return new RequestCommand { Action = action, Body = Encoding.UTF8.GetBytes(body.ToJsonString()) };
    }

    private async Task Tap(string action, bool consent = false)
    {
        RequestAnswer answer = await Link().SubmitRequestAsync(Command(action, consent), TapOrigin.Local);
        Assert.Null(answer.Error);
    }

    /// <summary>A good poll of both roots that lists Kessa-2 with this request.</summary>
    private async Task PollWith(string? request, bool trusted = false, string head = WatcherRig.ShaA)
    {
        rig.GameOutput([WatcherRig.Pr("Kessa", 2, head, trusted, request)]);
        await rig.Poll();
        Assert.Equal(head, Assert.Single(rig.Status.Current.Prs).HeadSha);
    }

    private async Task<string?> Expired()
    {
        return Assert.Single((await Link().GetStateAsync()).Status.Prs).RequestExpired;
    }

    private async Task<JsonObject> View()
    {
        WorkerState state = await Link().GetStateAsync();
        return Assert.Single(PrsView.Build(state.Status, state.Settings)["prs"]!.AsArray())!.AsObject();
    }

    private void EndRun(string result)
    {
        rig.Status.Update(status => status with
        {
            Runs = status.Runs.SetItem(Key,
                status.Runs[Key] with { EndedAt = rig.Clock.GetUtcNow(), Result = result }),
        });
    }

    private string[] FileKeys()
    {
        using JsonDocument document = JsonDocument.Parse(File.ReadAllBytes(RequestFile));
        return [.. document.RootElement.EnumerateObject().Select(property => property.Name)];
    }

    /// <summary>The worker's connection with a fake page server at both ends, on a clock of its own.</summary>
    private sealed class Pages
    {
        private readonly RemoteFiles files;

        private readonly string addressFile;

        private readonly List<(string Address, FakeSocket Socket)> sockets = [];

        public Pages(string dataFolder, Func<IWorkerLink> worker)
        {
            // RemoteFiles needs the data folder at 0700, which the rig's isn't.
            string folder = Path.Combine(dataFolder, "pages");
            Directory.CreateDirectory(folder);
            RemoteSamples.SetMode(folder, 448);
            string token = Path.Combine(folder, DataPaths.TokenFileName);
            File.WriteAllText(token, "abc\n");
            RemoteSamples.SetMode(token, 384);
            files = new RemoteFiles(folder);
            addressFile = Path.Combine(folder, "page-address.json");
            Connection = new PageConnection(
                worker, token, DevOptions.DefaultPort, "dev", Clock, NullLogger<PageConnection>.Instance)
            {
                Files = files,
                Open = (_, _, _, _) => Task.FromResult(Dial("loopback")),
                OpenRemote = (address, _, _) => Task.FromResult(Dial(address.Text)),
            };
        }

        public FakeClock Clock { get; } = new(FakeClock.DefaultNow);

        public PageConnection Connection { get; }

        public List<(string Address, FakeSocket Socket)> Sockets()
        {
            lock (sockets)
            {
                return [.. sockets];
            }
        }

        public void SetAddress(string address)
        {
            files.ReadOrMakeKey()!.Dispose();
            Assert.True(files.SaveTarget(PageAddress.Read(address)!, "studio"));
        }

        public void RemoveAddress()
        {
            File.Delete(addressFile);
        }

        /// <summary>Takes the worker's proof, which comes before its answers on a remote connection.</summary>
        public async Task SkipProof(FakeSocket socket, bool remote)
        {
            if (remote)
            {
                await socket.NextSentAsync<RemoteProof>();
            }
        }

        public async Task Stop(CancellationTokenSource stop, Task serving)
        {
            await stop.CancelAsync();
            await serving.WaitAsync(WatcherRig.Bound);
            Connection.Dispose();
        }

        private WebSocket Dial(string address)
        {
            FakeSocket socket = new();
            if (address != "loopback")
            {
                socket.Say(new RemoteChallenge { Challenge = Convert.ToBase64String(new byte[32]) });
                socket.Say(new RemoteNews { State = RemoteStates.Accepted });
            }

            lock (sockets)
            {
                sockets.Add((address, socket));
            }

            return socket;
        }
    }

    /// <summary>The worker's link, holding a tap until <see cref="Go"/>.</summary>
    private sealed class HeldLink : ITapLink
    {
        private readonly ITapLink worker;

        public HeldLink(ITapLink worker)
        {
            this.worker = worker;
        }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<RequestAnswer> Answered { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<WorkerState> GetStateAsync()
        {
            return worker.GetStateAsync();
        }

        public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
        {
            return worker.SubmitRequestAsync(command);
        }

        public async Task<RequestAnswer> SubmitRequestAsync(RequestCommand command, TapOrigin origin)
        {
            Entered.SetResult();
            await Go.Task;
            RequestAnswer answer = await worker.SubmitRequestAsync(command, origin);
            Answered.SetResult(answer);
            return answer;
        }

        public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
        {
            return worker.RegisterDeviceAsync(command);
        }

        public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
        {
            return worker.ChangeSettingsAsync(command);
        }

        public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command, TapOrigin origin)
        {
            return worker.ChangeSettingsAsync(command, origin);
        }
    }
}
