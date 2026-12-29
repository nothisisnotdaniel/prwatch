using System.Collections.Immutable;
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

/// <summary><c>GET /worker</c>, where a worker on another machine connects, and <c>GET /api/connection</c>, which tells
/// the page about it. <c>/worker</c> doesn't ask for the page's access token: the worker proves itself with its own key
/// (<see cref="RemoteKeys"/>). Before the connection opens it answers <c>403 forbidden</c> to a browser (any
/// <c>Origin</c>) and to every <c>Host</c> but <see cref="RemoteHost"/>, <c>400 no_websocket</c>, <c>409
/// other_version</c>, and <c>503 too_many</c> while <see cref="MaxWaiting"/> connections aren't accepted yet. After that a
/// refusal is a <see cref="RemoteStates.Refused"/> message.</summary>
internal sealed class RemoteRoute
{
    public const int MaxWaiting = 8;

    /// <summary>The longest wait for a worker's proof.</summary>
    public static readonly TimeSpan ProofTimeout = TimeSpan.FromSeconds(10);

    private readonly RemoteHost host;

    private readonly string version;

    private readonly IKnownWorkers known;

    private readonly Pairings pairings;

    private readonly RemoteWorkers workers;

    private readonly RemoteRandom random;

    private readonly TimeProvider time;

    private readonly CancellationToken stopping;

    /// <summary>The connections that aren't accepted yet.</summary>
    private int waiting;

    private RemoteRoute(RemoteHost host, string version, IServiceProvider services)
    {
        this.host = host;
        this.version = version;
        known = services.GetRequiredService<IKnownWorkers>();
        pairings = services.GetRequiredService<Pairings>();
        workers = services.GetRequiredService<RemoteWorkers>();
        random = services.GetRequiredService<RemoteRandom>();
        time = services.GetRequiredService<TimeProvider>();
        stopping = services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
    }

    /// <summary>How this end keeps a connection alive and notices a dead one.</summary>
    public static WebSocketAcceptContext AcceptOptions()
    {
        return new WebSocketAcceptContext
        {
            KeepAliveInterval = RemoteProtocol.PingInterval,
            KeepAliveTimeout = RemoteProtocol.PingTimeout,
        };
    }

    public static void Map(RoomRoutes routes, RemoteHost host, string version)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(version);
        RemoteRoute route = new(host, version, routes.App.Services);
        routes.App.UseWebSockets();
        routes.App.MapGet(RemoteProtocol.Route, (HttpContext context) => route.ConnectAsync(context));
        routes.App.MapGet(PrWatchApp.ConnectionRoute, (HttpContext context) => Json(context, route.View()));
    }

    /// <summary>Without the switch for workers on other machines: only says so.</summary>
    public static void MapWithout(RoomRoutes routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.App.MapGet(PrWatchApp.ConnectionRoute,
            (HttpContext context) => Json(context, new JsonObject { ["remote"] = false }));
    }

    private static IResult Json(HttpContext context, JsonObject body)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(body.ToJsonString(), "application/json; charset=utf-8");
    }

    private JsonObject View()
    {
        RemoteView view = workers.View;
        Pairing? pairing = pairings.Current;
        return new JsonObject
        {
            ["remote"] = true,
            ["connected"] = view.Connected,
            ["name"] = view.Name,
            ["lastConnectedAt"] = view.LastConnectedAt is { } last
                ? JsonSerializer.SerializeToNode(last, PrWatchJson.Options) : null,
            ["hasState"] = view.HasState,
            ["pairing"] = pairing is null ? null : new JsonObject
            {
                ["name"] = pairing.Worker.Name,
                ["code"] = pairing.Code,
                ["needsConfirm"] = pairing.NeedsConfirm,
            },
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

        if (context.Request.Headers[LinkProtocol.VersionHeader] != version)
        {
            await WorkerRoute.Refuse(context, StatusCodes.Status409Conflict, WorkerRoute.OtherVersion);
            return;
        }

        using Slot slot = new(this);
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
            await PairAsync(socket, new KnownWorker { Key = proof.Key, Name = proof.Name });
            return;
        }

        ImmutableArray<KnownWorker>? all = known.Read();
        if (all?.FirstOrDefault(worker => worker.Key == proof.Key) is not { } paired)
        {
            await RefuseAsync(socket, all is null ? RemoteErrors.WorkersUnknown : RemoteErrors.UnknownKey);
        }
        else if (proof.Purpose == RemotePurposes.Confirm)
        {
            await ConfirmAsync(socket, paired);
        }
        else if (!await workers.RunAsync(paired, socket, () =>
        {
            slot.Dispose();
            return SayAsync(socket, new RemoteNews { State = RemoteStates.Accepted });
        }, stopping))
        {
            await RefuseAsync(socket, RemoteErrors.WorkerConnected);
        }
    }

    private bool IsGood(RemoteProof proof, string challenge)
    {
        return RemotePurposes.All.Contains(proof.Purpose)
            && RemoteForms.IsName(proof.Name)
            && RemoteKeys.IsSigned(proof.Key, proof.Signature,
                RemoteKeys.Text(proof.Purpose, host.Signed, challenge, proof.Key, proof.Name, version));
    }

    private async Task PairAsync(WebSocket socket, KnownWorker worker)
    {
        if (pairings.Start(worker, out string error) is not { } pairing)
        {
            await RefuseAsync(socket, error);
            return;
        }

        try
        {
            using CancellationTokenSource expiry = new(Pairings.Lifetime, time);
            using CancellationTokenRegistration end = expiry.Token.Register(
                () => pairings.End(pairing, RemoteErrors.CodeExpired));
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

            pairings.End(pairing, RemoteErrors.CodeEnded);
            await FinishAsync(socket, await pairing.Ended);
        }
        finally
        {
            pairings.End(pairing, RemoteErrors.CodeEnded);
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

    /// <summary>One of the <see cref="MaxWaiting"/> places for a connection that isn't accepted yet.</summary>
    private sealed class Slot : IDisposable
    {
        private readonly RemoteRoute route;

        private bool given;

        public Slot(RemoteRoute route)
        {
            this.route = route;
            Taken = Interlocked.Increment(ref route.waiting) <= MaxWaiting;
        }

        public bool Taken { get; }

        public void Dispose()
        {
            if (!given)
            {
                given = true;
                Interlocked.Decrement(ref route.waiting);
            }
        }
    }
}
