using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PRWatch;

/// <summary>PRWatch's values for RoomKit's core: names, port, release repository and version, its services and
/// its routes. PRWatch has no factory module and no job format.</summary>
internal static class PrWatchApp
{
    public const string SettingsRoute = "/api/settings";

    public const string StatusRoute = "/api/status";

    public const string PrsRoute = "/api/prs";

    public const string LimitsRoute = "/api/limits";

    public const string ReviewRoute = "/api/prs/review";

    public const string MergeRoute = "/api/prs/merge";

    public const string CancelRoute = "/api/prs/cancel";

    /// <summary>The updater's last result and last check, read-only (<see cref="UpdateInfo"/>).</summary>
    public const string UpdateResultRoute = "/api/update-result";

    /// <summary>The largest settings body a <c>POST</c> may send.</summary>
    public const int MaxSettingsBodyBytes = 16 * 1024;

    private const string JsonType = "application/json; charset=utf-8";

    /// <summary>The app's options. The version is this assembly's informational version (<c>dev</c> without
    /// <c>-p:Version</c>), never RoomKit's.</summary>
    public static RoomKitOptions Options { get; } = new()
    {
        AppName = "PRWatch",
        ShortName = "PRWatch",
        DataFolderName = "PRWatch",
        SolutionFileName = "PRWatch.slnx",
        DefaultPort = 8101,
        ReleaseRepository = "nothisisnotdaniel/prwatch",
        InformationalVersion = typeof(PrWatchApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
    };

    /// <summary>The data folder: the folder of RoomKit's token file (config <c>TokenFile</c>, else
    /// <c>~/Library/Application Support/PRWatch</c>).</summary>
    public static string DataFolder(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string? tokenFile = configuration["TokenFile"];
        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            return Path.GetDirectoryName(Path.GetFullPath(tokenFile))!;
        }

        string data = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return Path.Combine(data, Options.DataFolderName);
    }

    /// <summary>Registers the status and settings stores, the usage ledger and the update lock (all in the data folder,
    /// clock from the container), loads the settings at start, so an unreadable file shows in the status at once,
    /// removes an update lock that PRWatch left behind, and adds the watcher with its poll runner, the repository check
    /// and the review runner (<see cref="ClaudeReviewRunner"/> with the config value <c>RunTimeoutSeconds</c>, unless
    /// one is already registered), which is stopped with the app.</summary>
    public static void AddServices(RoomServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        string folder = DataFolder(services.Configuration);
        string? factoryRoot = services.Configuration["FactoryRoot"];
        services.Services.AddSingleton(provider => new StatusStore(folder, provider.GetRequiredService<TimeProvider>()));
        services.Services.AddSingleton(provider => new SettingsStore(
            folder, factoryRoot, provider.GetRequiredService<StatusStore>()));
        services.Services.AddHostedService<SettingsLoader>();
        services.Services.AddSingleton(_ => new UpdateLock(folder));
        services.Services.AddHostedService<UpdateLockCleaner>();
        services.Services.AddSingleton(provider => new UsageLedger(
            folder, provider.GetRequiredService<StatusStore>(), provider.GetRequiredService<TimeProvider>()));
        services.Services.AddSingleton(_ => PollRunner.FromConfiguration(services.Configuration));
        services.Services.TryAddSingleton<IRepositoryCheck>(provider =>
            new RepositoryCheck(provider.GetRequiredService<TimeProvider>()));
        services.Services.TryAddSingleton<IReviewRunner>(provider => new ClaudeReviewRunner(
            provider.GetRequiredService<SettingsStore>(),
            provider.GetRequiredService<StatusStore>(),
            provider.GetRequiredService<UsageLedger>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<UpdateLock>(),
            ClaudeReviewRunner.TimeoutFrom(services.Configuration)));
        // Hosted services stop in reverse order: the watcher first, then the running claude run.
        services.Services.AddHostedService<RunnerStopper>();
        services.Services.AddSingleton<Watcher>();
        services.Services.AddHostedService(provider => provider.GetRequiredService<Watcher>());
    }

