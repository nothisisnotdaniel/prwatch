using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>What the page server does with taps for a worker that is away (<c>docs/waiting-taps.md</c>): its routes,
/// its file <c>waiting-taps.json</c> and when it sends them, in the in-memory host with a stand-in for the worker. No
/// test opens a port; the clock is a fake. <see cref="RemoteWorkerTests"/> has the same for several machines.</summary>
[UnsupportedOSPlatform("windows")]
public sealed class WaitingTapsRouteTests : IDisposable
{
    private const string NotRunning = "{\"error\":\"worker_not_running\"}";

    private const string None = "{\"taps\":[]}";

    private const int PrivateFileMode = 0x180;

    private const string Live = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\""
        + WatcherRig.ShaA + "\",\"consent\":false}";

    private readonly RequestTests.CapturingLog log = new();

    private readonly TapWorker worker = new();

    private readonly string folder =
        Path.Combine(Path.GetTempPath(), "prwatch-test-" + Guid.NewGuid().ToString("N"));

    /// <summary>The page server on <see cref="folder"/>, until <see cref="RestartPage"/> makes another.</summary>
    private PrWatchFactory factory;

    private HttpClient client;

    public WaitingTapsRouteTests()
    {
        factory = NewPage();
        client = factory.CreateTokenClient();
    }

    private string TapsFile => Path.Combine(factory.DataFolder, WaitingTapsFile.FileName);

    private DateTimeOffset Now => factory.Clock.GetUtcNow();

    public void Dispose()
    {
        client.Dispose();
        factory.Dispose();
        Directory.Delete(folder, recursive: true);
    }

    // --- a restart (AC-3) ----------------------------------------------------------------------------

    /// <summary>AC-3, AC-11: and the oldest goes first.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WaitingTaps_SurviveARestartOfThePageServer_AndReachTheWorkerAfterIt()
    {
        string merge = Sample.Tap("Gamma", 7, Now - TimeSpan.FromSeconds(1), root: RootKinds.Game, consent: null);
        string consent = Sample.Tap("Beta", 2, Now - TimeSpan.FromSeconds(2), consent: true);
        string review = Sample.Tap("Alpha", 1, Now - TimeSpan.FromSeconds(3));
        await Keep(merge, PrWatchApp.MergeRoute);
        await Keep(consent);
        await Keep(review);
        string before = (await Get()).Body;

        RestartPage();

        Assert.Equal((HttpStatusCode.OK, before), await Get());
        using WebSocket socket = await ConnectAsync();
        await WaitForNone();
        Assert.Equal(["review " + review, "review " + consent, "merge " + merge], worker.Taps);
    }

    // --- the challenge route (AC-8) ------------------------------------------------------------------

