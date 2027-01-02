using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>PRWatch's current state (<c>status.json</c> in the data folder): the last poll, the last run per PR
/// (keyed <c>&lt;kind&gt;/&lt;repo&gt;-&lt;n&gt;</c>, <see cref="PrRules.RunKey"/>), the open PRs of the last poll
/// of every root, the skipped projects, the last pick, the brake, the Claude login, who holds the update lock, the
/// last error, the last good poll and the last poll error per root kind.</summary>
internal sealed record Status
{
    /// <summary>The time of the newest good poll of any root, or <c>null</c> before the first.</summary>
    public DateTimeOffset? LastPoll { get; init; }

    /// <summary>The time of each root kind's last good poll (<see cref="RootKinds"/>); a failed poll keeps the
    /// root's entry, and a root the settings no longer have loses it.</summary>
    public ImmutableSortedDictionary<string, DateTimeOffset> RootPolls { get; init; } =
        ImmutableSortedDictionary.Create<string, DateTimeOffset>(StringComparer.Ordinal);

    public ImmutableSortedDictionary<string, RunStatus> Runs { get; init; } =
        ImmutableSortedDictionary.Create<string, RunStatus>(StringComparer.Ordinal);

    /// <summary>The user's last tap per PR (keyed like <see cref="Runs"/>, the latest wins): what makes a request
    /// count again after a run used it (<see cref="PrRules.IsRequestUsed"/>).</summary>
    public ImmutableSortedDictionary<string, TapStatus> Taps { get; init; } =
        ImmutableSortedDictionary.Create<string, TapStatus>(StringComparer.Ordinal);

    public IReadOnlyList<PrStatus> Prs { get; init; } = [];

    public IReadOnlyList<SkipStatus> Skipped { get; init; } = [];

    public PickStatus? Pick { get; init; }

    public BrakeStatus Brake { get; init; } = new();

    public LoginStatus Login { get; init; } = new();

    /// <summary>The plan usage of the last <c>rate_limit_event</c> of a run, or <c>null</c> before the first.</summary>
    public PlanUsage? PlanUsage { get; init; }

    /// <summary>Who holds <c>.update.lock</c> (<see cref="PRWatch.UpdateLock.Holder"/>): <c>null</c>,
    /// <c>run</c> or <c>updater</c>.</summary>
    public string? UpdateLock { get; init; }

    public StatusError? LastError { get; init; }

    /// <summary>The fixed poll error (one of <see cref="StatusError.PollCodes"/>) of each root kind whose last poll
    /// failed; a later good poll of that root removes its entry.</summary>
    public ImmutableSortedDictionary<string, StatusError> RootErrors { get; init; } =
        ImmutableSortedDictionary.Create<string, StatusError>(StringComparer.Ordinal);

    public static Status Initial { get; } = new();
}

/// <summary>One PR's last run: the head it reviewed, when it started and ended, the exit code, the fixed outcome
/// code (<see cref="Results"/>) and the figures of its last stream-json <c>result</c> event: the cumulative cost,
/// whether any <c>result</c> was an error and the token counts per model (numbers only).</summary>
internal sealed record RunStatus
{
    public const string Ok = "ok";

    public const string Error = "error";

    public const string Budget = "budget";

    public const string Timeout = "timeout";

    public const string OutputTooLarge = "output_too_large";

    public const string Auth = "auth";

    public const string Stopped = "stopped";

    /// <summary>A review run that ended well but left no finished round (set when a poll judges it).</summary>
    public const string NoRound = "no_round";

    public static readonly string[] Results = [Ok, Error, Budget, Timeout, OutputTooLarge, Auth, Stopped, NoRound];

    /// <summary>The kind of the PR's root (<see cref="RootKinds"/>); an entry of the old shape is
    /// <c>claude</c>.</summary>
    public string Root { get; init; } = RootKinds.Claude;

    public string? HeadSha { get; init; }

    public DateTimeOffset? StartedAt { get; init; }

    /// <summary>The request handed to the run (one of <see cref="PrRules.Requests"/>), or <c>null</c>.</summary>
    public string? Request { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public int? ExitCode { get; init; }

    public string? Result { get; init; }

    public double? CostUsd { get; init; }

    public bool? IsError { get; init; }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, double>>? ModelUsage { get; init; }

    /// <summary>Whether the review run failed, that is ended without a finished round (<see cref="RunJudge"/>);
    /// <c>null</c> while it is not judged.</summary>
    public bool? Failed { get; init; }

    /// <summary>True when PRWatch has started this head once more on its own after a failed run; every later run of
    /// the head keeps it.</summary>
    public bool Retried { get; init; }

    /// <summary>The text of the run's last <c>result</c> event after <see cref="RunReason.Sanitize"/>, or
    /// <c>null</c>: untrusted text that is only shown.</summary>
    public string? Reason { get; init; }
}

/// <summary>One tap of the user: the action (one of <see cref="PrRules.Requests"/>), the head it named and when
/// PRWatch wrote it (the clock's time).</summary>
internal sealed record TapStatus
{
    /// <summary>The kind of the PR's root (<see cref="RootKinds"/>); an entry of the old shape is
    /// <c>claude</c>.</summary>
    public string Root { get; init; } = RootKinds.Claude;

