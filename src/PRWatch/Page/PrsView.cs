using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch.Page;

/// <summary>The body of <c>GET /api/prs</c>. Pure: it reads the status and the settings it is given, nothing
/// else.</summary>
internal static class PrsView
{
    /// <summary>The PR list as the web app shows it: <c>{"prs":[…]}</c> ordered by root kind (<see cref="RootKinds"/>
    /// order), project and number, each PR with its <c>root</c>, its job, release flag, rework command and round (with
    /// its <c>reuse</c>, <c>nitsOnly</c>, <c>lowNitsOnly</c> and <c>nits</c>), whether its round merges on its own
    /// (<c>mergesAlone</c>, <see cref="PrRules.MergesAlone"/>), its last run (whether it was for the PR's head,
    /// failed, was or will be retried, and its reason; from <c>runs[&lt;kind&gt;/&lt;project&gt;-&lt;n&gt;]</c>, only
    /// for a valid key), the taps of <see cref="PrActions.For"/> and <c>brakeWait</c> (<see cref="BrakeWait"/>). A PR
    /// of a kind whose argv is not pinned (none of the table today) waits with the fixed code <see
    /// cref="PrWaiting.RootNotReady"/>. A run of no listed PR never appears. With
    /// <paramref name="reviewsUnavailable"/> (a worker on Windows) no PR merges on its own, and the answer also has
    /// <c>reviewsUnavailable</c>, for the page's line and its buttons, and <c>gameUnavailable</c>, true when the settings
    /// name a Game Factory root. <c>faceId</c> says whether a tap needs Face ID (<paramref name="faceId"/>),
    /// <c>settingsFaceId</c> whether a settings change does (<paramref name="settingsFaceId"/>).</summary>
    public static JsonObject Build(Status status, Settings settings, bool reviewsUnavailable = false,
        bool faceId = false, bool settingsFaceId = false)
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
                ["requestExpired"] = pr.RequestExpired is PrActions.Merge or PrActions.Consent
                    ? pr.RequestExpired
                    : null,
                ["waiting"] = RootKinds.IsReady(pr.Root) ? pr.Waiting : PrWaiting.RootNotReady,
                ["waitingOn"] = Link.RemoteForms.IsName(pr.WaitingOn) ? pr.WaitingOn : null,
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
                ["mergesAlone"] = !reviewsUnavailable && PrRules.MergesAlone(pr, settings),
                ["actions"] = new JsonArray([.. PrActions.For(pr, settings, run)
                    .Select(action => (JsonNode?)JsonValue.Create(action))]),
                ["brakeWait"] = BrakeWait(status, pr),
            });
        }

        JsonObject view = new() { ["prs"] = prs, ["faceId"] = faceId, ["settingsFaceId"] = settingsFaceId };
        if (reviewsUnavailable)
        {
            view["reviewsUnavailable"] = true;
            view["gameUnavailable"] = settings.Root(RootKinds.Game).Path is not null;
        }

        return view;
    }

    /// <summary>The row's brake hint: <c>{"action":"review|merge|cancel","until":&lt;brake.until or null&gt;}</c> while
    /// the token brake holds and the PR's request still waits for a run (not <c>requestUnused</c>, not expired, not
    /// used by a run per <see cref="PrRules.IsRequestUsed"/>, and not a review or merge request of a <c>baseRefused</c>
    /// PR, which starts nothing anyway); else <c>null</c>. It only shows what the brake does: no rule reads
    /// it.</summary>
    private static JsonObject? BrakeWait(Status status, PrStatus pr)
    {
        if (!status.Brake.Holding
            || pr.Request is not (PrActions.Review or PrActions.Merge or PrActions.Cancel)
            || pr.RequestUnused
            || pr.RequestExpired is not null
            || PrRules.IsRequestUsed(status, pr)
            || (pr.BaseRefused && pr.Request != PrActions.Cancel))
        {
            return null;
        }

        return new JsonObject
        {
            ["action"] = pr.Request,
            ["until"] = JsonSerializer.SerializeToNode(status.Brake.Until, PrWatchJson.Options),
        };
    }
}
