using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>The name that workers on other machines connect to: the page server's <c>--TailnetHost</c>, with its
/// <c>--TailnetPort</c> when there is one.</summary>
internal sealed class RemoteHost
{
    private const int HttpsPort = 443;

    private readonly string host;

    private readonly bool isDefaultPort;

    public RemoteHost(string host, int? port)
    {
        ArgumentNullException.ThrowIfNull(host);
        this.host = host;
        isDefaultPort = port is null or HttpsPort;
        Signed = PageAddress.SignedForm(host, port);
    }

    /// <summary>The host and port that a worker's signature must name.</summary>
    public string Signed { get; }

    /// <summary>True for a request's <c>Host</c> with this name and port. The port of HTTPS may be left out.</summary>
    public bool Allows(string? requestHost)
    {
        return string.Equals(requestHost, Signed, StringComparison.OrdinalIgnoreCase)
            || (isDefaultPort && string.Equals(requestHost, host, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary><c>GET /worker</c>, where workers on other machines connect, <c>GET /api/connection</c>, which tells the page
/// about them, and the page's <c>POST</c> routes that turn all of them off or remove one. <c>/worker</c> doesn't ask for
/// the page's access token: the worker proves itself with its own key (<see cref="RemoteKeys"/>). Before the connection
/// opens it answers <c>403 forbidden</c> to a browser (any <c>Origin</c>) and to every <c>Host</c> but
/// <see cref="RemoteHost"/>, <c>400 no_websocket</c>, <c>400 bad_number</c> or <c>409 other_number</c> to another
/// link number (<see cref="LinkGate"/>), and <c>503 too_many</c> while <see cref="MaxWaiting"/> connections, or
/// <see cref="MaxWaitingPerSource"/> of the same device (<see cref="RemoteSource"/>), aren't accepted yet. After that a
/// refusal is a <see cref="RemoteStates.Refused"/> message.</summary>
internal sealed class RemoteRoute
{
    public const int MaxWaiting = 8;

    /// <summary>The most of the <see cref="MaxWaiting"/> places that one device holds.</summary>
    public const int MaxWaitingPerSource = 3;

    /// <summary>The longest wait for a worker's proof.</summary>
    public static readonly TimeSpan ProofTimeout = TimeSpan.FromSeconds(10);

    private const int MaxRemoveBytes = 1024;

    private readonly RemoteHost host;

    private readonly LinkGate gate;

    private readonly Pairings pairings;

    private readonly RemoteWorkers workers;

    private readonly RemoteRandom random;

    private readonly TimeProvider time;

    private readonly CancellationToken stopping;

    /// <summary>Guards <see cref="waiting"/> and <see cref="waitingBySource"/>.</summary>
    private readonly object places = new();

    /// <summary>The connections that aren't accepted yet.</summary>
    private int waiting;

    /// <summary>Of those, the ones of each device; a device without one isn't in it.</summary>
    private readonly Dictionary<string, int> waitingBySource = new(StringComparer.Ordinal);

    private RemoteRoute(RemoteHost host, IServiceProvider services)
    {
        this.host = host;
        gate = services.GetRequiredService<LinkGate>();
        pairings = services.GetRequiredService<Pairings>();
        workers = services.GetRequiredService<RemoteWorkers>();
        random = services.GetRequiredService<RemoteRandom>();
        time = services.GetRequiredService<TimeProvider>();
        stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
    }

    /// <summary>The one settings change that a worker takes from a remote page without Face ID.</summary>
    private static ReadOnlySpan<byte> OffBody => "{\"enabled\":false}"u8;

    /// <summary>How this end keeps a connection alive and notices a dead one.</summary>
    public static WebSocketAcceptContext AcceptOptions()
    {
        return new WebSocketAcceptContext
        {
            KeepAliveInterval = RemoteProtocol.PingInterval,
            KeepAliveTimeout = RemoteProtocol.PingTimeout,
        };
    }

    public static void Map(RoomRoutes routes, RemoteHost host)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(host);
        RemoteRoute route = new(host, routes.App.Services);
        routes.App.UseWebSockets();
        routes.App.MapGet(RemoteProtocol.Route, (HttpContext context) => route.ConnectAsync(context));
        routes.App.MapGet(PrWatchApp.ConnectionRoute, (HttpContext context) => Json(context, route.View()));
        routes.MapPost(PrWatchApp.AllOffRoute, (HttpContext context) => route.TurnAllOffAsync(context));
        routes.MapPost(PrWatchApp.RemoveWorkerRoute, (HttpContext context) => route.RemoveAsync(context));
    }

    /// <summary>Without the switch for workers on other machines: says so, and which side was refused as too old. On
    /// Windows the answer also has <c>windows</c>, for the page's texts there.</summary>
    public static void MapWithout(RoomRoutes routes, HostSystem system)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.App.MapGet(PrWatchApp.ConnectionRoute,
            (HttpContext context, LinkGate gate) => Json(context, WithRefusals(system.IsWindows
                ? new JsonObject { ["remote"] = false, ["windows"] = true }
                : new JsonObject { ["remote"] = false }, gate)));
    }

    private static JsonObject WithRefusals(JsonObject view, LinkGate gate)
    {
        view["olderWorkerAt"] = Time(gate.OlderWorkerAt);
        view["olderPageAt"] = Time(gate.OlderPageAt);
        return view;
    }

    private static IResult Json(HttpContext context, JsonObject body, int status = StatusCodes.Status200OK)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(body.ToJsonString(), "application/json; charset=utf-8", statusCode: status);
    }

    private static JsonNode? Time(DateTimeOffset? at)
    {
        return at is null ? null : JsonSerializer.SerializeToNode(at.Value, PrWatchJson.Options);
    }

    private JsonObject View()
    {
        (KnownWorker Worker, RemoteMachine Machine)[] machines = Machines();
        Pairing? pairing = pairings.Current;
        (KnownWorker? last, RemoteMachine? lastMachine) = machines.Where(one => one.Machine.ConnectNumber > 0)
            .OrderByDescending(one => one.Machine.ConnectNumber).FirstOrDefault();
        RemoteView view = lastMachine?.View ?? RemoteView.None;
        return WithRefusals(new JsonObject
        {
            ["remote"] = true,
            ["connected"] = view.Connected,
            ["name"] = last?.Name,
            ["lastConnectedAt"] = Time(view.LastConnectedAt),
            ["hasState"] = view.HasState,
            ["pairing"] = pairing is null ? null : new JsonObject
            {
                ["name"] = pairing.Worker.Name,
                ["code"] = pairing.Code,
                ["needsConfirm"] = pairing.NeedsConfirm,
            },
            ["workers"] = new JsonArray([.. machines.Select(one => MachineView(one.Worker, one.Machine.View))]),
        }, gate);
    }

    private static JsonNode MachineView(KnownWorker worker, RemoteView view)
    {
        return new JsonObject
        {
            ["id"] = worker.GetId(),
            ["name"] = worker.Name,
            ["connected"] = view.Connected,
            ["lastConnectedAt"] = Time(view.LastConnectedAt),
            ["hasState"] = view.HasState,
        };
    }

    /// <summary>The paired machines, by name (ignoring case), then id.</summary>
    private (KnownWorker Worker, RemoteMachine Machine)[] Machines()
    {
        return
        [
            .. pairings.Known
                .OrderBy(worker => worker.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(worker => worker.GetId(), StringComparer.Ordinal)
                .Select(worker => (worker, workers.Of(worker.Key))),
        ];
    }

    /// <summary>Sends <see cref="OffBody"/> to every machine that is connected now, to all at once, and says for each
    /// paired one what became of it. Nothing is kept for one that is away.</summary>
    private async Task<IResult> TurnAllOffAsync(HttpContext context)
    {
        (KnownWorker Worker, RemoteMachine Machine)[] machines = Machines();
        string[] results = await Task.WhenAll(machines.Select(one => TurnOffAsync(one.Machine)));
        JsonNode[] answers =
        [
            .. machines.Zip(results, (one, result) => new JsonObject
            {
                ["id"] = one.Worker.GetId(),
                ["name"] = one.Worker.Name,
                ["result"] = result,
            }),
        ];
        return Json(context, new JsonObject { ["workers"] = new JsonArray(answers) });
    }

    private static async Task<string> TurnOffAsync(RemoteMachine machine)
    {
        try
        {
            SettingsAnswer answer = await machine.ChangeSettingsAsync(
                new SettingsCommand { Body = OffBody.ToArray(), AllOff = true });
            return answer.Saved is { Enabled: false } ? OffResults.Off : OffResults.Failed;
        }
        catch (WorkerLinkException exception)
        {
            return exception.Code == LinkErrors.NoAnswer ? OffResults.NoAnswer : OffResults.NotConnected;
        }
    }

    /// <summary>Removes the machine that the body names (<see cref="Pairings.Remove"/>).</summary>
    private async Task<IResult> RemoveAsync(HttpContext context)
    {
        string id;
        try
        {
            byte[]? body = await PageRoutes.ReadCapped(context.Request, MaxRemoveBytes);
            id = LinkJson.Read<RemoveCommand>(body ?? []).Worker;
        }
        catch (JsonException)
        {
            return Json(context, new JsonObject { ["error"] = RequestErrors.Invalid }, StatusCodes.Status400BadRequest);
        }

        return pairings.Remove(id, workers.Drop) switch
        {
            null => Json(context, new JsonObject { ["id"] = id }),
            WorkerChoice.Unknown => Json(context, new JsonObject { ["error"] = WorkerChoice.Unknown },
                StatusCodes.Status404NotFound),
            { } error => Json(context, new JsonObject { ["error"] = error },
                StatusCodes.Status500InternalServerError),
        };
    }

    private async Task ConnectAsync(HttpContext context)
    {
        if (context.Request.Headers.ContainsKey("Origin") || !host.Allows(context.Request.Host.Value))
        {
            await WorkerRoute.Refuse(context, StatusCodes.Status403Forbidden, WorkerRoute.Forbidden);
            return;
        }

        if (!context.WebSockets.IsWebSocketRequest)
        {
            await WorkerRoute.Refuse(context, StatusCodes.Status400BadRequest, WorkerRoute.NoWebSocket);
            return;
        }

        if (!await gate.AdmitAsync(context))
        {
            return;
        }

        string source = RemoteSource.Of(context.Request);
        using Slot slot = new(this, source);
        if (!slot.Taken)
        {
            await WorkerRoute.Refuse(context, StatusCodes.Status503ServiceUnavailable, RemoteErrors.TooMany);
            return;
        }

        using WebSocket socket = await context.WebSockets.AcceptWebSocketAsync(AcceptOptions());
        try
        {
            await TalkAsync(socket, slot);
        }
        catch (Exception exception) when (LinkSocket.IsConnectionEnd(exception))
        {
            // The connection ended.
        }
    }

    private async Task TalkAsync(WebSocket socket, Slot slot)
    {
        string challenge = Convert.ToBase64String(random.Challenge());
        RemoteProof? proof;
        using (CancellationTokenSource late = new(ProofTimeout, time))
        using (CancellationTokenSource either = CancellationTokenSource.CreateLinkedTokenSource(late.Token, stopping))
        {
            await LinkSocket.SendAsync(socket, new RemoteChallenge { Challenge = challenge }, either.Token);
            proof = await LinkSocket.ReadAsync<RemoteProof>(socket, either.Token, RemoteProtocol.MaxMessageBytes);
        }

        if (proof is null)
        {
            return;
        }

        if (!IsGood(proof, challenge))
        {
            await RefuseAsync(socket, RemoteErrors.BadProof);
            return;
        }

        if (proof.Purpose == RemotePurposes.Pair)
        {
            await PairAsync(socket, new KnownWorker { Key = proof.Key, Name = proof.Name }, slot.Source);
            return;
        }

        if (proof.Purpose == RemotePurposes.Confirm)
        {
            if (pairings.Admit(proof.Key, paired => paired, out string unknown) is not { } confirmer)
            {
                await RefuseAsync(socket, unknown);
                return;
            }

            await ConfirmAsync(socket, confirmer);
            return;
        }

        if (pairings.Admit(proof.Key, paired => workers.Take(paired.Key, socket), out string error) is not { } place)
        {
            await RefuseAsync(socket, error);
            return;
        }

        await place.Machine.RunAsync(place, () =>
        {
            slot.Dispose();
            return SayAsync(socket, new RemoteNews { State = RemoteStates.Accepted });
        }, stopping);
    }

    private bool IsGood(RemoteProof proof, string challenge)
    {
        return RemotePurposes.All.Contains(proof.Purpose)
            && RemoteForms.IsName(proof.Name)
            && RemoteKeys.IsSigned(proof.Key, proof.Signature,
                RemoteKeys.Text(proof.Purpose, host.Signed, challenge, proof.Key, proof.Name, gate.Number));
    }

    private async Task PairAsync(WebSocket socket, KnownWorker worker, string source)
    {
        if (pairings.Start(worker, source, out string error) is not { } pairing)
        {
            await RefuseAsync(socket, error);
            return;
        }

        try
        {
            // The first ends an unanswered code, the second every code. Each trusts that it fired, not the clock: a
            // timer may fire a moment before the clock reads its deadline.
            using CancellationTokenSource answerBy = new(Pairings.AnswerTime, time);
            using CancellationTokenSource lifetime = new(Pairings.Lifetime, time);
            using CancellationTokenRegistration unanswered =
                answerBy.Token.Register(() => pairings.AnswerTimeUp(pairing));
            using CancellationTokenRegistration end = lifetime.Token.Register(() => pairings.LifetimeUp(pairing));
            await SayAsync(socket, new RemoteNews { State = RemoteStates.Code, Code = pairing.Code });
            if (await ReplyBeforeAsync(socket, pairing) is { } reply)
            {
                pairings.Answer(pairing, reply);
                if (!pairing.Ended.IsCompleted)
                {
                    await SayAsync(socket, new RemoteNews { State = RemoteStates.Waiting });
                    // Nothing more is expected: whatever comes ends the pairing, as the connection's end does.
                    await ReplyBeforeAsync(socket, pairing);
                }
            }

            pairings.Cancel(pairing);
            await FinishAsync(socket, await pairing.Ended);
        }
        finally
        {
            pairings.Cancel(pairing);
        }
    }

    private async Task ConfirmAsync(WebSocket socket, KnownWorker confirmer)
    {
        if (pairings.Current is not { NeedsConfirm: true } pairing)
        {
            await RefuseAsync(socket, RemoteErrors.NoPairing);
            return;
        }

        await SayAsync(socket, new RemoteNews
        {
            State = RemoteStates.Confirm,
            Code = pairing.Code,
            Name = pairing.Worker.Name,
        });
        RemoteReply? reply = await ReplyBeforeAsync(socket, pairing);
        await FinishAsync(socket, reply is null
            ? RemoteErrors.CodeEnded
            : pairings.Confirm(pairing, confirmer.Key, reply));
    }

    /// <summary>The worker's next message, or <c>null</c> when the connection or <paramref name="pairing"/> ended
    /// first.</summary>
    private async Task<RemoteReply?> ReplyBeforeAsync(WebSocket socket, Pairing pairing)
    {
        Task<RemoteReply?> reading = LinkSocket.ReadAsync<RemoteReply>(
            socket, stopping, RemoteProtocol.MaxMessageBytes);
        await Task.WhenAny(reading, pairing.Ended);
        if (reading.IsCompleted)
        {
            return await reading;
        }

        // A cancelled read would abort the socket before the reason is sent, so the read ends with the socket.
        _ = reading.ContinueWith(task => _ = task.Exception, CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return null;
    }

    private Task SayAsync(WebSocket socket, RemoteNews news)
    {
        return LinkSocket.SendAsync(socket, news, stopping);
    }

    private Task RefuseAsync(WebSocket socket, string error)
    {
        return FinishAsync(socket, error);
    }

    /// <summary>The last message: paired, or refused with <paramref name="error"/>.</summary>
    private async Task FinishAsync(WebSocket socket, string? error)
    {
        await SayAsync(socket, new RemoteNews
        {
            State = error is null ? RemoteStates.Paired : RemoteStates.Refused,
            Error = error,
        });
        await LinkSocket.CloseAsync(socket, WebSocketCloseStatus.NormalClosure, stopping);
    }

    /// <summary>What became of one machine when all were turned off.</summary>
    private static class OffResults
    {
        public const string Off = "off";

        public const string NotConnected = "not_connected";

        public const string NoAnswer = "no_answer";

        public const string Failed = "failed";
    }

    /// <summary>The body of <see cref="PrWatchApp.RemoveWorkerRoute"/>.</summary>
    private sealed record RemoveCommand
    {
        public required string Worker { get; init; }
    }

    /// <summary>One of the <see cref="MaxWaiting"/> places for a connection that isn't accepted yet, and of the
    /// <see cref="MaxWaitingPerSource"/> of its device.</summary>
    private sealed class Slot : IDisposable
    {
        private readonly RemoteRoute route;

        private bool given;

        public Slot(RemoteRoute route, string source)
        {
            this.route = route;
            Source = source;
            lock (route.places)
            {
                int ofSource = route.waitingBySource.GetValueOrDefault(source);
                Taken = route.waiting < MaxWaiting && ofSource < MaxWaitingPerSource;
                if (Taken)
                {
                    route.waiting++;
                    route.waitingBySource[source] = ofSource + 1;
                }
            }

            given = !Taken;
        }

        public bool Taken { get; }

        /// <summary>The device of the connection (<see cref="RemoteSource"/>).</summary>
        public string Source { get; }

        public void Dispose()
        {
            lock (route.places)
            {
                if (given)
                {
                    return;
                }

                given = true;
                route.waiting--;
                int left = route.waitingBySource[Source] - 1;
                if (left == 0)
                {
                    route.waitingBySource.Remove(Source);
                }
                else
                {
                    route.waitingBySource[Source] = left;
                }
            }
        }
    }
}