    /// <summary>Maps <c>GET</c>/<c>POST /api/settings</c>, <c>GET /api/status</c>, <c>GET /api/prs</c>,
    /// <c>GET /api/limits</c> (<see cref="Limits.Build"/> at the clock's time), <c>GET /api/update-result</c>
    /// (<see cref="UpdateInfo.Read"/> on the data folder at the clock's time; it reads, never writes) and the
    /// request routes
    /// <c>POST /api/prs/review</c>, <c>/api/prs/merge</c> and <c>/api/prs/cancel</c>.</summary>
    public static void Map(RoomRoutes routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        routes.App.MapGet(SettingsRoute, (HttpContext context, SettingsStore settings) =>
            Json(context, SettingsStore.View(settings.Current).ToJsonString(), StatusCodes.Status200OK));
        routes.MapPost(SettingsRoute, ChangeSettings);
        routes.App.MapGet(StatusRoute, (HttpContext context, StatusStore status, UpdateLock updateLock) =>
            Json(context, JsonSerializer.Serialize(status.Current with { UpdateLock = updateLock.Holder() },
                PrWatchJson.Options), StatusCodes.Status200OK));
        routes.App.MapGet(PrsRoute, (HttpContext context, SettingsStore settings, StatusStore status) =>
            Json(context, PrsView(status.Current, settings.Current).ToJsonString(), StatusCodes.Status200OK));
        routes.App.MapGet(LimitsRoute, (HttpContext context, StatusStore status, UsageLedger ledger,
            SettingsStore settings, UpdateLock updateLock, TimeProvider time) => Json(context, JsonSerializer.Serialize(
                Limits.Build(status.Current, ledger.Entries, settings.Current, updateLock.Holder(), time.GetUtcNow()),
                PrWatchJson.Options), StatusCodes.Status200OK));
        string dataFolder = DataFolder(routes.App.Configuration);
        routes.App.MapGet(UpdateResultRoute, (HttpContext context, TimeProvider time) =>
            Json(context, UpdateInfo.Read(dataFolder, time.GetUtcNow()).ToJsonString(), StatusCodes.Status200OK));
        routes.MapPost(ReviewRoute, (HttpContext context, SettingsStore settings, StatusStore status, Watcher watcher,
            TimeProvider time) => SubmitRequest(context, RequestWriter.Review, settings, status, watcher, time));
        routes.MapPost(MergeRoute, (HttpContext context, SettingsStore settings, StatusStore status, Watcher watcher,
            TimeProvider time) => SubmitRequest(context, RequestWriter.Merge, settings, status, watcher, time));
        routes.MapPost(CancelRoute, (HttpContext context, SettingsStore settings, StatusStore status, Watcher watcher,
            TimeProvider time) => SubmitRequest(context, RequestWriter.Cancel, settings, status, watcher, time));
    }