    public required string Action { get; init; }

    public required string HeadSha { get; init; }

    public required DateTimeOffset At { get; init; }

    /// <summary>When the factory stops accepting the tap's signature; <c>null</c> for an unsigned tap, which never
    /// expires.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>True once a poll that started after a signed tap and ended before <see cref="ExpiresAt"/> listed the
    /// PR at the tapped head without a request: the factory took the file.</summary>
    public bool Taken { get; init; }
}

/// <summary>The Claude plan usage from a run's last <c>rate_limit_event</c>: the five-hour and seven-day windows,
/// whether the plan said it is limited, and when PRWatch read it.</summary>
internal sealed record PlanUsage
{
    public UsageWindow? FiveHour { get; init; }

    public UsageWindow? SevenDay { get; init; }

    public bool Limited { get; init; }

    public DateTimeOffset? At { get; init; }
}

/// <summary>One plan usage window: its <c>utilization</c> and when it resets.</summary>
internal sealed record UsageWindow
{
    public double? Utilization { get; init; }

    public DateTimeOffset? ResetsAt { get; init; }
}

/// <summary>One open PR as the last poll saw it. <see cref="Title"/>, <see cref="Author"/> and <see cref="Url"/>
/// are untrusted text (capped; the URL only in its exact GitHub form). <see cref="HeadSeenAt"/> is when PRWatch
/// first saw <see cref="HeadSha"/> on this PR.</summary>
internal sealed record PrStatus
{
    /// <summary>The kind of the root that polled the PR (<see cref="RootKinds"/>); an entry of the old shape is
    /// <c>claude</c>.</summary>
    public string Root { get; init; } = RootKinds.Claude;

    public required string Project { get; init; }

    public required int Number { get; init; }

    public required string Title { get; init; }

    public required string Author { get; init; }

    public string? Url { get; init; }

    public required string HeadSha { get; init; }

    public required DateTimeOffset HeadSeenAt { get; init; }

    public required bool Trusted { get; init; }

    public string? Request { get; init; }

    /// <summary>True when the last run already used <see cref="Request"/> (the file was left behind): the PR is
    /// judged as if it had no request until the user taps again.</summary>
    public bool RequestUnused { get; init; }

    /// <summary>The user's signed tap that expired before anything used it (<see cref="PrRules.ExpiredTap"/>):
    /// <c>merge</c> or <c>consent</c>, else <c>null</c>. The worker works it out for every state it hands over;
    /// <c>status.json</c> never holds one. The PR is then judged as if it had no request.</summary>
    public string? RequestExpired { get; init; }

    /// <summary>Why the PR waits: the code of its last failed check or claim before a run (one of
    /// <see cref="PrWaiting.All"/>), or <c>null</c>.</summary>
    public string? Waiting { get; init; }

    /// <summary>The name of the machine the PR waits for (<see cref="PrWaiting.Tagged"/>) or that reviewed it
    /// (<see cref="PrWaiting.ReviewedElsewhere"/>); <c>null</c> when there is none that may be shown
    /// (<see cref="PRWatch.Link.RemoteForms.IsName"/>).</summary>
    public string? WaitingOn { get; init; }

    public RoundStatus? Round { get; init; }

    /// <summary>True when the polled base is not the branch <c>pr fetch</c> accepts (<see cref="PrRules.IsBase"/>):
    /// only a <c>cancel</c> request starts a run. The base's name is never kept.</summary>
    public bool BaseRefused { get; init; }

    /// <summary>The PR's stage from the poll: one of <see cref="PrRules.Stages"/>, else <c>null</c>.</summary>
    public string? Stage { get; init; }

    /// <summary>The factory job whose branch <c>factory/&lt;id&gt;</c> the PR comes from (a valid
    /// <see cref="PrRules.IsJobId"/>), else <c>null</c>. Changes no start, retry, consent or merge rule.</summary>
    public string? Job { get; init; }

    /// <summary>True when the PR is a release (<see cref="PrRules.IsRelease"/>: its polled base is <c>main</c> or the
    /// poll says <c>release</c>). It drives the merge rule: a release merges only on a Merge tap
    /// (<see cref="PrActions"/>) and its run never gets <c>FACTORY_PR_AUTOMERGE</c>.</summary>
    public bool Release { get; init; }