    /// <summary>AC-8.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WhileTheWorkerIsAway_TheChallengeRoute_AnswersWhatItLastSaid_FromMemoryOnly()
    {
        Assert.Equal((HttpStatusCode.ServiceUnavailable, NotRunning), await Post(PrWatchApp.ChallengeRoute, ""));
        await SeeStateAndLeave();

        (HttpStatusCode status, string body) = await Post(PrWatchApp.ChallengeRoute, "");

        WaitingSetup setup = LinkSamples.WaitingSetup();
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("{\"waiting\":true,\"address\":\"" + setup.Address + "\",\"machine\":\"" + setup.Machine
            + "\",\"credentials\":[\"" + setup.Credentials[0] + "\"]}", body);
        Assert.DoesNotContain(Directory.EnumerateFiles(factory.TempFolder, "*", SearchOption.AllDirectories),
            file => File.ReadAllText(file).Contains(setup.Machine.ToString(), StringComparison.OrdinalIgnoreCase));

        RestartPage();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, NotRunning), await Post(PrWatchApp.ChallengeRoute, ""));
    }

    /// <summary>AC-7, AC-8: a worker that is there gives the challenge itself, and one that can't have a tap signed
    /// leaves nothing.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheChallengeRoute_AsksAWorkerThatIsThere_AndKeepsNoSetupWithoutADevice()
    {
        worker.Setup = null;
        using (WebSocket socket = await ConnectAsync())
        {
            Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, PrWatchApp.StatusRoute)).Status);
            (HttpStatusCode status, string body) = await Post(PrWatchApp.ChallengeRoute, "");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Equal(TapWorker.Challenge, (string?)JsonNode.Parse(body)!["challenge"]);
            Assert.DoesNotContain("waiting", body, StringComparison.Ordinal);
        }

        await WaitForNoWorker();
        Assert.Equal((HttpStatusCode.ServiceUnavailable, NotRunning), await Post(PrWatchApp.ChallengeRoute, ""));
    }

    // --- keeping a tap (AC-9, AC-10, AC-12) ----------------------------------------------------------

    /// <summary>AC-9, AC-12: the file's exact keys and mode.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AWaitingTap_IsSaved_AndAnsweredWith202()
    {
        (HttpStatusCode status, string body) = await Post(PrWatchApp.ReviewRoute,
            Sample.Tap("Alpha", 1, Now, consent: true, id: 5));

        Assert.Equal(HttpStatusCode.Accepted, status);
        Assert.Equal("{\"root\":\"claude\",\"action\":\"review\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\""
            + WatcherRig.ShaA + "\",\"waiting\":true}", body);
        Assert.Equal(PrivateFileMode, RemoteSamples.Mode(TapsFile));
        JsonNode kept = Assert.Single(FileTaps())!;
        Assert.Equal(
            ["worker", "root", "project", "number", "action", "commit", "id", "tappedAt", "faceId", "error", "endedAt"],
            kept.AsObject().Select(property => property.Key));
        Assert.Equal((null, "consent", WatcherRig.ShaA, Sample.Id(5), null, null), ((string?)kept["worker"],
            (string)kept["action"]!, (string)kept["commit"]!, (string)kept["id"]!, (string?)kept["error"],
            (string?)kept["endedAt"]));
        Assert.Equal(["challenge", "credentialId", "authenticatorData", "clientDataJson", "signature"],
            kept["faceId"]!.AsObject().Select(property => property.Key));
    }

    /// <summary>AC-9: a worker that is there gets it at once; the clock stands still.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AWaitingTapWhileTheWorkerIsBack_IsSentAtOnce()
    {
        using WebSocket socket = await ConnectAsync();
        string tap = Sample.Tap("Alpha", 1, Now, signed: false);

        await Keep(tap);

        await WaitForNone();
        Assert.Equal(["review " + tap], worker.Taps);
    }

    /// <summary>AC-9, AC-10: a wrong form, and a Cancel that would wait.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("cancel")]
    [InlineData("no id")]
    [InlineData("null")]
    [InlineData("other challenge")]
    [InlineData("more")]
    [InlineData("no consent")]
    public async Task AWrongForm_IsRefused_AndNothingIsKept(string what)
    {
        JsonObject body = JsonNode.Parse(Sample.Tap("Alpha", 1, Now))!.AsObject();
        switch (what)
        {
            case "cancel":
                body.Remove("consent");
                break;
            case "no id":
                body["waiting"]!.AsObject().Remove("id");
                break;
            case "null":
                body["waiting"] = null;
                break;
            case "other challenge":
                body["faceId"]!["challenge"] = Sample.Id(200);
                break;
            case "more":
                body["title"] = "x";
                break;
            default:
                body.Remove("consent");
                break;
        }

        Assert.Equal((HttpStatusCode.BadRequest, "{\"error\":\"invalid_request\"}"),
            await Post(what == "cancel" ? PrWatchApp.CancelRoute : PrWatchApp.ReviewRoute, body.ToJsonString()));

        Assert.False(File.Exists(TapsFile));
    }

    /// <summary>AC-9: five minutes to the millisecond, in both directions.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(300_000, true)]
    [InlineData(-300_000, true)]
    [InlineData(300_001, false)]
    [InlineData(-300_001, false)]
    public async Task ATapWhoseTimeIsFarOff_IsRefused(int milliseconds, bool isKept)
    {
        (HttpStatusCode status, string body) = await Post(PrWatchApp.ReviewRoute,
            Sample.Tap("Alpha", 1, Now + TimeSpan.FromMilliseconds(milliseconds)));

        Assert.Equal(isKept ? HttpStatusCode.Accepted : HttpStatusCode.Conflict, status);
        Assert.Equal(isKept, File.Exists(TapsFile));
        Assert.Equal(!isKept, body == "{\"error\":\"tap_clock\"}");
    }

    /// <summary>AC-9.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ASecondTapForThePullRequest_IsRefusedWhileOneWaits()
    {
        await Keep(Sample.Tap("Alpha", 1, Now));
        string before = File.ReadAllText(TapsFile);

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"tap_waiting\"}"),
            await Post(PrWatchApp.MergeRoute, Sample.Tap("Alpha", 1, Now, consent: null)));

        Assert.Equal(before, File.ReadAllText(TapsFile));
        await Keep(Sample.Tap("Alpha", 1, Now, root: RootKinds.Game));
    }

    /// <summary>AC-9.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task MoreThanAHundredTaps_AreRefused()
    {
        for (int number = 1; number <= WaitingTaps.MaxTaps; number++)
        {
            await Keep(Sample.Tap("Alpha", number, Now));
        }

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"too_many_waiting\"}"),
            await Post(PrWatchApp.ReviewRoute, Sample.Tap("Alpha", WaitingTaps.MaxTaps + 1, Now)));

        Assert.Equal(WaitingTaps.MaxTaps, FileTaps().Count);
    }

    /// <summary>AC-9, AC-12, AC-13: a file that can't be read is never overwritten and nothing is sent from
    /// it.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("broken")]
    [InlineData("link")]
    [InlineData("dangling link")]
    [InlineData("folder")]
    [InlineData("wrong mode")]
    [InlineData("unknown key")]
    [InlineData("unknown action")]
    [InlineData("a signature after the end")]
    public async Task AnUnusableFile_StaysAsItIs(string how)
    {
        await Keep(Sample.Tap("Alpha", 1, Now));
        string good = File.ReadAllText(TapsFile);
        switch (how)
        {
            case "unknown key":
                File.WriteAllText(TapsFile, good.Replace("\"project\"", "\"title\":\"x\",\"project\"",
                    StringComparison.Ordinal));
                break;
            case "unknown action":
                File.WriteAllText(TapsFile, good.Replace("\"review\"", "\"cancel\"", StringComparison.Ordinal));
                break;
            case "a signature after the end":
                File.WriteAllText(TapsFile, good.Replace("\"error\":null,\"endedAt\":null",
                    "\"error\":\"stale_request\",\"endedAt\":\"2026-11-26T10:00:00+00:00\"",
                    StringComparison.Ordinal));
                break;
            default:
                RemoteSamples.Spoil(factory.DataFolder, WaitingTapsFile.FileName, how);
                break;
        }

        string? before = Content();
        Assert.True(how is "dangling link" or "folder" || before is not null);

        Assert.Equal((HttpStatusCode.InternalServerError, "{\"error\":\"waiting_unreadable\"}"), await Get());
        Assert.Equal((HttpStatusCode.InternalServerError, "{\"error\":\"not_saved\"}"),
            await Post(PrWatchApp.ReviewRoute, Sample.Tap("Beta", 2, Now)));
        using WebSocket socket = await ConnectAsync();
        // The worker took a live tap, so the page server would forget an ended one of the same pull request.
        Assert.Equal(HttpStatusCode.OK, (await Post(PrWatchApp.ReviewRoute, Live)).Status);

        Assert.Equal(["review " + Live], worker.Taps);
        Assert.Equal(before, Content());
        Assert.Equal(how is "link" or "dangling link", new FileInfo(TapsFile).LinkTarget is not null);

        string? Content()
        {
            return how != "dangling link" && File.Exists(TapsFile) ? File.ReadAllText(TapsFile) : null;
        }
    }

    /// <summary>AC-10: as before this job.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WhileTheWorkerIsAway_NothingWithoutWaitingIsKept()
    {
        await SeeStateAndLeave();

        foreach ((string route, string body) in new[]
        {
            (PrWatchApp.ReviewRoute, Live), (PrWatchApp.MergeRoute, Live), (PrWatchApp.CancelRoute, Live),
            (PrWatchApp.SettingsRoute, "{\"enabled\":false}"),
        })
        {
            Assert.Equal((HttpStatusCode.ServiceUnavailable, NotRunning), await Post(route, body));
        }

        Assert.Equal((HttpStatusCode.OK, None), await Get());
        Assert.False(File.Exists(TapsFile));
    }

    /// <summary>AC-10: the worker may have taken it.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ALiveTapWithoutAnAnswer_IsNotKept()
    {
        worker.Answer = _ => null;
        using WebSocket socket = await ConnectAsync();
        Task<(HttpStatusCode Status, string Body)> tapping = Post(PrWatchApp.ReviewRoute, Live);
        await WatcherRig.WaitFor(() => Task.FromResult(!worker.Taps.IsEmpty), "the tap at the worker");
        socket.Dispose();

        Assert.Equal((HttpStatusCode.GatewayTimeout, "{\"error\":\"worker_no_answer\"}"),
            await tapping.WaitAsync(WatcherRig.Bound));

        Assert.False(File.Exists(TapsFile));
    }

    // --- sending (AC-11, AC-12) ----------------------------------------------------------------------

    /// <summary>AC-11: <c>not_yet</c> and an answer no worker gives keep the tap, and it goes again 10 seconds
    /// later.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(RequestErrors.NotYet)]
    [InlineData("something_else")]
    public async Task ATapThatCannotCountYet_IsSentEveryTenSeconds(string code)
    {
        worker.Answer = _ =>
        {
            // The time limit of this answer ends 10 seconds after it was asked for: now it differs from the next try.
            factory.Clock.Advance(TimeSpan.FromMilliseconds(1));
            return new RequestAnswer { Error = code };
        };
        await Keep(Sample.Tap("Alpha", 1, Now, id: 1));
        using WebSocket socket = await ConnectAsync();
        for (int sent = 1; sent <= 3; sent++)
        {
            await WaitForTry(sent);
            Assert.Equal("waiting", await State());
            factory.Clock.Advance(WaitingTaps.SendEvery);
        }

        await WaitForTry(4);
        worker.Answer = null;
        factory.Clock.Advance(WaitingTaps.SendEvery);

        await WaitForNone();
        Assert.Equal(5, worker.Taps.Count);
        Assert.Single(worker.Taps.Distinct());
    }

    /// <summary>AC-11: no answer keeps it for the next connection, and the next tap isn't sent first.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ATapWithoutAnAnswer_IsSentAgainOnTheNextConnection()
    {
        string older = Sample.Tap("Alpha", 1, Now - TimeSpan.FromSeconds(1));
        string newer = Sample.Tap("Beta", 2, Now);
        await Keep(newer);
        await Keep(older);
        worker.Answer = _ => null;
        using (WebSocket lost = await OpenAsync())
        {
            await WatcherRig.WaitFor(() => Task.FromResult(!worker.Taps.IsEmpty), "the first tap");
        }

        await WaitForNoWorker();
        Assert.Equal(["review " + older], worker.Taps);
        Assert.Equal(2, FileTaps().Count(tap => tap!["error"] is null));

        worker.Answer = null;
        using WebSocket socket = await OpenWhenFreeAsync();
        await WaitForNone();
        Assert.Equal(["review " + older, "review " + older, "review " + newer], worker.Taps);
    }

    /// <summary>AC-11, AC-12: a final code ends the tap; its signature goes at once and the rest a day later.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ARefusedTap_Ends_LosesItsSignature_AndGoesADayLater()
    {
        worker.Answer = _ => new RequestAnswer { Error = RequestErrors.Stale };
        await Keep(Sample.Tap("Alpha", 1, Now));
        using WebSocket socket = await ConnectAsync();
        await WatcherRig.WaitFor(async () => await State() == "ended", "the end of the tap");

        JsonNode tap = Assert.Single(FileTaps())!;
        Assert.Equal((null, "stale_request"), (tap["faceId"], (string)tap["error"]!));
        DateTimeOffset ended = (DateTimeOffset)tap["endedAt"]!;
        factory.Clock.Advance(ended + TimeSpan.FromHours(24) - TimeSpan.FromMilliseconds(1) - Now);
        Assert.Equal("ended", await State());
        factory.Clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal((HttpStatusCode.OK, None), await Get());
        Assert.Empty(FileTaps());
        Assert.Single(worker.Taps);
    }

    /// <summary>AC-12: the next tap for the pull request takes its place, whether it waits or not.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndedTap_GoesWithTheNextOneForThatPullRequest(bool waits)
    {
        worker.Answer = _ => new RequestAnswer { Error = RequestErrors.Stale };
        await Keep(Sample.Tap("Alpha", 1, Now));
        await Keep(Sample.Tap("Beta", 2, Now));
        using WebSocket socket = await ConnectAsync();
        await WatcherRig.WaitFor(() => Task.FromResult(FileTaps().All(tap => tap!["error"] is not null)), "both ends");
        worker.Answer = _ => waits ? new RequestAnswer { Error = RequestErrors.NotYet } : null;
        if (waits)
        {
            await Keep(Sample.Tap("Alpha", 1, Now));
        }
        else
        {
            worker.Answer = null;
            Assert.Equal(HttpStatusCode.OK, (await Post(PrWatchApp.ReviewRoute, Live)).Status);
        }

        Assert.Equal(waits ? ["Beta ended", "Alpha waiting"] : ["Beta ended"],
            FileTaps().Select(tap => tap!["project"] + (tap["error"] is null ? " waiting" : " ended")));
    }

    /// <summary>AC-4, AC-11: at 24 hours the tap expires, without a worker too, and is never sent.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ATapThatWaited24Hours_HasExpired_AndIsNotSent()
    {
        DateTimeOffset at = Now;
        await Keep(Sample.Tap("Alpha", 1, at));
        factory.Clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromMilliseconds(1));
        Assert.Equal("waiting", await State());
        factory.Clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal("expired", await State());
        Assert.Null(Assert.Single(FileTaps())!["faceId"]);
        await Keep(Sample.Tap("Beta", 2, Now));
        using WebSocket socket = await ConnectAsync();
        await WatcherRig.WaitFor(() => Task.FromResult(FileTaps().Count == 1), "the other tap's end");
        Assert.Contains("Beta", Assert.Single(worker.Taps), StringComparison.Ordinal);
    }

    /// <summary>AC-12.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task NothingSecretOfATap_IsLogged()
    {
        await Keep(Sample.Tap("Alpha", 1, Now, id: 9));
        await Keep(Sample.Tap("Beta", 2, Now, id: 10));
        worker.Answer = command => Encoding.UTF8.GetString(command.Body).Contains("Beta", StringComparison.Ordinal)
            ? new RequestAnswer { Error = RequestErrors.FaceIdRefused }
            : new RequestAnswer { Accepted = LinkSamples.Request() };
        using WebSocket socket = await ConnectAsync();
        await WatcherRig.WaitFor(() => Task.FromResult(FileTaps() is [{ } tap] && tap["error"] is not null),
            "both answers");

        Assert.NotEmpty(log.Lines);
        Assert.All([Sample.Id(9), Sample.Id(10), Sample.Credential, Sample.Signature],
            secret => Assert.DoesNotContain(log.Lines, line => line.Contains(secret, StringComparison.Ordinal)));
    }

    // --- showing the taps (AC-13) --------------------------------------------------------------------

    /// <summary>AC-13: without a worker and without a state.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheRoute_ShowsEachTap_WithoutItsSignatureAndId()
    {
        Assert.Equal((HttpStatusCode.OK, None), await Get());
        DateTimeOffset at = Now;
        await Keep(Sample.Tap("Alpha", 1, at, consent: true));

        (HttpStatusCode status, string body) = await Get();

        Assert.Equal(HttpStatusCode.OK, status);
        JsonObject tap = Assert.Single(JsonNode.Parse(body)!["taps"]!.AsArray())!.AsObject();
        Assert.Equal(
            ["root", "project", "number", "action", "commit", "tappedAt", "expiresAt", "state", "error"],
            tap.Select(property => property.Key));
        Assert.Equal(("claude", "Alpha", 1, "consent", WatcherRig.ShaA),
            ((string)tap["root"]!, (string)tap["project"]!, (int)tap["number"]!, (string)tap["action"]!,
                (string)tap["commit"]!));
        Assert.Equal((at, at + TimeSpan.FromHours(24), "waiting", null), ((DateTimeOffset)tap["tappedAt"]!,
            (DateTimeOffset)tap["expiresAt"]!, (string)tap["state"]!, (string?)tap["error"]));
    }

    /// <summary>AC-13.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheRoute_NeedsTheToken()
    {
        using HttpClient bare = factory.CreateClient();
        using HttpResponseMessage response = await bare.GetAsync(PrWatchApp.WaitingTapsRoute);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // --- helpers -------------------------------------------------------------------------------------

    private void Log(IServiceCollection services)
    {
        services.AddSingleton<ILoggerProvider>(log);
    }

    private PrWatchFactory NewPage()
    {
        return new PrWatchFactory(folder, ownsFolder: false) { WithoutWorker = true, TestServices = Log };
    }

    /// <summary>A new page server on the same folder.</summary>
    private void RestartPage()
    {
        client.Dispose();
        factory.Dispose();
        factory = NewPage();
        client = factory.CreateTokenClient();
    }

    private async Task Keep(string body, string route = PrWatchApp.ReviewRoute)
    {
        (HttpStatusCode status, string answer) = await Post(route, body);
        Assert.True(status == HttpStatusCode.Accepted, answer);
    }

    private Task<(HttpStatusCode Status, string Body)> Get()
    {
        return Send(HttpMethod.Get, PrWatchApp.WaitingTapsRoute);
    }

    private Task<(HttpStatusCode Status, string Body)> Post(string route, string body)
    {
        return Send(HttpMethod.Post, route, body);
    }

    private async Task<(HttpStatusCode Status, string Body)> Send(HttpMethod method, string route, string? body = null)
    {
        using HttpRequestMessage request = new(method, route);
        if (body is not null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>The state of the only tap.</summary>
    private async Task<string> State()
    {
        return (string)Assert.Single(JsonNode.Parse((await Get()).Body)!["taps"]!.AsArray())!["state"]!;
    }

    private JsonArray FileTaps()
    {
        return JsonNode.Parse(File.ReadAllBytes(TapsFile))!["taps"]!.AsArray();
    }

    /// <summary>Connects <see cref="worker"/> and waits until it answers.</summary>
    private async Task<WebSocket> ConnectAsync()
    {
        WebSocket socket = await OpenAsync();
        await WatcherRig.WaitFor(
            async () => (await Send(HttpMethod.Get, PrWatchApp.StatusRoute)).Status == HttpStatusCode.OK, "the worker");
        return socket;
    }

    /// <summary>Connects <see cref="worker"/> as the worker program does, and asks it nothing: it answers one call
    /// after the other, so behind a tap that it never answers a question for its state would wait for ever.</summary>
    private async Task<WebSocket> OpenAsync()
    {
        WebSocketClient sockets = factory.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            request.Headers.Authorization = "Bearer " + factory.ReadToken();
            request.Headers[LinkProtocol.NumberHeader] = LinkNumber.Text(LinkProtocol.Number);
        };
        WebSocket socket = await sockets.ConnectAsync(new Uri("ws://127.0.0.1:8101" + LinkProtocol.Route),
            CancellationToken.None);
        _ = RemoteSamples.AnswerAsync(socket, worker);
        return socket;
    }

    /// <summary>Connects <see cref="worker"/> again. The page server shows the end of a connection just before its place
    /// is free, and answers 409 until then.</summary>
    private async Task<WebSocket> OpenWhenFreeAsync()
    {
        WebSocket? socket = null;
        await WatcherRig.WaitFor(async () =>
        {
            try
            {
                socket = await OpenAsync();
                return true;
            }
            catch (InvalidOperationException error) when (error.Message.Contains("409", StringComparison.Ordinal))
            {
                return false;
            }
        }, "the free place");
        return socket!;
    }

    /// <summary>Its place may still be taken: a test that connects again uses <see cref="OpenWhenFreeAsync"/>.</summary>
    private Task WaitForNoWorker()
    {
        return WatcherRig.WaitFor(async () => (await Send(HttpMethod.Get, PrWatchApp.StatusRoute)).Status
            == HttpStatusCode.ServiceUnavailable, "the end of the connection");
    }

    /// <summary>The page asked for the state once, and then the worker went away.</summary>
    private async Task SeeStateAndLeave()
    {
        (await ConnectAsync()).Dispose();
        await WaitForNoWorker();
    }

    private Task WaitForNone()
    {
        return WatcherRig.WaitFor(async () => (await Get()).Body == None, "the end of every tap");
    }

    /// <summary>Waits until the worker got <paramref name="sent"/> taps and the time of the next try is set.</summary>
    private Task WaitForTry(int sent)
    {
        return WatcherRig.WaitFor(() => Task.FromResult(worker.Taps.Count == sent
            && factory.Clock.HasTimerIn(WaitingTaps.SendEvery)), "try " + sent);
    }
}

/// <summary>Waiting taps with several machines (<c>docs/waiting-taps.md</c>).</summary>
public sealed partial class RemoteWorkerTests
{
    /// <summary>AC-3, AC-9, AC-11, AC-13: each machine has its own taps.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AWaitingTap_ReachesItsOwnMachineOnly()
    {
        SaveBoth();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        string forStudio = Sample.Tap("Alpha", 1, now);
        string forLaptop = Sample.Tap("Alpha", 1, now);
        await KeepAsync(key, forStudio);
        await KeepAsync(otherKey, forLaptop);
        Assert.Equal((HttpStatusCode.BadRequest, Required),
            await SendAsync(HttpMethod.Post, PrWatchApp.ReviewRoute, forStudio));
        Assert.Equal((HttpStatusCode.NotFound, UnknownWorker),
            await SendAsync(HttpMethod.Get, PrWatchApp.WaitingTapsRoute + "?worker=" + new string('0', 64)));
        TapWorker laptop = new();
        using WebSocket second = await ConnectAsync(otherKey, "laptop", laptop);
        await WatcherRig.WaitFor(async () => (await TapsOf(otherKey)).Count == 0, "the laptop's tap");

        Assert.Equal(["review " + forLaptop], laptop.Taps);
        Assert.Equal("waiting", (string?)Assert.Single(await TapsOf(key))!["state"]);

        TapWorker studio = new();
        using WebSocket first = await ConnectAsync(key, "studio", studio);
        await WatcherRig.WaitFor(async () => (await TapsOf(key)).Count == 0, "the studio's tap");
        Assert.Equal(["review " + forStudio], studio.Taps);
        Assert.Single(laptop.Taps);
    }

    /// <summary>AC-9: a machine takes no tap of a page server elsewhere without a signature.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task AWaitingTapWithoutFaceId_IsRefusedForAMachineElsewhere()
    {
        SaveBoth();

        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"face_id_required\"}"),
            await SendAsync(HttpMethod.Post, For(PrWatchApp.ReviewRoute, key),
                Sample.Tap("Alpha", 1, factory.Clock.GetUtcNow(), signed: false)));

        Assert.Empty(await TapsOf(key));
    }

    /// <summary>AC-11: pairing it again brings none back.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task RemovingAMachine_RemovesItsWaitingTaps()
    {
        SaveBoth();
        DateTimeOffset now = factory.Clock.GetUtcNow();
        await KeepAsync(key, Sample.Tap("Alpha", 1, now));
        await KeepAsync(otherKey, Sample.Tap("Alpha", 1, now));

        Assert.Equal(HttpStatusCode.OK, (await RemoveAsync(key)).Status);

        string file = File.ReadAllText(Path.Combine(factory.DataFolder, WaitingTapsFile.FileName));
        Assert.DoesNotContain(Id(key), file, StringComparison.Ordinal);
        Assert.Contains(Id(otherKey), file, StringComparison.Ordinal);
        Assert.Equal((HttpStatusCode.NotFound, UnknownWorker), await SendAsync(HttpMethod.Post,
            For(PrWatchApp.ReviewRoute, key), Sample.Tap("Alpha", 1, now)));
    }

    /// <summary>AC-8: each machine's own last answer.</summary>
    [NotWindowsFact(SkipReasons.Remote)]
    public async Task TheChallengeForAMachineThatIsAway_IsWhatItLastSaid()
    {
        SaveBoth();
        Guid machine = Guid.NewGuid();
        TapWorker studio = new() { Setup = LinkSamples.WaitingSetup() with { Machine = machine } };
        using (WebSocket socket = await ConnectAsync(key, "studio", studio))
        {
        }

        await WaitForMachine(key, connected: false);
        JsonNode answer = await ChallengeAsync(key);

        Assert.True((bool)answer["waiting"]!);
        Assert.Equal(machine, (Guid)answer["machine"]!);
        Assert.Null(answer["challenge"]);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, NotRunning),
            await SendAsync(HttpMethod.Post, For(PrWatchApp.ChallengeRoute, otherKey)));
    }

    private async Task KeepAsync(ECDsa of, string body)
    {
        (HttpStatusCode status, string answer) =
            await SendAsync(HttpMethod.Post, For(PrWatchApp.ReviewRoute, of), body);
        Assert.True(status == HttpStatusCode.Accepted, answer);
    }

    private async Task<JsonArray> TapsOf(ECDsa of)
    {
        (HttpStatusCode status, string body) =
            await SendAsync(HttpMethod.Get, For(PrWatchApp.WaitingTapsRoute, of));
        Assert.True(status == HttpStatusCode.OK, body);
        return JsonNode.Parse(body)!["taps"]!.AsArray();
    }
}