    /// <summary>Checks the body (<c>400 invalid_request</c>, also for a missing or unknown <c>root</c>, a root without
    /// a valid path, or a project outside that root's list), refuses a root whose argv is not pinned (<c>409
    /// root_not_ready</c>; both kinds of the table are pinned, so only a future row gets it), finds the PR among that
    /// root's PRs of the last poll (<c>404 unknown_pr</c>) with the head the user saw (<c>409 stale_request</c>) and a
    /// base PRWatch reviews (<c>409 base_refused</c>, a cancel needs none), writes the request file under that root
    /// only (<c>500 write_failed</c>), sets the PR's <c>request</c> and its tap (<c>taps</c>, at the clock's time) in
    /// the status and, while <c>enabled</c> is on, has the watcher poll at once. Only fixed texts go into the
    /// response.</summary>
    private static async Task<IResult> SubmitRequest(HttpContext context, string action, SettingsStore settings,
        StatusStore status, Watcher watcher, TimeProvider time)
    {
        byte[]? body = await ReadCapped(context.Request, RequestWriter.MaxBodyBytes);
        Settings current = settings.Current;
        PrRequest? request = body is null ? null : RequestWriter.Parse(action, body, kind =>
            current.Root(kind).Path is { } path && SettingsRules.IsFactoryRoot(path)
                ? FactoryInfo.Read(path).Projects
                : null);
        if (request is null || current.Root(request.Root).Path is not { } root)
        {
            return RequestError(context, "invalid_request", StatusCodes.Status400BadRequest);
        }

        if (!RootKinds.IsReady(request.Root))
        {
            return RequestError(context, "root_not_ready", StatusCodes.Status409Conflict);
        }

        PrStatus? pr = status.Current.Prs.FirstOrDefault(item => IsFor(item, request));
        if (pr is null)
        {
            return RequestError(context, "unknown_pr", StatusCodes.Status404NotFound);
        }

        if (pr.HeadSha != request.HeadSha)
        {
            return RequestError(context, "stale_request", StatusCodes.Status409Conflict);
        }

        if (pr.BaseRefused && action != RequestWriter.Cancel)
        {
            return RequestError(context, "base_refused", StatusCodes.Status409Conflict);
        }

        if (!RequestWriter.Write(root, request))
        {
            return RequestError(context, "write_failed", StatusCodes.Status500InternalServerError);
        }

        watcher.NoteRequest(request);
        DateTimeOffset tappedAt = time.GetUtcNow();
        status.Update(previous => previous with
        {
            Prs = [.. previous.Prs.Select(item =>
                IsFor(item, request) && item.HeadSha == request.HeadSha
                    ? item with { Request = request.Action, RequestUnused = false }
                    : item)],
            Taps = previous.Taps.SetItem(
                PrRules.RunKey(request.Root, request.Project, request.Number),
                new TapStatus
                {
                    Root = request.Root,
                    Action = request.Action,
                    HeadSha = request.HeadSha,
                    At = tappedAt,
                }),
        });
        if (settings.Current.Enabled)
        {
            watcher.PollSoon();
        }

        JsonObject done = new()
        {
            ["root"] = request.Root,
            ["action"] = request.Action,
            ["project"] = request.Project,
            ["number"] = request.Number,
            ["headSha"] = request.HeadSha,
        };
        return Json(context, done.ToJsonString(), StatusCodes.Status200OK);
    }

    /// <summary>True when <paramref name="pr"/> is the request's PR: the same root, project and number.</summary>
    private static bool IsFor(PrStatus pr, PrRequest request)
    {
        return pr.Root == request.Root && pr.Project == request.Project && pr.Number == request.Number;
    }