    /// <summary>The <c>/factory rework</c> command for the PR's job when its round has findings, rebuilt and
    /// checked (<see cref="PrRules.IsRework"/>), else <c>null</c>; only shown.</summary>
    public ReworkStatus? Rework { get; init; }

    /// <summary>The poll's <c>ci</c>: <c>null</c> when the field is missing, <c>true</c> only for the JSON value
    /// <c>true</c>, <c>false</c> for any other present value (<see cref="PrRules.ReadCi"/>). Read only by
    /// <see cref="PrRules.MayAutoMerge"/>.</summary>
    public bool? Ci { get; init; }
}

/// <summary>A PR's rework hint: its job id and the exact command <c>/factory rework &lt;job&gt;
/// --from-pr</c>.</summary>
internal sealed record ReworkStatus
{
    public required string Job { get; init; }

    public required string Command { get; init; }
}

/// <summary>How <c>job.py pr reuse</c> ended for a round: the job's reviews reused, or a full review with its
/// reasons (untrusted text after <see cref="RunReason.Sanitize"/>, at most <see cref="PrRules.MaxReuseReasons"/>;
/// empty when reused).</summary>
internal sealed record ReuseStatus
{
    public required bool Reused { get; init; }

    public IReadOnlyList<string> Reasons { get; init; } = [];
}

/// <summary>Why a PR that needs a run waits: the fixed codes of a failed <see cref="IRepositoryCheck"/> or of a claim that
/// <see cref="IReviewTag"/> did not give.</summary>
internal static class PrWaiting
{
    public const string Unreachable = "unreachable";

    public const string Timeout = "timeout";

    /// <summary><c>git ls-remote</c> passed but <c>gh api user</c> exited non-zero: the login check failed, which a
    /// GitHub API outage causes as well as a bad login.</summary>
    public const string LoginCheckFailed = "login_check_failed";

    /// <summary>The PR could not be tagged on GitHub, or its tag could not be read.</summary>
    public const string TagFailed = "tag_failed";

    /// <summary>Another machine's tag is on the PR.</summary>
    public const string Tagged = "tagged";

    /// <summary>Another machine has reviewed this head.</summary>
    public const string ReviewedElsewhere = "reviewed_elsewhere";

    public static readonly string[] All =
        [Unreachable, Timeout, LoginCheckFailed, TagFailed, Tagged, ReviewedElsewhere];

    /// <summary>The waiting code <c>/api/prs</c> shows for every PR of a kind whose argv is not pinned
    /// (<see cref="RootKinds.IsReady"/>; both kinds of the table are pinned, so only a future row shows it); never
    /// stored.</summary>
    public const string RootNotReady = "root_not_ready";
}

/// <summary>A PR's latest review round: its number, the head it reviewed, whether that is the PR's head now, whether it
/// came out clean and was commented (finished), its tests verdict (one of <see cref="PrRules.TestResults"/> or
/// <c>null</c>) and whether GitHub can merge it (<c>null</c> when unknown).</summary>
internal sealed record RoundStatus
{
    public required int K { get; init; }

    public required string HeadSha { get; init; }

    public required bool Current { get; init; }

    public required bool Clean { get; init; }

    public string? Tests { get; init; }

    public bool? Mergeable { get; init; }

    /// <summary>True when the round's review was posted; <c>pr fetch</c> makes a round before any review, so
    /// <see cref="Current"/> alone says nothing about that.</summary>
    public bool Commented { get; init; }

    /// <summary>The round's <c>pr reuse</c> outcome (<see cref="PrRules.ReadReuse"/>), or <c>null</c>.</summary>
    public ReuseStatus? Reuse { get; init; }

    /// <summary>True only for a round with no problem but nits (<see cref="PrRules.ReadNitsOnly"/>): it merges
    /// only on a Merge tap, never on auto-merge alone, unless every nit is low (<see cref="LowNitsOnly"/>).</summary>
    public bool NitsOnly { get; init; }

    /// <summary>True only for a nit-only round whose nits are all <c>[nit:low]</c>
    /// (<see cref="PrRules.ReadLowNitsOnly"/>): a trusted <c>claude</c> PR's run may merge it on its own
    /// (<see cref="PrRules.MergesAlone"/>).</summary>
    public bool LowNitsOnly { get; init; }

    /// <summary>The round's nit count from the poll when it is an integer from 0 to <see cref="PrRules.MaxNits"/>
    /// (<see cref="PrRules.ReadNits"/>), else <c>null</c>.</summary>
    public int? Nits { get; init; }
}

/// <summary>A project the last poll could not read or the watcher leaves alone, with a fixed reason code.</summary>
internal sealed record SkipStatus
{
    public const string GhMissing = "gh_missing";