/// <summary>A worker that records the taps it gets, each as its action and body.</summary>
internal sealed class TapWorker : IWorkerLink
{
    public const string Challenge = "q6urq6urq6urq6urq6urq6urq6urq6urq6urq6urq6s";

    public ConcurrentQueue<string> Taps { get; } = new();

    /// <summary>The answer to a tap; <c>null</c> accepts each, and one that gives <c>null</c> never answers.</summary>
    public Func<RequestCommand, RequestAnswer?>? Answer { get; set; }

    public WaitingSetup? Setup { get; set; } = LinkSamples.WaitingSetup();

    public Task<WorkerState> GetStateAsync()
    {
        return Task.FromResult(LinkSamples.State() with { WaitingSetup = Setup });
    }

    public async Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
    {
        Taps.Enqueue(command.Action + " " + Encoding.UTF8.GetString(command.Body));
        RequestAnswer? answer = Answer is null
            ? new RequestAnswer { Accepted = TapBody.Read(command.Action, command.Body)!.Request }
            : Answer(command);
        if (answer is null)
        {
            await new TaskCompletionSource().Task;
        }

        return answer!;
    }

    public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
    {
        WaitingSetup setup = LinkSamples.WaitingSetup();
        return Task.FromResult(new DeviceAnswer
        {
            Tap = new TapChallenge
            {
                Challenge = Challenge,
                Address = setup.Address,
                Machine = setup.Machine,
                Credentials = setup.Credentials,
            },
        });
    }

