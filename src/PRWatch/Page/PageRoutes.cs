using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>PRWatch's routes: body caps, HTTP codes, headers and the JSON the web app reads. They get everything from
/// the worker's state and send every tap and settings change as a command (<see cref="IWorkerLink"/>).
/// <see cref="WorkerChoice"/> says which worker a request means; it, the clock and the taps that wait for a worker
/// (<see cref="WaitingTaps"/>) are all they take.</summary>
internal static class PageRoutes
{
    private const string JsonType = "application/json; charset=utf-8";

    /// <summary>Maps <c>GET</c>/<c>POST /api/settings</c>, <c>GET /api/status</c>, <c>GET /api/prs</c>,
    /// <c>GET /api/limits</c> (<see cref="Limits.Build"/> at the clock's time), <c>GET /api/update-result</c>
    /// (<see cref="UpdateInfo.Read"/> on <paramref name="dataFolder"/> at the clock's time; it reads the updater's two
    /// files, never writes), the request routes <c>POST /api/prs/review</c>, <c>/api/prs/merge</c> and
    /// <c>/api/prs/cancel</c>, <c>GET /api/waiting-taps</c>, and for Face ID <c>POST /api/prs/challenge</c>, <c>GET
    /// /api/devices</c> and <c>POST /api/devices/start</c> and <c>/api/devices/register</c>, none of which can trust or
    /// remove a device.</summary>
    public static void Map(RoomRoutes routes, string dataFolder)
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(dataFolder);
        // Delegate, because MapGet would take a lambda with the context alone as a RequestDelegate and drop its answer.
        routes.App.MapGet(PrWatchApp.SettingsRoute, (Delegate)((HttpContext context) => Answer(context, async worker =>
        {
            WorkerState state = await worker.GetStateAsync();
            return Json(context, SettingsView.Build(state.Settings, state.Roots).ToJsonString(),
                StatusCodes.Status200OK);
        })));
        routes.MapPost(PrWatchApp.SettingsRoute, (HttpContext context) =>
            Answer(context, worker => ChangeSettings(context, worker)));
        routes.App.MapGet(PrWatchApp.StatusRoute, (Delegate)((HttpContext context) => Answer(context, async worker =>
        {
            WorkerState state = await worker.GetStateAsync();
            return Json(context, JsonSerializer.Serialize(state.Status, PrWatchJson.Options),
                StatusCodes.Status200OK);
        })));
        // A worker takes every tap of a page server elsewhere only with Face ID, its settings changes from the first
        // device on.
        bool isRemote = routes.App.Services.GetService<RemoteHost>() is not null;
        routes.App.MapGet(PrWatchApp.PrsRoute, (Delegate)((HttpContext context) => Answer(context, async worker =>
        {
            WorkerState state = await worker.GetStateAsync();
            return Json(context,
                PrsView.Build(state.Status, state.Settings, state.ReviewsUnavailable, isRemote || state.FaceId,
                    state.FaceId)
                    .ToJsonString(),
                StatusCodes.Status200OK);
        })));
        routes.App.MapGet(PrWatchApp.LimitsRoute, (HttpContext context, TimeProvider time) =>
            Answer(context, async worker =>
        {
            WorkerState state = await worker.GetStateAsync();
            LimitsView limits = Limits.Build(
                state.Status, state.Ledger, state.Settings, state.Status.UpdateLock, time.GetUtcNow());
            return Json(context, JsonSerializer.Serialize(limits, PrWatchJson.Options), StatusCodes.Status200OK);
        }));
        routes.App.MapGet(PrWatchApp.UpdateResultRoute, (HttpContext context, TimeProvider time) =>
            Json(context, UpdateInfo.Read(dataFolder, time.GetUtcNow()).ToJsonString(), StatusCodes.Status200OK));
        WaitingTaps waiting = routes.App.Services.GetRequiredService<WaitingTaps>();
        foreach ((string route, string action) in new[]
        {
            (PrWatchApp.ReviewRoute, PrActions.Review),
            (PrWatchApp.MergeRoute, PrActions.Merge),
            (PrWatchApp.CancelRoute, PrActions.Cancel),
        })
        {
            routes.MapPost(route, (HttpContext context) =>
                AnswerChosen(context, worker => SubmitRequest(context, action, worker, waiting, isRemote)));
        }