    /// <summary>The PR list as the web app shows it: <c>{"prs":[…]}</c> ordered by root kind (<see cref="RootKinds"/>
    /// order), project and number, each PR with its <c>root</c>, its job, release flag, rework command and round (with
    /// its <c>reuse</c>, <c>nitsOnly</c>, <c>lowNitsOnly</c> and <c>nits</c>), whether its round merges on its own
    /// (<c>mergesAlone</c>, <see cref="PrRules.MergesAlone"/>), its last run (whether it was for the PR's head,
    /// failed, was or will be retried, and its reason; from <c>runs[&lt;kind&gt;/&lt;project&gt;-&lt;n&gt;]</c>, only for a valid
    /// key), the taps of <see cref="PrActions.For"/> and <c>brakeWait</c> (<see cref="BrakeWait"/>). A PR of a kind
    /// whose argv is not pinned (none of the table today) waits with the fixed code
    /// <see cref="PrWaiting.RootNotReady"/>. A run of no listed PR never appears.</summary>
    public static JsonObject PrsView(Status status, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(settings);
        JsonArray prs = [];
        foreach (PrStatus pr in status.Prs
            .OrderBy(item => RootKinds.Order(item.Root))
            .ThenBy(item => item.Project, StringComparer.Ordinal)
            .ThenBy(item => item.Number))
        {
            string key = PrRules.RunKey(pr.Root, pr.Project, pr.Number);
            RunStatus? run = PrRules.IsRunKey(key) && status.Runs.TryGetValue(key, out RunStatus? found) ? found : null;
            prs.Add(new JsonObject
            {
                ["root"] = pr.Root,
                ["project"] = pr.Project,
                ["number"] = pr.Number,
                ["title"] = pr.Title,
                ["author"] = pr.Author,
                ["url"] = pr.Url,
                ["trusted"] = pr.Trusted,
                ["headSha"] = pr.HeadSha,
                ["stage"] = pr.Stage,
                ["request"] = pr.Request,
                ["requestUnused"] = pr.RequestUnused,
                ["waiting"] = RootKinds.IsReady(pr.Root) ? pr.Waiting : PrWaiting.RootNotReady,
                ["baseRefused"] = pr.BaseRefused,
                ["job"] = PrRules.IsJobId(pr.Job) ? pr.Job : null,
                ["release"] = pr.Release,
                ["rework"] = PrRules.IsRework(pr.Rework)
                    ? new JsonObject { ["job"] = pr.Rework!.Job, ["command"] = pr.Rework.Command }
                    : null,
                ["round"] = pr.Round is { } round
                    ? new JsonObject
                    {
                        ["k"] = round.K,
                        ["current"] = round.Current,
                        ["clean"] = round.Clean,
                        ["tests"] = round.Tests,
                        ["mergeable"] = round.Mergeable,
                        ["nitsOnly"] = PrRules.IsNitsOnly(round),
                        ["lowNitsOnly"] = PrRules.IsLowNitsOnly(round),
                        ["nits"] = PrRules.IsNits(round.Nits) ? round.Nits : null,
                        ["reuse"] = PrRules.IsReuse(round.Reuse)
                            ? new JsonObject
                            {
                                ["reused"] = round.Reuse!.Reused,
                                ["reasons"] = new JsonArray([.. round.Reuse.Reasons
                                    .Select(reason => (JsonNode?)JsonValue.Create(reason))]),
                            }
                            : null,
                    }
                    : null,
                ["run"] = run is null
                    ? null
                    : new JsonObject
                    {
                        ["startedAt"] = JsonSerializer.SerializeToNode(run.StartedAt, PrWatchJson.Options),
                        ["endedAt"] = JsonSerializer.SerializeToNode(run.EndedAt, PrWatchJson.Options),
                        ["result"] = run.Result,
                        ["costUsd"] = run.CostUsd,
                        ["current"] = run.HeadSha == pr.HeadSha,
                        ["failed"] = RunJudge.IsFailed(pr, run),
                        ["retried"] = run.Retried,
                        ["willRetry"] = RunJudge.IsRetry(pr, run, settings),
                        ["reason"] = RunJudge.IsFailed(pr, run) ? run.Reason : null,
                    },
                ["mergesAlone"] = PrRules.MergesAlone(pr, settings),
                ["actions"] = new JsonArray([.. PrActions.For(pr, settings, run)
                    .Select(action => (JsonNode?)JsonValue.Create(action))]),
                ["brakeWait"] = BrakeWait(status, pr),
            });
        }

        return new JsonObject { ["prs"] = prs };
    }

    /// <summary>The row's brake hint: <c>{"action":"review|merge|cancel","until":&lt;brake.until or null&gt;}</c> while
    /// the token brake holds and the PR's request still waits for a run (not <c>requestUnused</c>, not used by a run
    /// per <see cref="Watcher.IsRequestUsed"/>, and not a review or merge request of a <c>baseRefused</c> PR, which
    /// starts nothing anyway); else <c>null</c>. It only shows what the brake does: no rule reads it.</summary>
    private static JsonObject? BrakeWait(Status status, PrStatus pr)
    {
        if (!status.Brake.Holding
            || pr.Request is not (RequestWriter.Review or RequestWriter.Merge or RequestWriter.Cancel)
            || pr.RequestUnused
            || Watcher.IsRequestUsed(status, pr)
            || (pr.BaseRefused && pr.Request != RequestWriter.Cancel))
        {
            return null;
        }

        return new JsonObject
        {
            ["action"] = pr.Request,
            ["until"] = JsonSerializer.SerializeToNode(status.Brake.Until, PrWatchJson.Options),
        };
    }

    private static IResult RequestError(HttpContext context, string code, int status)
    {
        return Json(context, new JsonObject { ["error"] = code }.ToJsonString(), status);
    }

