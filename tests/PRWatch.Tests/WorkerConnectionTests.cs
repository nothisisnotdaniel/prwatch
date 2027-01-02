using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>The connection between the two programs (<c>docs/worker-link.md</c>): who may open <c>/api/worker</c>, what
/// the page answers without a worker, without an answer and after a bad message, and the worker's own end
/// (<see cref="PageConnection"/>) against the page server in memory. No test opens a port; the clock is a
/// fake.</summary>
public sealed class WorkerConnectionTests : IDisposable
{
    private const string NotRunning = "{\"error\":\"worker_not_running\"}";

    private const string NoAnswer = "{\"error\":\"worker_no_answer\"}";

    private const string Tap = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + WatcherRig.ShaA
        + "\",\"consent\":true}";

    private const string TailnetHost = "mac.tailnet.ts.net";

    private static readonly string[] StateRoutes =
        [PrWatchApp.StatusRoute, PrWatchApp.PrsRoute, PrWatchApp.LimitsRoute, PrWatchApp.SettingsRoute];

    private static readonly (string Route, string Body)[] Changes =
    [
        (PrWatchApp.ReviewRoute, Tap), (PrWatchApp.MergeRoute, Tap), (PrWatchApp.CancelRoute, Tap),
        (PrWatchApp.SettingsRoute, "{\"enabled\":true}"),
    ];

    private readonly PrWatchFactory factory = new() { WithoutWorker = true };

    private readonly HttpClient client;

    public WorkerConnectionTests()
    {
        factory.Settings["TailnetHost"] = TailnetHost;
        client = factory.CreateTokenClient();
    }

    public void Dispose()
    {
        client.Dispose();
        factory.Dispose();
    }