        routes.App.MapGet(PrWatchApp.WaitingTapsRoute, (Delegate)((HttpContext context) =>
            AnswerChosen(context, worker => Task.FromResult(ShowWaiting(context, worker, waiting)))));
        routes.MapPost(PrWatchApp.ChallengeRoute, (HttpContext context) =>
            Answer(context, worker => TapChallenge(context, worker)));
        routes.App.MapGet(PrWatchApp.DevicesRoute, (Delegate)((HttpContext context) => Answer(context, async worker =>
        {
            WorkerState state = await worker.GetStateAsync();
            return state.Devices is { } devices
                ? Json(context, JsonSerializer.Serialize(devices, PrWatchJson.Options), StatusCodes.Status200OK)
                : DeviceError(context, DeviceErrors.NotOnWindows);
        })));
        routes.MapPost(PrWatchApp.StartDeviceRoute, (HttpContext context) =>
            Answer(context, worker => RegisterDevice(context, DeviceCommand.Start, worker)));
        routes.MapPost(PrWatchApp.RegisterDeviceRoute, (HttpContext context) =>
            Answer(context, worker => RegisterDevice(context, DeviceCommand.Register, worker)));
    }

    /// <summary>The route's own answer for the worker that the request means. When it means none, <c>400
    /// worker_required</c> or <c>404 unknown_worker</c>, before the body is read. For a call that got no answer from the
    /// worker, <c>503 worker_not_running</c> when nothing was sent and <c>504 worker_no_answer</c> when a tap or settings
    /// change was.</summary>
    private static Task<IResult> Answer(HttpContext context, Func<IWorkerLink, Task<IResult>> route)
    {
        return AnswerChosen(context, worker => route(worker.Link));
    }

    /// <summary><see cref="Answer"/> for a route that also needs the worker's id.</summary>
    private static async Task<IResult> AnswerChosen(HttpContext context, Func<ChosenWorker, Task<IResult>> route)
    {
        try
        {
            if (WorkerChoice.Find(context, out string error) is not { } worker)
            {
                return Json(context, new JsonObject { ["error"] = error }.ToJsonString(),
                    error == WorkerChoice.Unknown
                        ? StatusCodes.Status404NotFound
                        : StatusCodes.Status400BadRequest);
            }

            return await route(worker);
        }
        catch (WorkerLinkException exception)
        {
            return Json(context, new JsonObject { ["error"] = exception.Code }.ToJsonString(),
                exception.Code == LinkErrors.NoAnswer
                    ? StatusCodes.Status504GatewayTimeout
                    : StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>Sends the tap to the worker and answers the accepted request, or the worker's fixed error code with its
    /// HTTP code. A body over the cap is <c>400 invalid_request</c> and is not sent. Only fixed texts go into an error
    /// response. A waiting tap goes to <see cref="KeepTap"/> instead.</summary>
    private static async Task<IResult> SubmitRequest(HttpContext context, string action, ChosenWorker worker,
        WaitingTaps waiting, bool isRemote)
    {
        byte[]? body = await ReadCapped(context.Request, RequestCommand.MaxBodyBytes);
        if (body is null)
        {
            return RequestError(context, RequestErrors.Invalid);
        }

        if (TapBody.NamesWaiting(body))
        {
            return KeepTap(context, TapBody.Read(action, body), worker.Id, waiting, isRemote);
        }

        RequestAnswer answer = await worker.Link.SubmitRequestAsync(
            new RequestCommand { Action = action, Body = body });
        if (answer.Accepted is not { } accepted)
        {
            return RequestError(context, answer.Error);
        }

        waiting.DropEnded(worker.Id, accepted);
        return Json(context, Done(accepted).ToJsonString(), StatusCodes.Status200OK);
    }

    private static JsonObject Done(PrRequest request)
    {
        return new JsonObject
        {
            ["root"] = request.Root,
            ["action"] = request.Action,
            ["project"] = request.Project,
            ["number"] = request.Number,
            ["headSha"] = request.HeadSha,
        };
    }

    /// <summary>Keeps a waiting tap and answers <c>202</c> with <c>"waiting": true</c>, whether the worker is there or
    /// not; it sends the tap itself then. A tap that is not kept gets a fixed code.</summary>
    private static IResult KeepTap(HttpContext context, TapBody? tap, string? worker, WaitingTaps waiting,
        bool isRemote)
    {
        if (tap?.Waiting is not { } mark || (tap.FaceId is { } faceId && faceId.Challenge != mark.Id))
        {
            return RequestError(context, RequestErrors.Invalid);
        }

        if (isRemote && tap.FaceId is null)
        {
            return RequestError(context, RequestErrors.FaceIdRequired);
        }

        if (waiting.Keep(worker, tap) is { } refusal)
        {
            return RequestError(context, refusal);
        }

        JsonObject done = Done(tap.Request);
        done["waiting"] = true;
        return Json(context, done.ToJsonString(), StatusCodes.Status202Accepted);
    }

    /// <summary>The worker's waiting, expired and ended taps, without their signature and id. It asks no
    /// worker.</summary>
    private static IResult ShowWaiting(HttpContext context, ChosenWorker worker, WaitingTaps waiting)
    {
        return waiting.For(worker.Id) is { } taps
            ? Json(context, JsonSerializer.Serialize(new
            {
                Taps = taps.Select(tap => new
                {
                    tap.Root,
                    tap.Project,
                    tap.Number,
                    tap.Action,
                    tap.Commit,
                    tap.TappedAt,
                    ExpiresAt = tap.TappedAt + WaitingMark.Lifetime,
                    State = tap.Error switch { null => "waiting", RequestErrors.TapExpired => "expired", _ => "ended" },
                    tap.Error,
                }),
            }, PrWatchJson.Options), StatusCodes.Status200OK)
            : RequestError(context, WaitingErrors.Unreadable);
    }

    private static IResult RequestError(HttpContext context, string? code)
    {
        int status = code switch
        {
            RequestErrors.Invalid => StatusCodes.Status400BadRequest,
            RequestErrors.RootNotReady or RequestErrors.Stale or RequestErrors.BaseRefused
                or RequestErrors.DevicesUnreadable or RequestErrors.NoAddress or RequestErrors.NoDevice
                or RequestErrors.MachineIdUnusable or RequestErrors.FaceIdRequired or RequestErrors.FaceIdExpired
                or RequestErrors.FaceIdRefused or RequestErrors.NotOnWindows or RequestErrors.KeyNotPrivate
                or RequestErrors.KeyInvalid or RequestErrors.TapUsed or RequestErrors.TapExpired
                or RequestErrors.TapClock or RequestErrors.NotYet or RequestErrors.TapReplaced
                or RequestErrors.UsedTapsUnusable or WaitingErrors.TapWaiting or WaitingErrors.TooMany =>
                StatusCodes.Status409Conflict,
            RequestErrors.UnknownPr or WorkerChoice.Unknown => StatusCodes.Status404NotFound,
            RequestErrors.WriteFailed or WaitingErrors.NotSaved or WaitingErrors.Unreadable =>
                StatusCodes.Status500InternalServerError,
            _ => throw new InvalidOperationException("The worker's answer has no known error code."),
        };
        return Json(context, new JsonObject { ["error"] = code }.ToJsonString(), status);
    }

    /// <summary>Sends the settings change to the worker, unread, and answers the saved settings, <c>400
    /// invalid_settings</c> with the invalid fields (none for a body over the cap, which is not sent), <c>409</c> with
    /// <c>paths_only_on_machine</c>, <c>remote_settings</c> or a code of Face ID, or <c>500 save_failed</c>.</summary>
    private static async Task<IResult> ChangeSettings(HttpContext context, IWorkerLink worker)
    {
        byte[]? body = await ReadCapped(context.Request, SettingsCommand.MaxBodyBytes);
        if (body is null)
        {
            return InvalidSettings(context, []);
        }

        SettingsAnswer answer = await worker.ChangeSettingsAsync(new SettingsCommand { Body = body });
        return answer switch
        {
            { Error: SettingsErrors.Invalid } => InvalidSettings(context, answer.Fields),
            { Error: SettingsErrors.SaveFailed } => Json(context,
                new JsonObject { ["error"] = SettingsErrors.SaveFailed }.ToJsonString(),
                StatusCodes.Status500InternalServerError),
            {
                Error: SettingsErrors.PathsOnlyOnMachine or SettingsErrors.RemoteSettings
                    or SettingsErrors.DevicesUnreadable or SettingsErrors.NoAddress or SettingsErrors.NoDevice
                    or SettingsErrors.MachineIdUnusable or SettingsErrors.FaceIdRequired
                    or SettingsErrors.FaceIdExpired or SettingsErrors.FaceIdRefused
            } => Json(context,
                new JsonObject { ["error"] = answer.Error }.ToJsonString(), StatusCodes.Status409Conflict),
            { Error: null, Saved: { } saved, Roots: { } roots } =>
                Json(context, SettingsView.Build(saved, roots).ToJsonString(), StatusCodes.Status200OK),
            _ => throw new InvalidOperationException("The worker's answer has no known error code."),
        };
    }

    private static IResult InvalidSettings(HttpContext context, IReadOnlyList<string> fields)
    {
        JsonObject error = new()
        {
            ["error"] = SettingsErrors.Invalid,
            ["fields"] = new JsonArray([.. fields.Select(field => (JsonNode?)JsonValue.Create(field))]),
        };
        return Json(context, error.ToJsonString(), StatusCodes.Status400BadRequest);
    }

    /// <summary>Sends one step of a registration to the worker and answers the challenge, the end of the waiting
    /// request, or the worker's fixed error code. A body over the cap is <c>400 invalid_registration</c> and is not
    /// sent.</summary>
    private static async Task<IResult> RegisterDevice(HttpContext context, string action, IWorkerLink worker)
    {
        byte[]? body = await ReadCapped(context.Request, DeviceCommand.MaxBodyBytes);
        if (body is null)
        {
            return DeviceError(context, DeviceErrors.Invalid);
        }

        DeviceAnswer answer = await worker.RegisterDeviceAsync(new DeviceCommand { Action = action, Body = body });
        return answer switch
        {
            { Error: null, Challenge: { } challenge } when action == DeviceCommand.Start =>
                Json(context, JsonSerializer.Serialize(challenge, PrWatchJson.Options), StatusCodes.Status200OK),
            { Error: null, RequestExpiresAt: { } expiresAt } when action == DeviceCommand.Register =>
                Json(context, JsonSerializer.Serialize(new { RequestExpiresAt = expiresAt }, PrWatchJson.Options),
                    StatusCodes.Status200OK),
            _ => DeviceError(context, answer.Error),
        };
    }

    /// <summary>Asks the worker for the challenge that one tap or settings change signs, or answers the worker's fixed
    /// error code. While the worker is away it is what the worker last said a tap is signed with, with
    /// <c>"waiting": true</c> and no challenge. The request needs no body, and none is read.</summary>
    private static async Task<IResult> TapChallenge(HttpContext context, IWorkerLink worker)
    {
        DeviceAnswer answer;
        try
        {
            answer = await worker.RegisterDeviceAsync(new DeviceCommand { Action = DeviceCommand.Tap, Body = [] });
        }
        catch (WorkerLinkException exception) when (exception.Code == LinkErrors.NotRunning
            && worker is IWaitingSetup { LastSetup: not null })
        {
            WaitingSetup setup = ((IWaitingSetup)worker).LastSetup!;
            return Json(context, JsonSerializer.Serialize(
                new { Waiting = true, setup.Address, setup.Machine, setup.Credentials }, PrWatchJson.Options),
                StatusCodes.Status200OK);
        }

        return answer is { Error: null, Tap: { } challenge }
            ? Json(context, JsonSerializer.Serialize(challenge, PrWatchJson.Options), StatusCodes.Status200OK)
            : DeviceError(context, answer.Error);
    }

    private static IResult DeviceError(HttpContext context, string? code)
    {
        int status = code switch
        {
            DeviceErrors.Invalid => StatusCodes.Status400BadRequest,
            DeviceErrors.NotOnWindows or DeviceErrors.NoAddress or DeviceErrors.ChallengeExpired
                or DeviceErrors.NameTaken or DeviceErrors.AlreadyRegistered or DeviceErrors.TooMany
                or DeviceErrors.Unreadable or DeviceErrors.NoDevice or DeviceErrors.MachineIdUnusable =>
                StatusCodes.Status409Conflict,
            DeviceErrors.SaveFailed => StatusCodes.Status500InternalServerError,
            _ => throw new InvalidOperationException("The worker's answer has no known error code."),
        };
        return Json(context, new JsonObject { ["error"] = code }.ToJsonString(), status);
    }

    private static IResult Json(HttpContext context, string body, int status)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(body, JsonType, statusCode: status);
    }

    /// <summary>The body when it is at most <paramref name="max"/> bytes, else <c>null</c>.</summary>
    internal static async Task<byte[]?> ReadCapped(HttpRequest request, int max)
    {
        if (request.ContentLength > max)
        {
            return null;
        }

        using MemoryStream buffer = new();
        byte[] chunk = new byte[4096];
        int read;
        while ((read = await request.Body.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