    public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
    {
        throw new NotSupportedException();
    }
}

/// <summary>Bodies of waiting taps. The signature has the right form and signs nothing: the page server can't judge
/// it.</summary>
file static class Sample
{
    public const string Credential = "Y3JlZGVudGlhbA";

    public const string Signature = "c2lnbmF0dXJlLXNlY3JldA";

    private static int ids = 1000;

    public static string Id(int number)
    {
        byte[] bytes = new byte[32];
        BitConverter.TryWriteBytes(bytes, number);
        return PasskeyRules.Text(bytes);
    }

    /// <param name="project">The project.</param>
    /// <param name="number">The pull request's number.</param>
    /// <param name="at">The time of the tap.</param>
    /// <param name="root">The root's kind.</param>
    /// <param name="consent">A review's <c>consent</c>; <c>null</c> for a merge, which has none.</param>
    /// <param name="signed">Whether the tap has a <c>faceId</c>.</param>
    /// <param name="id">The number that <see cref="Id"/> makes the tap's <c>id</c> of; a new one without it.</param>
    public static string Tap(string project, int number, DateTimeOffset at, string root = RootKinds.Claude,
        bool? consent = false, bool signed = true, int? id = null)
    {
        string text = Id(id ?? Interlocked.Increment(ref ids));
        JsonObject body = new()
        {
            ["root"] = root,
            ["project"] = project,
            ["number"] = number,
            ["headSha"] = WatcherRig.ShaA,
        };
        if (consent is { } given)
        {
            body["consent"] = given;
        }

        if (signed)
        {
            body["faceId"] = new JsonObject
            {
                ["challenge"] = text,
                ["credentialId"] = Credential,
                ["authenticatorData"] = "AAAA",
                ["clientDataJson"] = "BBBB",
                ["signature"] = Signature,
            };
        }

        body["waiting"] = new JsonObject { ["id"] = text, ["tappedAt"] = WaitingMark.TimeText(at) };
        return body.ToJsonString();
    }
}