    private static async Task<IResult> ChangeSettings(HttpContext context, SettingsStore settings, StatusStore status)
    {
        byte[]? body = await ReadCapped(context.Request, MaxSettingsBodyBytes);
        if (body is null)
        {
            return Invalid(context, []);
        }

        SettingsChange change;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            change = settings.Change(document.RootElement);
        }
        catch (JsonException)
        {
            return Invalid(context, []);
        }

        if (change.SaveFailed)
        {
            return Json(context, "{\"error\":\"save_failed\"}", StatusCodes.Status500InternalServerError);
        }

        if (change.Saved is null)
        {
            return Invalid(context, change.Fields);
        }

        // A saved change is the user's way back from "needs login": the next run checks the login again.
        status.Update(previous => previous with { Login = previous.Login with { State = LoginStatus.Unknown } });
        return Json(context, SettingsStore.View(change.Saved).ToJsonString(), StatusCodes.Status200OK);
    }

    private static IResult Invalid(HttpContext context, IReadOnlyList<string> fields)
    {
        JsonObject error = new()
        {
            ["error"] = "invalid_settings",
            ["fields"] = new JsonArray([.. fields.Select(field => (JsonNode?)JsonValue.Create(field))]),
        };
        return Json(context, error.ToJsonString(), StatusCodes.Status400BadRequest);
    }

    private static IResult Json(HttpContext context, string body, int status)
    {
        context.Response.Headers.CacheControl = "no-store";
        return Results.Text(body, JsonType, statusCode: status);
    }

    /// <summary>The body when it is at most <paramref name="max"/> bytes, else <c>null</c>.</summary>
    private static async Task<byte[]?> ReadCapped(HttpRequest request, int max)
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

    /// <summary>Builds the settings store when the host starts.</summary>
    private sealed class SettingsLoader : IHostedService
    {
        private readonly IServiceProvider services;

        public SettingsLoader(IServiceProvider services)
        {
            this.services = services;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            services.GetRequiredService<SettingsStore>();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>At start, before the watcher, ends the runs no instance is going to end (recorded as <c>stopped</c>,
    /// unless a run of another instance holds the lock) after it removes a <c>.update.lock</c> that holds PRWatch's
    /// marker when the marker's owner is no longer running (a run that never reached its end; a second instance never
    /// removes a live run's lock) and writes the lock's holder to the status when it changed. Any other
    /// <c>.update.lock</c> is the updater's and stays.</summary>
    private sealed class UpdateLockCleaner : IHostedService
    {
        private readonly UpdateLock updateLock;

        private readonly StatusStore status;

        private readonly TimeProvider time;

        public UpdateLockCleaner(UpdateLock updateLock, StatusStore status, TimeProvider time)
        {
            this.time = time;
            this.updateLock = updateLock;
            this.status = status;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            updateLock.ReleaseLeftBehind();
            string? holder = updateLock.Holder();
            bool leftOver = holder != UpdateLock.Run
                && status.Current.Runs.Values.Any(run => run.EndedAt is null);
            if (status.Current.UpdateLock != holder || leftOver)
            {
                DateTimeOffset now = time.GetUtcNow();
                status.Update(previous => previous with
                {
                    UpdateLock = holder,
                    Runs = leftOver
                        ? previous.Runs.ToImmutableSortedDictionary(
                            run => run.Key,
                            run => run.Value.EndedAt is null
                                ? run.Value with { EndedAt = now, Result = RunStatus.Stopped }
                                : run.Value,
                            StringComparer.Ordinal)
                        : previous.Runs,
                });
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>Stops the <see cref="ClaudeReviewRunner"/> (kills a running run, recorded as <c>stopped</c>)
    /// when the host stops.</summary>
    private sealed class RunnerStopper : IHostedService
    {
        private readonly IReviewRunner runner;

        public RunnerStopper(IReviewRunner runner)
        {
            this.runner = runner;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return runner is ClaudeReviewRunner claude ? claude.StopAsync(cancellationToken) : Task.CompletedTask;
        }
    }
}