    public const string NoRemote = "no_remote";

    public const string GhFailed = "gh_failed";

    public const string Unknown = "unknown";

    public const string JobActive = "job_active";

    public static readonly string[] Reasons = [GhMissing, NoRemote, GhFailed, Unknown, JobActive];

    /// <summary>The kind of the root the project belongs to; an entry of the old shape is <c>claude</c>.</summary>
    public string Root { get; init; } = RootKinds.Claude;

    public required string Project { get; init; }

    public required string Reason { get; init; }
}

/// <summary>The PR the last poll picked for a review, and when.</summary>
internal sealed record PickStatus
{
    /// <summary>The kind of the PR's root; an entry of the old shape is <c>claude</c>.</summary>
    public string Root { get; init; } = RootKinds.Claude;

    public required string Project { get; init; }

    public required int Number { get; init; }

    public required string HeadSha { get; init; }

    public required DateTimeOffset At { get; init; }
}

/// <summary>Whether the token brake holds, why (one of <see cref="TokenBrake.Reasons"/>) and until when.</summary>
internal sealed record BrakeStatus
{
    public bool Holding { get; init; }

    public string? Reason { get; init; }

    public DateTimeOffset? Until { get; init; }
}

/// <summary>The Claude login: <see cref="State"/> is one of <see cref="LoginStates"/>.</summary>
internal sealed record LoginStatus
{
    public const string Unknown = "unknown";

    public const string Ok = "ok";

    public const string NeedsLogin = "needs_login";

    public static readonly string[] LoginStates = [Unknown, Ok, NeedsLogin];

    /// <summary>How long before the credential expires PRWatch warns.</summary>
    public static readonly TimeSpan WarnBefore = TimeSpan.FromDays(7);

    public string State { get; init; } = Unknown;

    public DateTimeOffset? CredentialExpiresAt { get; init; }

    /// <summary>True when now is within <see cref="WarnBefore"/> of <see cref="CredentialExpiresAt"/> (or past
    /// it).</summary>
    public bool ExpiresSoon { get; init; }

    /// <summary>Whether a credential that expires at <paramref name="expiresAt"/> expires soon at
    /// <paramref name="now"/>.</summary>
    public static bool IsExpiringSoon(DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        return expiresAt is { } at && now >= at - WarnBefore;
    }
}

/// <summary>The last error: a fixed code and when it happened.</summary>
internal sealed record StatusError(string Code, DateTimeOffset At)
{
    public const string SettingsUnreadable = "settings_unreadable";

    public const string StatusWriteFailed = "status_write_failed";

    public const string PythonMissing = "python_missing";

    /// <summary>Only on Windows, like <see cref="GhMissing"/>: there no poll starts without them.</summary>
    public const string GitMissing = "git_missing";

    public const string GhMissing = "gh_missing";

    public const string PollTimeout = "poll_timeout";

    public const string PollFailed = "poll_failed";

    public const string PollOutputInvalid = "poll_output_invalid";

    public const string ClaudeNotFound = "claude_not_found";

    public const string ModelUnknown = "model_unknown";

    public const string RunFailed = "run_failed";

    public const string LedgerWriteFailed = "ledger_write_failed";

    /// <summary>The codes a started run clears.</summary>
    public static readonly string[] RunCodes = [ClaudeNotFound, ModelUnknown, RunFailed];

    /// <summary>The codes a successful poll clears.</summary>
    public static readonly string[] PollCodes =
        [PythonMissing, GitMissing, GhMissing, PollTimeout, PollFailed, PollOutputInvalid];
}

/// <summary>The JSON form of the status and settings: camelCase names, nulls written, times as UTC ISO-8601
/// (<c>2026-11-26T10:00:00.000Z</c>).</summary>
internal static class PrWatchJson
{
    public static readonly JsonSerializerOptions Options = Create(indented: false);

    public static readonly JsonSerializerOptions FileOptions = Create(indented: true);

    private static JsonSerializerOptions Create(bool indented)
    {
        JsonSerializerOptions options = new(JsonSerializerDefaults.Web)
        {
            PropertyNameCaseInsensitive = false,
            WriteIndented = indented,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        };
        options.Converters.Add(new UtcTimeConverter());
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private sealed class UtcTimeConverter : JsonConverter<DateTimeOffset>
    {
        private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

        public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            string? text = reader.GetString();
            if (text is null || !DateTimeOffset.TryParse(
                text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out DateTimeOffset value))
            {
                throw new JsonException("bad time");
            }

            return value.ToUniversalTime();
        }

        public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
        {
            writer.WriteStringValue(value.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture));
        }
    }
}

