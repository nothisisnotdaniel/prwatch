using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>A worker of one of several machines: its state is marked, it records the bytes that reach it, and its
/// answers can be held at a gate.</summary>
internal sealed class MachineWorker : IWorkerLink
{
    private readonly string marker;

    private int asked;

    public MachineWorker(string marker)
    {
        this.marker = marker;
    }

    public int Asked => Volatile.Read(ref asked);

    public ConcurrentQueue<string> Taps { get; } = new();

    public ConcurrentQueue<string> Changes { get; } = new();

    /// <summary>Whether each of <see cref="Changes"/> came from "Turn all off".</summary>
    public ConcurrentQueue<bool> Markers { get; } = new();

    /// <summary>The steps of registering a device, each with its body.</summary>
    public ConcurrentQueue<string> Devices { get; } = new();

    /// <summary>While set, a question for the state is answered only when it completes.</summary>
    public Task StateGate { get; set; } = Task.CompletedTask;

    /// <summary>While set, a tap or settings change is answered only when it completes.</summary>
    public Task TapGate { get; set; } = Task.CompletedTask;

    /// <summary>The error of a settings change; <c>null</c> saves it as switched off.</summary>
    public string? SettingsError { get; set; }

    public async Task<WorkerState> GetStateAsync()
    {
        Interlocked.Increment(ref asked);
        await StateGate;
        WorkerState state = LinkSamples.State();
        PrStatus pr = state.Status.Prs[0] with { Project = marker };
        SkipStatus skipped = state.Status.Skipped[0] with { Project = marker };
        RootSettings root = state.Settings.Roots.Claude with { Projects = [marker] };
        return state with
        {
            Status = state.Status with { Prs = [pr], Skipped = [skipped] },
            Settings = state.Settings with { Roots = state.Settings.Roots with { Claude = root } },
        };
    }

    public async Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
    {
        Taps.Enqueue(command.Action + " " + Encoding.UTF8.GetString(command.Body));
        await TapGate;
        return new RequestAnswer { Error = RequestErrors.Stale };
    }

    public async Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
    {
        Devices.Enqueue(command.Action + " " + Encoding.UTF8.GetString(command.Body));
        await TapGate;
        return new DeviceAnswer { Error = DeviceErrors.NoAddress };
    }

    public async Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
    {
        Markers.Enqueue(command.AllOff);
        Changes.Enqueue(Encoding.UTF8.GetString(command.Body));
        await TapGate;
        return SettingsError is null
            ? new SettingsAnswer
            {
                Saved = LinkSamples.Settings() with { Enabled = false },
                Roots = LinkSamples.Roots(),
            }
            : new SettingsAnswer { Error = SettingsError };
    }
}

/// <summary>Several workers on one page server (<c>docs/several-workers.md</c>).</summary>
public sealed partial class RemoteWorkerTests
{
    private const string Off = "{\"enabled\":false}";

    private const string NotRunning = "{\"error\":\"worker_not_running\"}";

    private const string UnknownWorker = "{\"error\":\"unknown_worker\"}";

    private const string Required = "{\"error\":\"worker_required\"}";

    private static readonly string[] StateRoutes =
        [PrWatchApp.StatusRoute, PrWatchApp.PrsRoute, PrWatchApp.LimitsRoute, PrWatchApp.SettingsRoute];

    private static readonly string[] TapRoutes =
        [PrWatchApp.ReviewRoute, PrWatchApp.MergeRoute, PrWatchApp.CancelRoute];

    // --- each request reaches its own machine ------------------------------------------------------