    // --- who may connect -------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WorkerRoute_WithoutTheToken_Is401()
    {
        using HttpClient bare = factory.CreateClient();
        using HttpResponseMessage response = await bare.GetAsync(LinkProtocol.Route);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectAsync(token: ""));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ConnectAsync(token: "wrong"));
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("127.0.0.1:8101", "http://127.0.0.1:8101")]
    [InlineData("127.0.0.1:8101", "null")]
    [InlineData("localhost:8101", null)]
    [InlineData(TailnetHost, null)]
    public async Task WorkerRoute_FromABrowserOrAnotherHost_Is403(string host, string? origin)
    {
        (HttpStatusCode status, string body) = await GetWorkerRoute(host, origin);

        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal("{\"error\":\"forbidden\"}", body);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("evil.example")]
    [InlineData("127.0.0.1:8100")]
    public async Task WorkerRoute_UnderAForeignHost_Is421(string host)
    {
        (HttpStatusCode status, string body) = await GetWorkerRoute(host, origin: null);

        Assert.Equal(HttpStatusCode.MisdirectedRequest, status);
        Assert.Equal("{\"error\":\"bad_host\"}", body);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WorkerRoute_WithoutAWebSocket_Is400()
    {
        (HttpStatusCode status, string body) = await GetWorkerRoute("127.0.0.1:8101", origin: null);

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.Equal("{\"error\":\"no_websocket\"}", body);
    }

    /// <summary>Job 1140, AC-1: a worker of an older or newer version with the page's number connects, and a tap and a
    /// settings change are carried out.</summary>
    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("0.0.1")]
    [InlineData("99.0.0")]
    public async Task AWorkerOfAnotherVersion_WithTheSameNumber_Works(string version)
    {
        using WatcherRig rig = new();
        rig.Output([WatcherRig.Pr("Alpha", 1)]);
        await rig.Poll();
        WorkerLink link = new(rig.Settings, rig.Status, rig.Ledger, new UpdateLock(rig.DataFolder), rig.Watcher,
            rig.Clock, new DeviceRequests(rig.DataFolder, "mac", rig.Clock, DeviceRandom.Secure),
            new UsedTaps(rig.DataFolder, rig.Clock));
        using CancellationTokenSource stop = new();
        using PageConnection connection = new(() => link, factory.TokenFile, DevOptions.DefaultPort,
            new FakeClock(FakeClock.DefaultNow), NullLogger.Instance)
        {
            Open = (_, token, number, _) => LinkTries.OpenAsync(factory.Server, LinkTries.Loopback, LinkProtocol.Route,
                number, headers =>
                {
                    headers.Authorization = "Bearer " + token;
                    headers["PRWatch-Version"] = version;
                }),
        };
        await connection.ConnectAsync(stop.Token).WaitAsync(WatcherRig.Bound);
        Task serving = connection.ServeAsync(stop.Token);
        await WatcherRig.WaitFor(async () => await Code(PrWatchApp.StatusRoute) == HttpStatusCode.OK, "the worker");

        const string Merge = "{\"root\":\"claude\",\"project\":\"Alpha\",\"number\":1,\"headSha\":\"" + WatcherRig.ShaA
            + "\"}";
        using HttpResponseMessage tap = await PostAsync(PrWatchApp.MergeRoute, Merge);
        using HttpResponseMessage change = await PostAsync(PrWatchApp.SettingsRoute, "{\"pollMinutes\":9}");

        Assert.True(tap.StatusCode == HttpStatusCode.OK, await tap.Content.ReadAsStringAsync());
        Assert.True(change.StatusCode == HttpStatusCode.OK, await change.Content.ReadAsStringAsync());
        Assert.Equal("claude/Alpha-1", Assert.Single(rig.Status.Current.Taps).Key);
        Assert.Equal(9, rig.Settings.Current.PollMinutes);
        stop.Cancel();
        await serving.WaitAsync(WatcherRig.Bound);
    }

    /// <summary>Its 409 has the page's number, so the second worker doesn't take the page for one from before
    /// it.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task ASecondWorker_Is409_UntilTheFirstHasGone()
    {
        using WebSocket first = await ConnectAsync();
        await AssertRefused409(() => ConnectAsync());
        LinkRefusal refused = await LinkTries.RefusedAsync(factory.Server, LinkTries.Loopback, LinkProtocol.Route,
            headers =>
            {
                headers.Authorization = "Bearer " + factory.ReadToken();
                headers[LinkProtocol.NumberHeader] = LinkNumber.Text(LinkProtocol.Number);
            });
        Assert.Equal((HttpStatusCode.Conflict, "{\"error\":\"worker_connected\"}"), (refused.Status, refused.Body));
        Assert.Equal([LinkNumber.Text(LinkProtocol.Number)], refused.Numbers);
        Assert.Null(RemoteDial.Refusal(refused.Status, refused.Headers, LinkProtocol.Number));

        await first.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        using WebSocket next = await ConnectWhenFreeAsync();

        Assert.Equal(WebSocketState.Open, next.State);
    }

    // --- without a worker ------------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WithoutAWorker_EveryRouteOfTheWorker_Is503_AndNothingIsKept()
    {
        foreach (string route in StateRoutes)
        {
            using HttpResponseMessage response = await client.GetAsync(route);
            await AssertError(HttpStatusCode.ServiceUnavailable, NotRunning, response);
        }

        foreach ((string route, string body) in Changes)
        {
            using HttpResponseMessage response = await PostAsync(route, body);
            await AssertError(HttpStatusCode.ServiceUnavailable, NotRunning, response);
        }

        // The worker that comes later is asked for the state alone: no tap was kept for it.
        using WebSocket worker = await ConnectAsync();
        using HttpResponseMessage status = await AnsweredStatusAsync(worker);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task WithoutAWorker_ThePagesOwnRoutes_AnswerAsBefore()
    {
        foreach (string route in new[] { "/", "/health", PrWatchApp.UpdateResultRoute, "/api/update", "/api/push" })
        {
            using HttpResponseMessage response = await client.GetAsync(route);
            Assert.True(response.StatusCode == HttpStatusCode.OK, route + " answered " + response.StatusCode);
        }
    }

    // --- without an answer -----------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AChangeWithoutAnAnswer_Is504AfterTenSeconds_AndIsNeverSentAgain()
    {
        using WebSocket worker = await ConnectAsync();
        long lastId = 0;
        foreach ((string route, string body) in Changes)
        {
            Task<HttpResponseMessage> asked = PostAsync(route, body);
            LinkCall call = await NextCallAsync(worker);
            Assert.True(call.Id > lastId);
            lastId = call.Id;
            Assert.Equal(body, Encoding.UTF8.GetString(call.Request?.Body ?? call.Settings!.Body));

            factory.Clock.Advance(WorkerConnection.AnswerTimeout - TimeSpan.FromMilliseconds(1));
            Assert.False(asked.IsCompleted);
            factory.Clock.Advance(TimeSpan.FromMilliseconds(1));
            using HttpResponseMessage response = await asked.WaitAsync(WatcherRig.Bound);
            await AssertError(HttpStatusCode.GatewayTimeout, NoAnswer, response);
        }

        // The late answer of the last call is dropped, and the next message on the line is the next question.
        await LinkSocket.SendAsync(worker,
            new LinkAnswer { Id = lastId, Settings = new SettingsAnswer { Error = SettingsErrors.SaveFailed } },
            CancellationToken.None);
        using HttpResponseMessage status = await AnsweredStatusAsync(worker);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnEndedConnection_EndsTheWaitingCalls(bool closed)
    {
        using WebSocket worker = await ConnectAsync();
        Task<HttpResponseMessage> tapped = PostAsync(PrWatchApp.ReviewRoute, Tap);
        Assert.NotNull((await NextCallAsync(worker)).Request);
        Task<HttpResponseMessage> asked = client.GetAsync(PrWatchApp.PrsRoute);
        Assert.Null((await NextCallAsync(worker)).Request);

        if (closed)
        {
            await worker.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None);
        }
        else
        {
            worker.Abort();
        }

        using HttpResponseMessage tap = await tapped.WaitAsync(WatcherRig.Bound);
        await AssertError(HttpStatusCode.GatewayTimeout, NoAnswer, tap);
        using HttpResponseMessage state = await asked.WaitAsync(WatcherRig.Bound);
        await AssertError(HttpStatusCode.ServiceUnavailable, NotRunning, state);

        using WebSocket next = await ConnectWhenFreeAsync();
        using HttpResponseMessage status = await AnsweredStatusAsync(next);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
    }

    public static TheoryData<string, WebSocketCloseStatus> BadMessages()
    {
        return new TheoryData<string, WebSocketCloseStatus>
        {
            { "too large", WebSocketCloseStatus.MessageTooBig },
            { "no json", WebSocketCloseStatus.InvalidPayloadData },
            { "no fit", WebSocketCloseStatus.InvalidPayloadData },
            { "binary", WebSocketCloseStatus.InvalidMessageType },
        };
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [MemberData(nameof(BadMessages))]
    public async Task ABadMessage_ClosesTheConnection(string kind, WebSocketCloseStatus status)
    {
        using WebSocket worker = await ConnectAsync();
        Task<HttpResponseMessage> tapped = PostAsync(PrWatchApp.ReviewRoute, Tap);
        long id = (await NextCallAsync(worker)).Id;
        byte[] message = kind switch
        {
            "too large" => Encoding.UTF8.GetBytes(new string(' ', LinkProtocol.MaxMessageBytes + 1)),
            "no fit" => LinkJson.Write(new LinkAnswer { Id = id, State = LinkSamples.State() }),
            _ => Encoding.UTF8.GetBytes("{\"Id\":"),
        };
        await worker.SendAsync(message,
            kind == "binary" ? WebSocketMessageType.Binary : WebSocketMessageType.Text, endOfMessage: true,
            CancellationToken.None);

        using HttpResponseMessage tap = await tapped.WaitAsync(WatcherRig.Bound);
        await AssertError(HttpStatusCode.GatewayTimeout, NoAnswer, tap);
        WebSocketReceiveResult end = await worker.ReceiveAsync(new ArraySegment<byte>(new byte[16]),
            CancellationToken.None).WaitAsync(WatcherRig.Bound);
        Assert.Equal(WebSocketMessageType.Close, end.MessageType);
        Assert.Equal(status, end.CloseStatus);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AMessageOfTheLargestSize_IsRead()
    {
        using FakeSocket socket = new();
        byte[] call = LinkJson.Write(new LinkCall { Id = 7 });
        socket.SayRaw([.. call, .. Enumerable.Repeat((byte)' ', LinkProtocol.MaxMessageBytes - call.Length)]);

        Assert.Equal(7, (await LinkSocket.ReadAsync<LinkCall>(socket, CancellationToken.None))!.Id);
        Assert.Null(socket.CloseStatus);
    }

    // --- the worker's own end --------------------------------------------------------------------

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheWorkersEnd_AnswersEachCall_AndConnectsAgainAfterAnEndedConnection()
    {
        FakeWorker worker = new();
        List<string> tokens = [];
        List<WebSocket> sockets = [];
        using CancellationTokenSource stop = new();
        FakeClock clock = new(FakeClock.DefaultNow);
        using PageConnection connection = new(() => worker, factory.TokenFile, DevOptions.DefaultPort,
            clock, NullLogger.Instance)
        {
            Open = async (address, token, number, cancellationToken) =>
            {
                Assert.Equal("ws://127.0.0.1:8101/api/worker", address.AbsoluteUri);
                tokens.Add(token);
                WebSocket socket = await ConnectAsync(token, number);
                sockets.Add(socket);
                return socket;
            },
        };
        await connection.ConnectAsync(stop.Token);
        Task serving = connection.ServeAsync(stop.Token);

        Assert.Equal(HttpStatusCode.OK, await Code(PrWatchApp.StatusRoute));
        using (HttpResponseMessage tap = await PostAsync(PrWatchApp.ReviewRoute, Tap))
        {
            await AssertError(HttpStatusCode.Conflict, "{\"error\":\"stale_request\"}", tap);
        }

        using (HttpResponseMessage change = await PostAsync(PrWatchApp.SettingsRoute, "{}"))
        {
            await AssertError(HttpStatusCode.InternalServerError, "{\"error\":\"save_failed\"}", change);
        }

        // The worker opens the next connection by itself.
        WorkerConnection page = factory.Services.GetRequiredService<WorkerConnection>();
        sockets[0].Abort();
        await WatcherRig.WaitFor(async () => await Code(PrWatchApp.StatusRoute) == HttpStatusCode.ServiceUnavailable,
            "the end of the connection");
        await WatcherRig.WaitFor(async () =>
        {
            clock.Advance(PageConnection.RetryDelay);
            return await Code(PrWatchApp.StatusRoute) == HttpStatusCode.OK;
        }, "the next connection");

        Assert.False(page.TryReserve());
        Assert.Equal([PrActions.Review], worker.Taps);
        Assert.All(tokens, token => Assert.Equal(factory.ReadToken(), token));
        stop.Cancel();
        await serving.WaitAsync(WatcherRig.Bound);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData(false, WebSocketCloseStatus.InvalidPayloadData)]
    [InlineData(true, WebSocketCloseStatus.MessageTooBig)]
    public async Task TheWorkersEnd_ClosesAfterABadMessage_AndConnectsAgain(bool tooLarge, WebSocketCloseStatus status)
    {
        List<FakeSocket> sockets = [];
        using CancellationTokenSource stop = new();
        FakeClock clock = new(FakeClock.DefaultNow);
        using PageConnection connection = new(() => new FakeWorker(), factory.TokenFile, DevOptions.DefaultPort,
            clock, NullLogger.Instance)
        {
            Open = (_, _, _, _) =>
            {
                FakeSocket socket = new();
                lock (sockets)
                {
                    sockets.Add(socket);
                }

                return Task.FromResult<WebSocket>(socket);
            },
        };
        await connection.ConnectAsync(stop.Token);
        Task serving = connection.ServeAsync(stop.Token);

        sockets[0].SayRaw(tooLarge ? new byte[LinkProtocol.MaxMessageBytes + 1] : Encoding.UTF8.GetBytes("{}"));
        await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the wait before the next connection");
        Assert.Equal(status, sockets[0].CloseStatus);
        Assert.Single(sockets);
        clock.Advance(PageConnection.RetryDelay);
        await WatcherRig.WaitFor(() => Task.FromResult(Count(sockets) == 2), "the next connection");
        sockets[1].Say(new LinkCall { Id = 3 });

        LinkAnswer answer = await sockets[1].NextSentAsync<LinkAnswer>();
        Assert.Equal(3, answer.Id);
        Assert.NotNull(answer.State);
        stop.Cancel();
        await serving.WaitAsync(WatcherRig.Bound);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task TheWorkersEnd_WithoutAToken_WaitsAndAsksNobody()
    {
        int opened = 0;
        string missing = Path.Combine(factory.TempFolder, "missing-token");
        FakeClock clock = new(FakeClock.DefaultNow);
        using CancellationTokenSource stop = new();
        using PageConnection connection = new(() => new FakeWorker(), missing, DevOptions.DefaultPort, clock,
            NullLogger.Instance)
        {
            Open = (_, _, _, _) =>
            {
                Interlocked.Increment(ref opened);
                return Task.FromResult<WebSocket>(new FakeSocket());
            },
        };
        Task connecting = connection.ConnectAsync(stop.Token);
        await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the wait");
        Assert.Equal(0, opened);

        File.WriteAllText(missing, "abc\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(missing, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        clock.Advance(PageConnection.RetryDelay);
        await connecting.WaitAsync(WatcherRig.Bound);
        Assert.Equal(1, opened);
    }

    // --- helpers ---------------------------------------------------------------------------------

    private static int Count(List<FakeSocket> sockets)
    {
        lock (sockets)
        {
            return sockets.Count;
        }
    }

    /// <summary>Connects as the worker does and returns once the page server holds the connection: the handshake ends
    /// for this side before the page server has registered it, and until then every call answers 503.</summary>
    private async Task<WebSocket> ConnectAsync(string? token = null, int number = LinkProtocol.Number)
    {
        WebSocketClient sockets = factory.Server.CreateWebSocketClient();
        sockets.ConfigureRequest = request =>
        {
            request.Headers.Authorization = "Bearer " + (token ?? factory.ReadToken());
            request.Headers[LinkProtocol.NumberHeader] = LinkNumber.Text(number);
        };
        WorkerConnection page = factory.Services.GetRequiredService<WorkerConnection>();
        DateTimeOffset before = factory.Clock.GetUtcNow();
        WebSocket socket = await sockets.ConnectAsync(new Uri("ws://127.0.0.1:8101" + LinkProtocol.Route),
            CancellationToken.None);
        await WatcherRig.WaitFor(() =>
        {
            // The clock stands still otherwise: the time connected is above zero only when the clock moved after the
            // page server took the connection.
            factory.Clock.Advance(TimeSpan.FromMilliseconds(1));
            return Task.FromResult(page.ConnectedFor(before) > TimeSpan.Zero);
        }, "the page server to hold the connection");
        return socket;
    }

    /// <summary>Connects once the page server has seen that the connection before is over.</summary>
    private async Task<WebSocket> ConnectWhenFreeAsync()
    {
        WebSocket? socket = null;
        await WatcherRig.WaitFor(async () =>
        {
            try
            {
                socket = await ConnectAsync();
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }, "the free place");
        return socket!;
    }

    private static async Task AssertRefused409(Func<Task<WebSocket>> connect)
    {
        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(connect);
        Assert.Contains("409", error.Message, StringComparison.Ordinal);
    }

    private static async Task<LinkCall> NextCallAsync(WebSocket worker)
    {
        LinkCall? call = await LinkSocket.ReadAsync<LinkCall>(worker, CancellationToken.None)
            .WaitAsync(WatcherRig.Bound);
        Assert.NotNull(call);
        return call;
    }

    /// <summary>Asks the page for the status while <paramref name="worker"/> answers the one call that comes.</summary>
    private async Task<HttpResponseMessage> AnsweredStatusAsync(WebSocket worker)
    {
        Task<HttpResponseMessage> asked = client.GetAsync(PrWatchApp.StatusRoute);
        LinkCall call = await NextCallAsync(worker);
        Assert.Null(call.Request);
        Assert.Null(call.Settings);
        await LinkSocket.SendAsync(worker, new LinkAnswer { Id = call.Id, State = LinkSamples.State() },
            CancellationToken.None);
        return await asked.WaitAsync(WatcherRig.Bound);
    }

    private async Task<HttpStatusCode> Code(string route)
    {
        using HttpResponseMessage response = await client.GetAsync(route);
        return response.StatusCode;
    }

    private async Task<HttpResponseMessage> PostAsync(string route, string body)
    {
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        return await client.PostAsync(route, content);
    }

    private async Task<(HttpStatusCode Status, string Body)> GetWorkerRoute(string host, string? origin)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, LinkProtocol.Route);
        request.Headers.Host = host;
        if (origin is not null)
        {
            request.Headers.TryAddWithoutValidation("Origin", origin);
        }

        using HttpResponseMessage response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task AssertError(HttpStatusCode status, string body, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
    }

    private sealed class FakeWorker : IWorkerLink
    {
        public List<string> Taps { get; } = [];

        public Task<WorkerState> GetStateAsync()
        {
            return Task.FromResult(LinkSamples.State());
        }

        public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
        {
            Taps.Add(command.Action);
            return Task.FromResult(new RequestAnswer { Error = RequestErrors.Stale });
        }

        public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
        {
            return Task.FromResult(new DeviceAnswer { Error = DeviceErrors.SaveFailed });
        }

        public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
        {
            return Task.FromResult(new SettingsAnswer { Error = SettingsErrors.SaveFailed });
        }
    }
}