/// <summary>The checks on PR data from <c>job.py pr poll</c> and from <c>status.json</c>: names, numbers, shas,
/// URLs, request actions, text caps and <c>runs</c> keys.</summary>
internal static partial class PrRules
{
    public const int MaxNumber = 999_999_999;

    public const int MaxTitle = 200;

    public const int MaxAuthor = 100;

    public const int MaxPrs = 500;

    /// <summary>The most <c>pr reuse</c> reasons a round keeps.</summary>
    public const int MaxReuseReasons = 5;

    /// <summary>The most nits a round may report; a larger count is not trusted.</summary>
    public const int MaxNits = 20;

    public static readonly string[] Requests = ["review", "merge", "cancel"];

    /// <summary>The PR stages of <c>job.py pr poll</c> that PRWatch keeps.</summary>
    public static readonly string[] Stages = ["review", "merged", "closed"];

    /// <summary>The round tests verdicts of <c>job.py pr poll</c> that PRWatch keeps.</summary>
    public static readonly string[] TestResults = ["pass", "fail", "none"];

    /// <summary><c>null</c> or one of <see cref="Stages"/>.</summary>
    public static bool IsStage(string? stage)
    {
        return stage is null || Stages.Contains(stage, StringComparer.Ordinal);
    }

    /// <summary><c>null</c> or one of <see cref="TestResults"/>.</summary>
    public static bool IsTests(string? tests)
    {
        return tests is null || TestResults.Contains(tests, StringComparer.Ordinal);
    }

    /// <summary>True for the bases the PR's root kind takes. <c>claude</c> (what <c>job.py pr fetch</c> takes):
    /// exactly <c>develop</c> or <c>main</c> (a release PR) for every project, <c>factory</c> included.
    /// <c>game</c>: exactly <c>develop</c> or <c>main</c> for every project. Any other kind: none.</summary>
    public static bool IsBase(string kind, string project, string? branch)
    {
        return kind switch
        {
            RootKinds.Claude => branch is "main" or "develop",
            RootKinds.Game => branch is "main" or "develop",
            _ => false,
        };
    }

    /// <summary>Whether the PR's <c>ci</c> lets a run of its root kind get <c>FACTORY_PR_AUTOMERGE</c> (the root's
    /// setting and "no release" are checked apart). <c>claude</c>: a missing <c>ci</c> (<c>null</c>; today's
    /// <c>pr poll</c> has none) passes, any present value but JSON <c>true</c> blocks. <c>game</c>: only
    /// <c>true</c> passes ("unknown counts as no CI"). Any other kind: never.</summary>
    public static bool MayAutoMerge(string kind, bool? ci)
    {
        return kind switch
        {
            RootKinds.Claude => ci is null or true,
            RootKinds.Game => ci is true,
            _ => false,
        };
    }

    /// <summary>A polled or stored PR object's <c>ci</c>: <c>null</c> when it has no such field, <c>true</c> only
    /// for the JSON value <c>true</c>, else <c>false</c> (<c>false</c>, <c>null</c>, a string, anything).</summary>
    public static bool? ReadCi(JsonElement pr)
    {
        if (pr.ValueKind != JsonValueKind.Object || !pr.TryGetProperty("ci", out JsonElement value))
        {
            return null;
        }

        return value.ValueKind == JsonValueKind.True;
    }

    /// <summary>True when the PR is a release: its polled base is exactly <c>main</c> or the poll's
    /// <c>release</c> is <c>true</c>. Either signal is enough.</summary>
    public static bool IsRelease(string? branch, bool polledRelease)
    {
        return branch == "main" || polledRelease;
    }

    /// <summary>A project name that can be the first part of a <c>runs</c> key.</summary>
    public static bool IsProjectName(string? name)
    {
        return name is not null && ProjectPattern().IsMatch(name);
    }

    public static bool IsNumber(int number)
    {
        return number is >= 1 and <= MaxNumber;
    }

    /// <summary>40 lowercase hex characters.</summary>
    public static bool IsSha(string? sha)
    {
        return sha is not null && ShaPattern().IsMatch(sha);
    }

    /// <summary><c>null</c> or one of <see cref="Requests"/>.</summary>
    public static bool IsRequest(string? request)
    {
        return request is null || Requests.Contains(request, StringComparer.Ordinal);
    }