    /// <summary>AC-1, AC-2.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TwoMachines_ShowTheirOwnProjects_AndEachRequestReachesOnlyItsOwn()
    {
        SaveBoth();
        MachineWorker studio = new("StudioOnly");
        MachineWorker laptop = new("LaptopOnly");
        using WebSocket first = await ConnectAsync(key, "studio", studio);
        using WebSocket second = await ConnectAsync(otherKey, "laptop", laptop);

        JsonArray machines = (await View())["workers"]!.AsArray();
        Assert.Equal([("laptop", true, true), ("studio", true, true)],
            machines.Select(one => ((string)one!["name"]!, (bool)one["connected"]!, (bool)one["hasState"]!)));
        foreach (string route in new[] { PrWatchApp.StatusRoute, PrWatchApp.PrsRoute, PrWatchApp.SettingsRoute })
        {
            string ofStudio = (await SendAsync(HttpMethod.Get, For(route, key))).Body;
            string ofLaptop = (await SendAsync(HttpMethod.Get, For(route, otherKey))).Body;
            Assert.Contains("StudioOnly", ofStudio, StringComparison.Ordinal);
            Assert.DoesNotContain("LaptopOnly", ofStudio, StringComparison.Ordinal);
            Assert.Contains("LaptopOnly", ofLaptop, StringComparison.Ordinal);
            Assert.DoesNotContain("StudioOnly", ofLaptop, StringComparison.Ordinal);
        }

        int laptopAsked = laptop.Asked;
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, For(PrWatchApp.LimitsRoute, key))).Status);
        Assert.Equal(laptopAsked, laptop.Asked);
        foreach ((ECDsa with, MachineWorker its, MachineWorker other) in new[]
        {
            (key, studio, laptop), (otherKey, laptop, studio),
        })
        {
            int taps = other.Taps.Count;
            int changes = other.Changes.Count;
            foreach (string route in TapRoutes)
            {
                Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"stale_request\"}"),
                    await SendAsync(HttpMethod.Post, For(route, with), Tap));
            }

            Assert.Equal(HttpStatusCode.OK,
                (await SendAsync(HttpMethod.Post, For(PrWatchApp.SettingsRoute, with), Off)).Status);
            Assert.Equal(["review " + Tap, "merge " + Tap, "cancel " + Tap], its.Taps);
            Assert.Equal([Off], its.Changes);
            Assert.Equal((taps, changes), (other.Taps.Count, other.Changes.Count));
        }
    }

    /// <summary>Job 1113: a registration reaches only the chosen machine, and none without a choice; the state of the
    /// devices comes from the chosen one too.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ARegistration_ReachesOnlyTheChosenMachine()
    {
        SaveBoth();
        MachineWorker studio = new("StudioOnly");
        MachineWorker laptop = new("LaptopOnly");
        using WebSocket first = await ConnectAsync(key, "studio", studio);
        using WebSocket second = await ConnectAsync(otherKey, "laptop", laptop);
        string[] routes = [PrWatchApp.StartDeviceRoute, PrWatchApp.RegisterDeviceRoute];

        foreach (string route in routes)
        {
            Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"no_address\"}"),
                await SendAsync(HttpMethod.Post, For(route, otherKey), Tap));
            Assert.Equal((HttpStatusCode.BadRequest, Required), await SendAsync(HttpMethod.Post, route, Tap));
            Assert.Equal((HttpStatusCode.NotFound, UnknownWorker),
                await SendAsync(HttpMethod.Post, route + "?worker=studio", Tap));
        }

        Assert.Equal(["start " + Tap, "register " + Tap], laptop.Devices);
        Assert.Empty(studio.Devices);
        Assert.Equal((HttpStatusCode.BadRequest, Required), await SendAsync(HttpMethod.Get, PrWatchApp.DevicesRoute));
        Assert.Contains("\"name\":\"iPhone\"",
            (await SendAsync(HttpMethod.Get, For(PrWatchApp.DevicesRoute, otherKey))).Body, StringComparison.Ordinal);
        Assert.Empty(laptop.Taps.Concat(laptop.Changes));
    }

    /// <summary>AC-7: with one paired machine the query may be left out.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task OneMachine_IsMeantWithAndWithoutItsId()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        MachineWorker studio = new("StudioOnly");
        using WebSocket socket = await ConnectAsync(key, "studio", studio);

        foreach (string route in StateRoutes)
        {
            Assert.Equal(await SendAsync(HttpMethod.Get, For(route, key)), await SendAsync(HttpMethod.Get, route));
        }

        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(HttpMethod.Post, PrWatchApp.MergeRoute, Tap)).Status);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Post, PrWatchApp.SettingsRoute, Off)).Status);
        Assert.Single(studio.Taps);
        Assert.Single(studio.Changes);
        JsonNode view = await View();
        Assert.Equal(["remote", "connected", "name", "lastConnectedAt", "hasState", "pairing", "workers",
            "olderWorkerAt", "olderPageAt"], view.AsObject().Select(field => field.Key));
        Assert.Equal(("studio", true), ((string)view["name"]!, (bool)view["connected"]!));
        Assert.Equal(Id(key), (string)Assert.Single(view["workers"]!.AsArray())!["id"]!);
    }

    /// <summary>The id is the SHA-256 of the public key's bytes in lower-case hex.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void TheId_IsTheHashOfThePublicKeysBytes()
    {
        byte[] bytes = Convert.FromBase64String(RemoteKeys.PublicText(key));

        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), Id(key));
        Assert.Matches("^[0-9a-f]{64}$", Id(key));
    }

    /// <summary>AC-8: with several paired, one of them connected.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ARequestThatNamesNoPairedMachine_ReachesNoWorker()
    {
        SaveBoth();
        MachineWorker studio = new("StudioOnly");
        using WebSocket socket = await ConnectAsync(key, "studio", studio);
        int asked = studio.Asked;
        string id = Id(key);
        using ECDsa strange = RemoteKeys.Create();
        string[] unknown =
        [
            "?worker=" + Id(strange), "?worker=", "?worker", "?worker=" + id.ToUpperInvariant(),
            "?worker=" + id[..63], "?worker=" + id + "0", "?worker=studio", "?worker=%20" + id,
            "?worker=" + id + "&worker=" + id, "?worker=" + id + "&worker=" + Id(otherKey),
        ];

        foreach ((HttpMethod method, string route) in Routes())
        {
            Assert.Equal((HttpStatusCode.BadRequest, Required), await SendAsync(method, route, Tap));
            foreach (string query in unknown)
            {
                Assert.Equal((HttpStatusCode.NotFound, UnknownWorker), await SendAsync(method, route + query, Tap));
            }
        }

        Assert.Equal(asked, studio.Asked);
        Assert.Empty(studio.Taps);
        Assert.Empty(studio.Changes);
    }

    // --- independent machines ----------------------------------------------------------------------

    /// <summary>AC-9: one machine's answer is held while the other is used; an unreadable one ends only its own
    /// connection.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ASlowOrBrokenMachine_ChangesNothingForTheOther()
    {
        SaveBoth();
        MachineWorker studio = new("StudioOnly");
        MachineWorker laptop = new("LaptopOnly");
        using WebSocket first = await ConnectAsync(key, "studio", studio);
        using WebSocket second = await ConnectAsync(otherKey, "laptop", laptop);
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        studio.StateGate = gate.Task;
        int asked = studio.Asked;
        Task<(HttpStatusCode Status, string Body)> held = SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, key));
        await WatcherRig.WaitFor(() => Task.FromResult(studio.Asked > asked), "the held question");

        Assert.Contains("LaptopOnly", (await SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, otherKey))).Body,
            StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(HttpMethod.Post, For(PrWatchApp.ReviewRoute, otherKey), Tap)).Status);
        Assert.False(held.IsCompleted);

        await first.SendAsync("no answer"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);

        await WaitForMachine(key, connected: false);
        Assert.Contains("StudioOnly", (await held.WaitAsync(WatcherRig.Bound)).Body, StringComparison.Ordinal);
        Assert.True((bool)(await Machine(otherKey))!["connected"]!);
        Assert.Equal(HttpStatusCode.Conflict,
            (await SendAsync(HttpMethod.Post, For(PrWatchApp.ReviewRoute, otherKey), Tap)).Status);
        gate.SetResult();
    }

    /// <summary>AC-9: its last state and time stay; nothing goes to the other machine or is kept for later.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AMachineThatIsAway_ShowsItsLastState_AndItsTapsGoNowhere()
    {
        SaveBoth();
        MachineWorker studio = new("StudioOnly");
        MachineWorker laptop = new("LaptopOnly");
        using WebSocket first = await ConnectAsync(key, "studio", studio);
        using WebSocket second = await ConnectAsync(otherKey, "laptop", laptop);

        first.Abort();
        await WaitForMachine(key, connected: false);

        JsonNode away = (await Machine(key))!;
        Assert.Equal(factory.Clock.GetUtcNow(), DateTimeOffset.Parse((string)away["lastConnectedAt"]!,
            System.Globalization.CultureInfo.InvariantCulture));
        Assert.True((bool)away["hasState"]!);
        Assert.Contains("StudioOnly", (await SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, key))).Body,
            StringComparison.Ordinal);
        foreach (string route in TapRoutes.Append(PrWatchApp.SettingsRoute))
        {
            Assert.Equal((HttpStatusCode.ServiceUnavailable, NotRunning),
                await SendAsync(HttpMethod.Post, For(route, key), Tap));
        }

        MachineWorker again = new("StudioOnly");
        using WebSocket back = await ConnectAsync(key, "studio", again);
        Assert.Empty(studio.Taps.Concat(studio.Changes).Concat(again.Taps).Concat(again.Changes)
            .Concat(laptop.Taps).Concat(laptop.Changes));
        Assert.True((bool)(await Machine(otherKey))!["connected"]!);
    }

    // --- all off -----------------------------------------------------------------------------------

    /// <summary>AC-3, AC-10: one machine each that answers, is away, stays silent and can't save.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AllOff_StopsEveryConnectedMachine_AndNamesTheOthers()
    {
        using ECDsa silentKey = RemoteKeys.Create();
        using ECDsa failingKey = RemoteKeys.Create();
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "answers"),
            RemoteSamples.Known(otherKey, "Away"), RemoteSamples.Known(silentKey, "silent"),
            RemoteSamples.Known(failingKey, "fails"));
        MachineWorker answers = new("A");
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MachineWorker silent = new("S") { TapGate = gate.Task };
        MachineWorker fails = new("F") { SettingsError = SettingsErrors.SaveFailed };
        using WebSocket first = await ConnectAsync(key, "answers", answers);
        using WebSocket second = await ConnectAsync(silentKey, "silent", silent);
        using WebSocket third = await ConnectAsync(failingKey, "fails", fails);

        Task<(HttpStatusCode Status, string Body)> turning = SendAsync(HttpMethod.Post, PrWatchApp.AllOffRoute);
        await WatcherRig.WaitFor(
            () => Task.FromResult(!answers.Changes.IsEmpty && !silent.Changes.IsEmpty && !fails.Changes.IsEmpty),
            "the change at each connected machine");
        // A machine has its change before the page server has the answer: only the silent one's wait may be left, or the
        // clock would end the others' too.
        await WatcherRig.WaitFor(() => Task.FromResult(factory.Clock.TimersIn(WorkerConnection.AnswerTimeout) == 1),
            "the answers of the machines that aren't silent");
        Assert.False(turning.IsCompleted);
        factory.Clock.Advance(TimeSpan.FromSeconds(10));
        (HttpStatusCode status, string body) = await turning.WaitAsync(WatcherRig.Bound);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(
            [(Id(key), "answers", "off"), (Id(otherKey), "Away", "not_connected"),
                (Id(failingKey), "fails", "failed"), (Id(silentKey), "silent", "no_answer")],
            JsonNode.Parse(body)!["workers"]!.AsArray()
                .Select(one => ((string)one!["id"]!, (string)one["name"]!, (string)one["result"]!)));
        Assert.All([answers, silent, fails], worker => Assert.Equal([Off], worker.Changes));

        // Nothing is sent later to the machine that was away.
        MachineWorker late = new("L");
        using WebSocket fourth = await ConnectAsync(otherKey, "Away", late);
        Assert.Empty(late.Changes);
        gate.SetResult();
    }

    /// <summary>The new routes need the token and a known host, as every <c>POST</c> route does.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData(PrWatchApp.AllOffRoute)]
    [InlineData(PrWatchApp.RemoveWorkerRoute)]
    public async Task TheNewRoutes_NeedTheTokenAndAKnownHost(string route)
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using HttpClient bare = factory.CreateClient();
        using HttpResponseMessage closed = await bare.PostAsync(route, Json(RemoveBody(key)));
        using HttpRequestMessage strange = new(HttpMethod.Post, route) { Content = Json(RemoveBody(key)) };
        strange.Headers.Host = "evil.example";
        using HttpResponseMessage refused = await client.SendAsync(strange);

        Assert.Equal(HttpStatusCode.Unauthorized, closed.StatusCode);
        Assert.Equal((HttpStatusCode.MisdirectedRequest, "{\"error\":\"bad_host\"}"),
            (refused.StatusCode, await refused.Content.ReadAsStringAsync()));
        Assert.Single(new KnownWorkersFile(factory.DataFolder).Read()!.Value);
    }

    // --- remove ------------------------------------------------------------------------------------

    /// <summary>AC-4, AC-11.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ARemovedMachine_ConnectsAgainOnlyAfterPairing()
    {
        SaveBoth();
        MachineWorker studio = new("StudioOnly");
        MachineWorker laptop = new("LaptopOnly");
        using WebSocket first = await ConnectAsync(key, "studio", studio);
        using WebSocket second = await ConnectAsync(otherKey, "laptop", laptop);

        Assert.Equal((HttpStatusCode.OK, "{\"id\":\"" + Id(key) + "\"}"), await RemoveAsync(key));

        Assert.Equal([RemoteKeys.PublicText(otherKey)],
            new KnownWorkersFile(factory.DataFolder).Read()!.Value.Select(worker => worker.Key));
        Assert.Null(await Machine(key));
        Assert.True((bool)(await Machine(otherKey))!["connected"]!);
        await AssertUnknownAsync(key);
        Assert.Equal((HttpStatusCode.NotFound, UnknownWorker),
            await SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, key)));
        Assert.Equal((HttpStatusCode.NotFound, UnknownWorker), await RemoveAsync(key));

        using WebSocket pairing = await PairAsync(key, "studio", FirstCode);
        Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(pairing, FirstCode, yes: true))!.State);
        (WebSocket confirm, _) = await ProveAsync(otherKey, "laptop", RemotePurposes.Confirm);
        Assert.Equal(RemoteStates.Paired, (await ReplyAsync(confirm, FirstCode, yes: true))!.State);
        confirm.Dispose();
        JsonNode paired = (await Machine(key))!;
        Assert.Equal((false, false), ((bool)paired["connected"]!, (bool)paired["hasState"]!));
        using WebSocket back = await ConnectAsync(key, "studio", studio);
    }

    /// <summary>AC-11: the wait for a tap ends without an answer, and a late state brings nothing back.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Remove_EndsAWaitingTap_AndALateStateBringsNothingBack()
    {
        SaveBoth();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MachineWorker studio = new("StudioOnly");
        using WebSocket socket = await ConnectAsync(key, "studio", studio);
        studio.TapGate = gate.Task;
        Task<(HttpStatusCode Status, string Body)> tap =
            SendAsync(HttpMethod.Post, For(PrWatchApp.MergeRoute, key), Tap);
        await WatcherRig.WaitFor(() => Task.FromResult(!studio.Taps.IsEmpty), "the tap");
        RemoteMachine before = ((RemoteWorkers)factory.Services.GetService(typeof(RemoteWorkers))!)
            .Of(RemoteKeys.PublicText(key));
        Assert.True(before.View.HasState);

        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(key)).Status);

        Assert.Equal((HttpStatusCode.GatewayTimeout, "{\"error\":\"worker_no_answer\"}"),
            await tap.WaitAsync(WatcherRig.Bound));
        gate.SetResult();
        Assert.Null(await Machine(key));
        // A request that chose the machine before the removal finds neither the connection nor the last state.
        Assert.Equal((false, false), (before.View.Connected, before.View.HasState));
        await Assert.ThrowsAsync<WorkerLinkException>(before.GetStateAsync);
    }

    /// <summary>AC-11: a state answer held at its machine while that is removed.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Remove_DuringAHeldStateAnswer_KeepsNoState()
    {
        SaveBoth();
        TaskCompletionSource gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        MachineWorker studio = new("StudioOnly") { StateGate = gate.Task };
        using WebSocket socket = await WorkAsync(key, "studio");
        Task answering = RemoteSamples.AnswerAsync(socket, studio);
        await WatcherRig.WaitFor(() => Task.FromResult(studio.Asked > 0), "the first question");
        RemoteMachine before = ((RemoteWorkers)factory.Services.GetService(typeof(RemoteWorkers))!)
            .Of(RemoteKeys.PublicText(key));
        Task<(HttpStatusCode Status, string Body)> asking =
            SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, key));

        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(key)).Status);
        gate.SetResult();

        await answering.WaitAsync(WatcherRig.Bound);
        // Refused while it waited, or already not paired when it came in.
        Assert.Contains((await asking.WaitAsync(WatcherRig.Bound)).Status,
            new[] { HttpStatusCode.ServiceUnavailable, HttpStatusCode.GatewayTimeout, HttpStatusCode.NotFound });
        Assert.Equal((false, false), (before.View.Connected, before.View.HasState));
        Assert.Null(await Machine(key));
    }

    /// <summary>Job 1118, AC-2 and AC-11: with two real workers behind one page, a tap signed for one machine never counts
    /// on the other, and none counts without a signature.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ASignedTap_CountsOnlyOnItsOwnMachine()
    {
        SaveBoth();
        PasskeySample phone = new(CodeSample.Challenge);
        using WatcherRig studio = await RealWorker(phone);
        using WatcherRig laptop = await RealWorker(phone);
        using WebSocket first = await ConnectAsync(key, "studio", Link(studio));
        using WebSocket second = await ConnectAsync(otherKey, "laptop", Link(laptop));

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_required\"}"),
            await SendAsync(HttpMethod.Post, For(PrWatchApp.MergeRoute, key), MergeOfAlpha(null)));
        JsonNode forStudio = await ChallengeAsync(key);
        JsonNode forLaptop = await ChallengeAsync(otherKey);
        Assert.NotEqual((string)forStudio["machine"]!, (string)forLaptop["machine"]!);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_expired\"}"), await SendAsync(HttpMethod.Post,
            For(PrWatchApp.MergeRoute, key), MergeOfAlpha(Sign(phone, forLaptop, forLaptop))));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_refused\"}"), await SendAsync(HttpMethod.Post,
            For(PrWatchApp.MergeRoute, key), MergeOfAlpha(Sign(phone, forStudio, forLaptop))));
        Assert.Empty(studio.Status.Current.Taps);
        forStudio = await ChallengeAsync(key);

        (HttpStatusCode status, string body) = await SendAsync(HttpMethod.Post, For(PrWatchApp.MergeRoute, key),
            MergeOfAlpha(Sign(phone, forStudio, forStudio)));

        Assert.True(status == HttpStatusCode.OK, body);
        Assert.Equal("claude/Alpha-1", Assert.Single(studio.Status.Current.Taps).Key);
        Assert.Empty(laptop.Status.Current.Taps);
    }

    /// <summary>Job 1129, AC-2 and AC-5: a page server elsewhere changes settings and switches on with a signature,
    /// which counts on its own machine only.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ASignedSettingsChange_CountsOnlyOnItsOwnMachine()
    {
        SaveBoth();
        PasskeySample phone = new(CodeSample.Challenge);
        using WatcherRig studio = await RealWorker(phone);
        using WatcherRig laptop = await RealWorker(phone);
        studio.Change(Off);
        using WebSocket first = await ConnectAsync(key, "studio", Link(studio));
        using WebSocket second = await ConnectAsync(otherKey, "laptop", Link(laptop));
        const string Change = "{\"enabled\":true,\"pollMinutes\":9}";
        string route = For(PrWatchApp.SettingsRoute, key);

        foreach (string plain in new[] { Change, Off })
        {
            Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_required\"}"),
                await SendAsync(HttpMethod.Post, route, plain));
        }

        JsonNode forStudio = await ChallengeAsync(key);
        JsonNode forLaptop = await ChallengeAsync(otherKey);
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_expired\"}"),
            await SendAsync(HttpMethod.Post, route, SignedChange(phone, Change, forLaptop, forLaptop)));
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_refused\"}"),
            await SendAsync(HttpMethod.Post, route, SignedChange(phone, Change, forStudio, forLaptop)));
        Assert.False(studio.Settings.Current.Enabled);
        forStudio = await ChallengeAsync(key);
        int before = laptop.Settings.Current.PollMinutes;

        (HttpStatusCode status, string body) = await SendAsync(HttpMethod.Post, route,
            SignedChange(phone, Change, forStudio, forStudio));

        Assert.True(status == HttpStatusCode.OK, body);
        Assert.Equal((true, 9), (studio.Settings.Current.Enabled, studio.Settings.Current.PollMinutes));
        Assert.Equal(before, laptop.Settings.Current.PollMinutes);
        forStudio = await ChallengeAsync(key);
        const string APath = "{\"claudePath\":\"/bin/sh\"}";
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"paths_only_on_machine\"}"),
            await SendAsync(HttpMethod.Post, route, SignedChange(phone, APath, forStudio, forStudio)));
    }

    /// <summary>Job 1129, AC-10: "Turn all off" still switches off a machine with a device and one without, with the
    /// token alone.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TurnAllOff_ReachesAMachineWithADevice_AndOneWithout()
    {
        SaveBoth();
        using WatcherRig studio = await RealWorker(new PasskeySample(CodeSample.Challenge));
        using WatcherRig laptop = new();
        using WebSocket first = await ConnectAsync(key, "studio", Link(studio));
        using WebSocket second = await ConnectAsync(otherKey, "laptop", Link(laptop));
        Assert.True(studio.Settings.Current.Enabled && laptop.Settings.Current.Enabled);

        (HttpStatusCode status, string body) = await SendAsync(HttpMethod.Post, PrWatchApp.AllOffRoute, "{}");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(["off", "off"], JsonNode.Parse(body)!["workers"]!.AsArray().Select(one => (string)one!["result"]!));
        Assert.False(studio.Settings.Current.Enabled || laptop.Settings.Current.Enabled);
    }

    /// <summary>Job 1129, AC-10: only "Turn all off" sends the marker; the settings route never does, whatever a client
    /// adds.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task OnlyTurnAllOff_SendsTheMarker()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        MachineWorker worker = new("S");
        using WebSocket socket = await ConnectAsync(key, "studio", worker);

        await SendAsync(HttpMethod.Post, For(PrWatchApp.SettingsRoute, key), Off);
        await SendAsync(HttpMethod.Post, For(PrWatchApp.SettingsRoute, key), "{\"enabled\":false,\"AllOff\":true}");
        await SendAsync(HttpMethod.Post, For(PrWatchApp.SettingsRoute, key) + "&allOff=true", Off);
        await SendAsync(HttpMethod.Post, PrWatchApp.AllOffRoute, "{}");

        Assert.True(worker.Markers.Count >= 3, "changes that came: " + worker.Markers.Count);
        Assert.Equal([.. Enumerable.Repeat(false, worker.Markers.Count - 1), true], worker.Markers);
    }

    /// <summary>AC-11: a machine that got its place but wasn't told yet that it is accepted.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Remove_DuringAHandshake_EndsIt()
    {
        RemoteWorkers workers = new(factory.Clock,
            new WaitingTaps(new WaitingTapsFile(factory.CreateDataFolder()), factory.Clock));
        using FakeSocket socket = new();
        string paired = RemoteKeys.PublicText(key);
        RemotePlace place = workers.Take(paired, socket);
        TaskCompletionSource accepting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task running = place.Machine.RunAsync(place, () => accepting.Task, CancellationToken.None);

        workers.Drop(paired);
        accepting.SetResult();

        await running.WaitAsync(WatcherRig.Bound);
        Assert.Equal(WebSocketState.Aborted, socket.State);
        Assert.False(place.Machine.View.Connected);
        Assert.False(workers.Of(paired).View.Connected);
        await Assert.ThrowsAsync<WorkerLinkException>(place.Machine.GetStateAsync);
    }

    /// <summary>AC-11: the running pairing ends, whichever machine is removed.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task Remove_EndsARunningPairing()
    {
        SaveBoth();
        using ECDsa third = RemoteKeys.Create();
        using WebSocket pairing = await PairAsync(third, "mini", FirstCode);

        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(key)).Status);

        await AssertRefused(RemoteErrors.CodeEnded, pairing);
        Assert.Null((await View())["pairing"]);
        await AssertUnknownAsync(third);
    }

    /// <summary>AC-11: a list that can't be read or saved changes nothing.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("broken", RemoteErrors.WorkersUnknown)]
    [InlineData("no space", RemoteErrors.NotSaved)]
    public async Task Remove_WithoutAUsableList_ChangesNothing(string how, string error)
    {
        FakeKnownWorkers list = new(RemoteSamples.Known(key, "studio"), RemoteSamples.Known(otherKey, "laptop"));
        Pairings pairings = new(list, RemoteSamples.Random(), factory.Clock);
        Pairing running = pairings.Start(new KnownWorker { Key = "third", Name = "mini" }, out _)!;
        List<string> dropped = [];
        list.Unreadable = how == "broken";
        list.Unsavable = how == "no space";

        Assert.Equal(error, pairings.Remove(Id(key), dropped.Add));

        Assert.Empty(dropped);
        Assert.False(running.Ended.IsCompleted);
        Assert.Equal(["studio", "laptop"], pairings.Known.Select(worker => worker.Name));
        list.Unreadable = false;
        list.Unsavable = false;
        Assert.Null(pairings.Remove(Id(key), dropped.Add));
        Assert.Equal([RemoteKeys.PublicText(key)], dropped);
        Assert.Equal(RemoteErrors.CodeEnded, await running.Ended);
    }

    /// <summary>AC-11: the codes and bodies of the route; the connected machine stays.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TheRemoveRoute_RefusesABadBody_AndAListThatCantBeRead()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket socket = await ConnectAsync(key, "studio", new MachineWorker("S"));
        string good = RemoveBody(key);
        foreach (string body in new[]
        {
            "", "{", "[]", "{}", "null", "{\"worker\":null}", "{\"worker\":1}", good + new string(' ', 1024),
        })
        {
            Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\"}"),
                await SendAsync(HttpMethod.Post, PrWatchApp.RemoveWorkerRoute, body));
        }

        Assert.Equal((HttpStatusCode.NotFound, UnknownWorker),
            await SendAsync(HttpMethod.Post, PrWatchApp.RemoveWorkerRoute, "{\"worker\":\"studio\"}"));
        File.WriteAllText(Path.Combine(factory.DataFolder, KnownWorkersFile.FileName), "{");
        Assert.Equal((HttpStatusCode.InternalServerError, "{\"error\":\"workers_unknown\"}"),
            await RemoveAsync(key));
        Assert.True((bool)(await Machine(key))!["connected"]!);
    }

    // --- names, the limit and versions ---------------------------------------------------------------

    /// <summary>AC-12: refused at the start, and again before saving.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task ANameOfAnotherMachine_IsRefused()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));

        (WebSocket socket, RemoteNews? news) = await ProveAsync(otherKey, "STUDIO", RemotePurposes.Pair);
        socket.Dispose();
        AssertRefused(RemoteErrors.NameTaken, news);
        Assert.Null((await View())["pairing"]);

        // The machine may keep its own name.
        using WebSocket same = await PairAsync(key, "Studio", FirstCode);
        Assert.Equal(RemoteStates.Paired, (await ReplyAsync(same, FirstCode, yes: true))!.State);

        // The name is taken while the code is open: the list is read again before it is saved.
        FakeKnownWorkers list = new(RemoteSamples.Known(key, "studio"));
        Pairings pairings = new(list, RemoteSamples.Random(), factory.Clock);
        Pairing late = pairings.Start(RemoteSamples.Known(otherKey, "laptop"), out _)!;
        list.Workers = [RemoteSamples.Known(key, "Laptop")];
        RemoteReply yes = new() { Code = late.Code, Yes = true };
        pairings.Answer(late, yes);
        Assert.Equal(RemoteErrors.NameTaken, pairings.Confirm(late, RemoteKeys.PublicText(key), yes));
        Assert.Equal(["Laptop"], list.Workers.Select(worker => worker.Name));
    }

    /// <summary>AC-12: equal names of an older list both keep working.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task EqualNamesInTheList_KeepWorking()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"),
            RemoteSamples.Known(otherKey, "studio"));
        using WebSocket first = await ConnectAsync(key, "studio", new MachineWorker("FirstOnly"));
        using WebSocket second = await ConnectAsync(otherKey, "studio", new MachineWorker("SecondOnly"));

        Assert.Contains("FirstOnly", (await SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, key))).Body,
            StringComparison.Ordinal);
        Assert.Contains("SecondOnly", (await SendAsync(HttpMethod.Get, For(PrWatchApp.PrsRoute, otherKey))).Body,
            StringComparison.Ordinal);
        Assert.Equal(new[] { Id(key), Id(otherKey) }.Order(StringComparer.Ordinal),
            (await View())["workers"]!.AsArray().Select(one => (string)one!["id"]!));
    }

    /// <summary>AC-13: the 20th is paired, the 21st refused, and all 20 are connected at once.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TwentyMachines_ArePairedAndConnected_AndNoMore()
    {
        ECDsa[] keys = [.. Enumerable.Range(0, Pairings.MaxPaired).Select(_ => RemoteKeys.Create())];
        List<WebSocket> sockets = [];
        try
        {
            RemoteSamples.SaveKnown(factory.DataFolder,
                [.. keys[..^1].Select((one, index) => RemoteSamples.Known(one, "mac-" + index))]);
            using (WebSocket last = await PairAsync(keys[^1], "mac-19", FirstCode))
            {
                Assert.Equal(RemoteStates.Waiting, (await ReplyAsync(last, FirstCode, yes: true))!.State);
                (WebSocket confirm, _) = await ProveAsync(keys[0], "mac-0", RemotePurposes.Confirm);
                Assert.Equal(RemoteStates.Paired, (await ReplyAsync(confirm, FirstCode, yes: true))!.State);
                confirm.Dispose();
            }

            Assert.Equal(20, new KnownWorkersFile(factory.DataFolder).Read()!.Value.Length);
            (WebSocket refused, RemoteNews? news) = await ProveAsync(otherKey, "one-more", RemotePurposes.Pair);
            refused.Dispose();
            AssertRefused(RemoteErrors.TooManyWorkers, news);

            for (int index = 0; index < keys.Length; index++)
            {
                sockets.Add(await ConnectAsync(keys[index], "mac-" + index, new MachineWorker("M" + index)));
            }

            Assert.Equal(20, (await View())["workers"]!.AsArray().Count(one => (bool)one!["connected"]!));
            using WebSocket again = await PairAsync(keys[3], "renamed", SecondCode);
        }
        finally
        {
            sockets.ForEach(socket => socket.Dispose());
            foreach (ECDsa one in keys)
            {
                one.Dispose();
            }
        }
    }

    /// <summary>AC-13: a list from before the limit is still read, and refuses a new key.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public void AListOf50Machines_IsStillRead()
    {
        KnownWorker[] many = [.. Enumerable.Range(0, 50).Select(index =>
        {
            using ECDsa one = RemoteKeys.Create();
            return RemoteSamples.Known(one, "mac-" + index);
        })];
        RemoteSamples.SaveKnown(factory.DataFolder, many);
        KnownWorkersFile file = new(factory.DataFolder);
        Pairings pairings = new(file, RemoteSamples.Random(), factory.Clock);

        Assert.Equal(50, pairings.Known.Length);
        Assert.Null(pairings.Start(RemoteSamples.Known(key, "new"), out string error));
        Assert.Equal(RemoteErrors.TooManyWorkers, error);
        Assert.NotNull(pairings.Start(many[7] with { Name = "renamed" }, out _));
    }

    /// <summary>Job 1140, AC-9: the last refusal for each side is told for 2 minutes, both can be told at once, and
    /// connected machines stay.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AnotherNumber_IsToldFor2Minutes_ForEachSide()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"));
        using WebSocket socket = await ConnectAsync(key, "studio", new MachineWorker("S"));
        Assert.Equal((null, null), await OlderAsync());

        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(null));
        DateTimeOffset first = factory.Clock.GetUtcNow();
        Assert.Equal((first, null), await OlderAsync());
        factory.Clock.Advance(TimeSpan.FromMinutes(1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => OpenAsync(LinkProtocol.Number + 1));
        DateTimeOffset second = factory.Clock.GetUtcNow();
        Assert.Equal((first, second), await OlderAsync());

        factory.Clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.Equal((first, second), await OlderAsync());
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal((null, second), await OlderAsync());
        factory.Clock.Advance(TimeSpan.FromMinutes(1) - TimeSpan.FromTicks(1));
        Assert.Equal((null, second), await OlderAsync());
        factory.Clock.Advance(TimeSpan.FromTicks(1));
        Assert.Equal((null, null), await OlderAsync());
        Assert.True((bool)(await Machine(key))!["connected"]!);
    }

    /// <summary>Job 1140, AC-1: a worker of an older or newer version with the page's number connects, and a signed tap
    /// and a signed settings change are carried out.</summary>
    [NotWindowsTheory(SkipReasons.Remote)]
    [InlineData("0.0.1")]
    [InlineData("99.0.0")]
    public async Task AWorkerOfAnotherVersion_WithTheSameNumber_Works(string version)
    {
        PasskeySample phone = new(CodeSample.Challenge);
        using WatcherRig rig = await RealWorker(phone);
        string folder = RemoteSamples.NewFolder();
        try
        {
            RemoteFiles files = new(folder);
            using ECDsa its = files.ReadOrMakeKey()!;
            Assert.True(files.SaveTarget(address, "studio"));
            RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(its, "studio"));
            WorkerLink link = Link(rig);
            using CancellationTokenSource stop = new();
            using PageConnection connection = new(() => link, Path.Combine(folder, "none"), DevOptions.DefaultPort,
                new FakeClock(FakeClock.DefaultNow), NullLogger.Instance)
            {
                Files = files,
                OpenRemote = (to, number, _) => LinkTries.OpenAsync(factory.Server, to.Host, RemoteProtocol.Route,
                    number, headers => headers["PRWatch-Version"] = version),
            };
            await connection.ConnectAsync(stop.Token).WaitAsync(WatcherRig.Bound);
            Task serving = connection.ServeAsync(stop.Token);
            await WaitForMachine(its, connected: true);

            JsonNode open = await ChallengeAsync(its);
            (HttpStatusCode status, string body) = await SendAsync(HttpMethod.Post, For(PrWatchApp.MergeRoute, its),
                MergeOfAlpha(Sign(phone, open, open)));
            Assert.True(status == HttpStatusCode.OK, body);
            open = await ChallengeAsync(its);
            (status, body) = await SendAsync(HttpMethod.Post, For(PrWatchApp.SettingsRoute, its),
                SignedChange(phone, "{\"pollMinutes\":9}", open, open));
            Assert.True(status == HttpStatusCode.OK, body);

            Assert.Equal("claude/Alpha-1", Assert.Single(rig.Status.Current.Taps).Key);
            Assert.Equal(9, rig.Settings.Current.PollMinutes);
            Assert.Equal((null, null), await OlderAsync());
            await stop.CancelAsync();
            await serving.WaitAsync(WatcherRig.Bound);
        }
        finally
        {
            RemoteSamples.Delete(folder);
        }
    }

    // --- helpers for several machines ----------------------------------------------------------------

    /// <summary>When a worker that is too old, and one that the page is too old for, was refused last.</summary>
    private async Task<(DateTimeOffset? Worker, DateTimeOffset? Page)> OlderAsync()
    {
        JsonNode view = await View();
        return ((DateTimeOffset?)view["olderWorkerAt"], (DateTimeOffset?)view["olderPageAt"]);
    }

    private static string Id(ECDsa of)
    {
        return RemoteSamples.Known(of, "any").GetId();
    }

    private static string For(string route, ECDsa with)
    {
        return route + "?worker=" + Id(with);
    }

    private static string RemoveBody(ECDsa of)
    {
        return "{\"worker\":\"" + Id(of) + "\"}";
    }

    private static StringContent Json(string body)
    {
        return new StringContent(body, Encoding.UTF8, "application/json");
    }

    private static IEnumerable<(HttpMethod Method, string Route)> Routes()
    {
        return StateRoutes.Select(route => (HttpMethod.Get, route))
            .Concat(TapRoutes.Append(PrWatchApp.SettingsRoute).Select(route => (HttpMethod.Post, route)));
    }

    private void SaveBoth()
    {
        RemoteSamples.SaveKnown(factory.DataFolder, RemoteSamples.Known(key, "studio"),
            RemoteSamples.Known(otherKey, "laptop"));
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpMethod method, string route,
        string? body = null)
    {
        using HttpRequestMessage request = new(method, route);
        if (method == HttpMethod.Post)
        {
            request.Content = Json(body ?? "");
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>A machine with pull request Alpha-1 and <paramref name="phone"/> registered.</summary>
    private static async Task<WatcherRig> RealWorker(PasskeySample phone)
    {
        WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        await rig.Poll();
        FaceIdSetup.Make(rig, "a device", phone);
        return rig;
    }

    private static WorkerLink Link(WatcherRig rig)
    {
        return new WorkerLink(rig.Settings, rig.Status, rig.Ledger, new UpdateLock(rig.DataFolder), rig.Watcher,
            rig.Clock, new DeviceRequests(rig.DataFolder, "mac", rig.Clock, DeviceRandom.Secure),
            new UsedTaps(rig.DataFolder, rig.Clock));
    }

    private async Task<JsonNode> ChallengeAsync(ECDsa of)
    {
        (HttpStatusCode status, string body) = await SendAsync(HttpMethod.Post, For(PrWatchApp.ChallengeRoute, of));
        Assert.True(status == HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!;
    }

    /// <summary>Signs the merge of Alpha-1 with the challenge of one answer and the machine of another.</summary>
    private static JsonObject Sign(PasskeySample phone, JsonNode challengeOf, JsonNode machineOf)
    {
        string challenge = (string)challengeOf["challenge"]!;
        PrRequest request = new(RootKinds.Claude, PrActions.Merge, "Alpha", 1, WatcherRig.ShaA, Consent: false);
        return phone.FaceId(challenge, PasskeyRules.TapHash(request, (Guid)machineOf["machine"]!, challenge));
    }

    /// <summary>A signed settings change with the challenge of one answer and the machine of another.</summary>
    private static string SignedChange(PasskeySample phone, string change, JsonNode challengeOf, JsonNode machineOf)
    {
        string challenge = (string)challengeOf["challenge"]!;
        byte[] hash = PasskeyRules.SettingsHash(Encoding.UTF8.GetBytes(change), (Guid)machineOf["machine"]!, challenge);
        return new JsonObject { ["change"] = change, ["faceId"] = phone.FaceId(challenge, hash) }.ToJsonString();
    }

    private static string MergeOfAlpha(JsonObject? faceId)
    {
        JsonObject body = new()
        {
            ["root"] = RootKinds.Claude,
            ["project"] = "Alpha",
            ["number"] = 1,
            ["headSha"] = WatcherRig.ShaA,
        };
        if (faceId is not null)
        {
            body["faceId"] = faceId;
        }

        return body.ToJsonString();
    }

    private Task<(HttpStatusCode Status, string Body)> RemoveAsync(ECDsa of)
    {
        return SendAsync(HttpMethod.Post, PrWatchApp.RemoveWorkerRoute, RemoveBody(of));
    }

    /// <summary>The machine as the page sees it, or <c>null</c> when it isn't paired.</summary>
    private async Task<JsonNode?> Machine(ECDsa of)
    {
        string id = Id(of);
        return (await View())["workers"]!.AsArray().FirstOrDefault(one => (string)one!["id"]! == id);
    }

    private Task WaitForMachine(ECDsa of, bool connected)
    {
        return WatcherRig.WaitFor(async () => await Machine(of) is { } one && (bool)one["connected"]! == connected,
            connected ? "the machine" : "the end of its connection");
    }

    /// <summary>A connected machine that answers from <paramref name="worker"/> and whose first state is
    /// known.</summary>
    private async Task<WebSocket> ConnectAsync(ECDsa with, string name, IWorkerLink worker)
    {
        (WebSocket socket, RemoteNews? news) = await ProveAsync(with, name, RemotePurposes.Work);
        Assert.Equal(RemoteStates.Accepted, news!.State);
        _ = RemoteSamples.AnswerAsync(socket, worker);
        await WaitForMachine(with, connected: true);
        await WatcherRig.WaitFor(
            async () => worker is not MachineWorker { Asked: 0 } && (bool)(await Machine(with))!["hasState"]!,
            "the first state");
        return socket;
    }

    /// <summary>A list of paired workers that can't be read or saved on demand.</summary>
    private sealed class FakeKnownWorkers : IKnownWorkers
    {
        public FakeKnownWorkers(params KnownWorker[] workers)
        {
            Workers = [.. workers];
        }

        public ImmutableArray<KnownWorker> Workers { get; set; }

        public bool Unreadable { get; set; }

        public bool Unsavable { get; set; }

        public ImmutableArray<KnownWorker>? Read()
        {
            return Unreadable ? null : Workers;
        }

        public bool Save(ImmutableArray<KnownWorker> workers)
        {
            if (Unsavable)
            {
                return false;
            }

            Workers = workers;
            return true;
        }
    }
}