    /// <summary>True only for exactly
    /// <c>https://github.com/&lt;owner&gt;/&lt;repo&gt;/pull/&lt;number&gt;</c>.</summary>
    public static bool IsPullUrl(string? url, int number)
    {
        if (url is null)
        {
            return false;
        }

        Match match = UrlPattern().Match(url);
        return match.Success
            && string.Equals(match.Groups["n"].Value, number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    /// <summary>The key of a PR in <c>runs</c> and <c>taps</c>: <c>&lt;kind&gt;/&lt;project&gt;-&lt;number&gt;</c>,
    /// so the same project and number in two roots never share an entry.</summary>
    public static string RunKey(string root, string project, int number)
    {
        return root + "/" + PrFolder(project, number);
    }

    /// <summary>The PR's folder name under its root's <c>factory/prs/</c>:
    /// <c>&lt;project&gt;-&lt;number&gt;</c>.</summary>
    public static string PrFolder(string project, int number)
    {
        return project + "-" + number.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>True for a key <c>&lt;kind&gt;/&lt;repo&gt;-&lt;n&gt;</c> with a kind of <see cref="RootKinds"/>,
    /// a plain repo name and n from 1 to 999999999.</summary>
    public static bool IsRunKey(string key)
    {
        int slash = key.IndexOf('/', StringComparison.Ordinal);
        return slash > 0 && RootKinds.IsKind(key[..slash]) && IsFolderKey(key[(slash + 1)..]);
    }

    /// <summary>True for a key of the old shape, <c>&lt;repo&gt;-&lt;n&gt;</c> (no kind; it loads as
    /// <c>claude</c>).</summary>
    public static bool IsFolderKey(string key)
    {
        return RunKeyPattern().IsMatch(key);
    }

    /// <summary>The kind part of a valid run key (everything before the <c>/</c>); empty for a key without
    /// one.</summary>
    public static string RunKeyRoot(string key)
    {
        int slash = key.IndexOf('/', StringComparison.Ordinal);
        return slash < 0 ? string.Empty : key[..slash];
    }

    /// <summary>The project part of a valid run key (between the <c>/</c> and the last <c>-</c>).</summary>
    public static string RunKeyProject(string key)
    {
        int slash = key.IndexOf('/', StringComparison.Ordinal);
        int dash = key.LastIndexOf('-');
        return dash > slash ? key[(slash + 1)..dash] : key[(slash + 1)..];
    }

    /// <summary>The folder part of a valid run key (everything after the <c>/</c>).</summary>
    public static string RunKeyFolder(string key)
    {
        return key[(key.IndexOf('/', StringComparison.Ordinal) + 1)..];
    }

    /// <summary>At most <paramref name="max"/> UTF-16 units, never ending in half a surrogate pair.</summary>
    public static string Cap(string text, int max)
    {
        if (text.Length <= max)
        {
            return text;
        }

        int length = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..length];
    }

    /// <summary>A full match of job.py's <c>JOB_ID</c>: <c>&lt;number&gt;-&lt;slug&gt;</c>, optionally <c>.</c>
    /// plus a UUID4 in hex.</summary>
    public static bool IsJobId(string? job)
    {
        return job is not null && JobIdPattern().IsMatch(job);
    }

    /// <summary>The only rework command PRWatch shows: <c>/factory rework &lt;job&gt; --from-pr</c>.</summary>
    public static string ReworkCommand(string job)
    {
        return "/factory rework " + job + " --from-pr";
    }

    /// <summary>A rework hint with a valid job id and exactly its <see cref="ReworkCommand"/>.</summary>
    public static bool IsRework(ReworkStatus? rework)
    {
        return rework is not null
            && IsJobId(rework.Job)
            && string.Equals(rework.Command, ReworkCommand(rework.Job), StringComparison.Ordinal);
    }

    /// <summary>A reuse outcome as <see cref="ReadReuse"/> keeps it: no reasons when reused, else at most
    /// <see cref="MaxReuseReasons"/> non-empty ones of at most <see cref="RunReason.MaxLength"/> characters.</summary>
    public static bool IsReuse(ReuseStatus? reuse)
    {
        return reuse is not null
            && reuse.Reasons is not null
            && (reuse.Reused
                ? reuse.Reasons.Count == 0
                : reuse.Reasons.Count <= MaxReuseReasons
                    && reuse.Reasons.All(reason => reason is { Length: > 0 and <= RunReason.MaxLength }));
    }

    /// <summary>The <c>job</c> of a polled or stored PR object when it is a string that
    /// <see cref="IsJobId"/> accepts, else <c>null</c>.</summary>
    public static string? ReadJob(JsonElement pr)
    {
        return pr.ValueKind == JsonValueKind.Object
            && pr.TryGetProperty("job", out JsonElement value)
            && value.ValueKind == JsonValueKind.String
            && value.GetString() is { } job
            && IsJobId(job)
                ? job
                : null;
    }

    /// <summary>True only when the PR object's <c>release</c> is the JSON value <c>true</c>.</summary>
    public static bool ReadRelease(JsonElement pr)
    {
        return pr.ValueKind == JsonValueKind.Object
            && pr.TryGetProperty("release", out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>The PR object's <c>rework</c> when it is <c>{job, command}</c> with a valid job id and exactly its
    /// <see cref="ReworkCommand"/>, else <c>null</c>.</summary>
    public static ReworkStatus? ReadRework(JsonElement pr)
    {
        if (pr.ValueKind != JsonValueKind.Object
            || !pr.TryGetProperty("rework", out JsonElement value)
            || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("job", out JsonElement job)
            || job.ValueKind != JsonValueKind.String
            || !value.TryGetProperty("command", out JsonElement command)
            || command.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        ReworkStatus rework = new() { Job = job.GetString()!, Command = command.GetString()! };
        return IsRework(rework) ? rework : null;
    }

    /// <summary>The round object's <c>reuse</c>: <c>{reused: true}</c>, or <c>{reused: false, reasons}</c> with
    /// the string reasons only, the first <see cref="MaxReuseReasons"/>, each through
    /// <see cref="RunReason.Sanitize"/> (an empty one is dropped). Anything else is <c>null</c>.</summary>
    public static ReuseStatus? ReadReuse(JsonElement round)
    {
        if (round.ValueKind != JsonValueKind.Object
            || !round.TryGetProperty("reuse", out JsonElement value)
            || value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("reused", out JsonElement reused)
            || reused.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            return null;
        }

        if (reused.ValueKind == JsonValueKind.True)
        {
            return new ReuseStatus { Reused = true };
        }

        if (!value.TryGetProperty("reasons", out JsonElement reasons) || reasons.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        List<string> kept = [.. reasons.EnumerateArray()
            .Where(reason => reason.ValueKind == JsonValueKind.String)
            .Take(MaxReuseReasons)
            .Select(reason => RunReason.Sanitize(reason.GetString()))
            .OfType<string>()];
        return new ReuseStatus { Reused = false, Reasons = kept };
    }

    /// <summary>A nit count PRWatch keeps: from 0 to <see cref="MaxNits"/>.</summary>
    public static bool IsNits(int? nits)
    {
        return nits is >= 0 and <= MaxNits;
    }

    /// <summary>True when the round is nit-only by the rule <see cref="ReadNitsOnly"/> applies: not clean, marked
    /// nit-only and with 1 to <see cref="MaxNits"/> nits.</summary>
    public static bool IsNitsOnly(RoundStatus? round)
    {
        return round is { Clean: false, NitsOnly: true, Nits: >= 1 and <= MaxNits };
    }

    /// <summary>True when the round is nit-only (<see cref="IsNitsOnly"/>) and every nit is low
    /// (<see cref="RoundStatus.LowNitsOnly"/>).</summary>
    public static bool IsLowNitsOnly(RoundStatus? round)
    {
        return IsNitsOnly(round) && round!.LowNitsOnly;
    }

    /// <summary>True when the PR's current round merges inside its review run without a tap: the author is
    /// trusted, the root's <c>autoMergeTrusted</c> is on, its <c>ci</c> passes <see cref="MayAutoMerge"/>, it is no
    /// release, and the round is current and either clean (any kind) or low-nit-only (<see cref="IsLowNitsOnly"/>)
    /// on a <c>claude</c> root, since only the factory's <c>job.py pr merge</c> merges such a round on
    /// <c>FACTORY_PR_AUTOMERGE</c>.</summary>
    public static bool MergesAlone(PrStatus pr, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(pr);
        ArgumentNullException.ThrowIfNull(settings);
        if (!pr.Trusted
            || pr.Release
            || !settings.Root(pr.Root).AutoMergeTrusted
            || !MayAutoMerge(pr.Root, pr.Ci)
            || pr.Round is not { Current: true } round)
        {
            return false;
        }

        return round.Clean || (IsLowNitsOnly(round) && pr.Root == RootKinds.Claude);
    }

    /// <summary>True when <paramref name="pr"/>'s request counts for nothing (it is judged as no request): the
    /// PR's last tap named another head (the author pushed since; the leftover file starts no run for the new
    /// head), or the PR's last run was handed a request and either there is no tap or the run was for the PR's
    /// head and started no earlier than the tap.</summary>
    public static bool IsRequestUsed(Status status, PrStatus pr)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(pr);
        if (pr.Request is null)
        {
            return false;
        }

        string key = RunKey(pr.Root, pr.Project, pr.Number);
        status.Taps.TryGetValue(key, out TapStatus? tap);
        if (tap is not null && tap.HeadSha != pr.HeadSha)
        {
            return true;
        }

        if (!status.Runs.TryGetValue(key, out RunStatus? run) || run.Request is null)
        {
            return false;
        }

        return tap is null || IsHandedTap(run, pr, tap);
    }

    /// <summary>The PR's signed tap when it has expired (<see cref="PrActions.Merge"/> or
    /// <see cref="PrActions.Consent"/>), else <c>null</c>: <paramref name="now"/> is past its
    /// <see cref="TapStatus.ExpiresAt"/>, the PR still has the tapped head, no run that was handed a request for that
    /// head started at or after the tap, and no poll found the file taken in time.</summary>
    public static string? ExpiredTap(Status status, PrStatus pr, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(pr);
        string key = RunKey(pr.Root, pr.Project, pr.Number);
        if (!status.Taps.TryGetValue(key, out TapStatus? tap)
            || tap.ExpiresAt is not { } expiresAt
            || now <= expiresAt
            || tap.Taken
            || tap.HeadSha != pr.HeadSha
            || (status.Runs.TryGetValue(key, out RunStatus? run) && IsHandedTap(run, pr, tap)))
        {
            return null;
        }

        return tap.Action == PrActions.Merge ? PrActions.Merge : PrActions.Consent;
    }

    /// <summary>True when <paramref name="run"/> was handed a request for the PR's head and started no earlier than
    /// <paramref name="tap"/>.</summary>
    private static bool IsHandedTap(RunStatus run, PrStatus pr, TapStatus tap)
    {
        return run.Request is not null
            && run.HeadSha == pr.HeadSha
            && run.StartedAt is { } started
            && started >= tap.At;
    }

    /// <summary>The round object's <c>nits</c> when it is a JSON integer from 0 to <see cref="MaxNits"/>, else
    /// <c>null</c>.</summary>
    public static int? ReadNits(JsonElement round)
    {
        return round.ValueKind == JsonValueKind.Object
            && round.TryGetProperty("nits", out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetInt32(out int nits)
            && IsNits(nits)
                ? nits
                : null;
    }

    /// <summary>True only when the round object's <c>clean</c> is the JSON value <c>false</c>, its <c>nitsOnly</c>
    /// is the JSON value <c>true</c> and its <c>nits</c> is an integer from 1 to <see cref="MaxNits"/>.</summary>
    public static bool ReadNitsOnly(JsonElement round)
    {
        return round.ValueKind == JsonValueKind.Object
            && round.TryGetProperty("clean", out JsonElement clean)
            && clean.ValueKind == JsonValueKind.False
            && round.TryGetProperty("nitsOnly", out JsonElement value)
            && value.ValueKind == JsonValueKind.True
            && ReadNits(round) is >= 1;
    }

    /// <summary>True only when the round is nit-only by <see cref="ReadNitsOnly"/> and its <c>lowNitsOnly</c> is
    /// the JSON value <c>true</c>.</summary>
    public static bool ReadLowNitsOnly(JsonElement round)
    {
        return ReadNitsOnly(round)
            && round.TryGetProperty("lowNitsOnly", out JsonElement value)
            && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>A stored PR that keeps every rule (used when <c>status.json</c> is loaded).</summary>
    public static bool IsValid(PrStatus pr)
    {
        return RootKinds.IsKind(pr.Root)
            && IsProjectName(pr.Project)
            && IsNumber(pr.Number)
            && pr.Title is not null && pr.Title.Length <= MaxTitle
            && pr.Author is not null && pr.Author.Length <= MaxAuthor
            && (pr.Url is null || IsPullUrl(pr.Url, pr.Number))
            && IsSha(pr.HeadSha)
            && IsRequest(pr.Request)
            && pr.RequestExpired is null or PrActions.Merge or PrActions.Consent
            && IsStage(pr.Stage)
            && (pr.WaitingOn is null || Link.RemoteForms.IsName(pr.WaitingOn))
            && (pr.Job is null || IsJobId(pr.Job))
            && (pr.Rework is null || IsRework(pr.Rework))
            && (pr.Round is null || (IsSha(pr.Round.HeadSha) && IsTests(pr.Round.Tests)
                && (pr.Round.Reuse is null || IsReuse(pr.Round.Reuse))));
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ProjectPattern();

    [GeneratedRegex(
        @"\A[0-9]{3,}-[a-z0-9]+(?:-[a-z0-9]+){0,4}(?:\.[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15})?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex JobIdPattern();

    [GeneratedRegex(@"\A[0-9a-f]{40}\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex ShaPattern();

    [GeneratedRegex(
        @"\Ahttps://github\.com/[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}/pull/(?<n>[1-9][0-9]{0,8})\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,63}-[1-9][0-9]{0,8}\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex RunKeyPattern();
}
