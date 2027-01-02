using System.Collections.Immutable;
using System.Text.Json;

namespace PRWatch;

/// <summary>The watcher: while <c>enabled</c> is on it polls once at start and then every <c>pollMinutes</c> (read
/// fresh each time, on the container's <see cref="TimeProvider"/>), and at once when <c>enabled</c> is turned on.
/// Each poll (<see cref="PollOnceAsync"/>) polls every root of the settings, stores the valid open PRs and the
/// skipped projects of each root's allowed projects (<see cref="AllowedProjects"/>: <c>factory</c> is an ordinary
/// choice there) in the status and hands at most one PR that needs a review to the <see cref="IReviewRunner"/>.
/// Each factory root is only read here:
/// <c>job.py pr poll</c>, the <c>factory/jobs/*/state.json</c> files, <c>factory/projects.json</c> (only each
/// project's <c>merge</c>) and, for a run without a finished round,
/// <c>factory/prs/*/state.json</c> (<see cref="RunJudge"/>).</summary>
internal sealed class Watcher : BackgroundService
{
    public const long MaxStateBytes = 64 * 1024;

    /// <summary>The job stages in which a project's checkout is busy.</summary>
    public static readonly string[] ActiveStages = ["spec", "build", "review", "approve"];

    private static readonly HashSet<string> EmptyKeys = new(StringComparer.Ordinal);

    private readonly SettingsStore settings;

    private readonly StatusStore status;

    private readonly PollRunner poll;

    private readonly IRepositoryCheck check;

    private readonly IReviewTag tag;

    private readonly IReviewRunner runner;

    private readonly UsageLedger ledger;

    private readonly TimeProvider time;

    /// <summary>Lists the job folders of <c>factory/jobs</c> for <see cref="ActiveProjects"/>:
    /// <see cref="DirectoryInfo.EnumerateDirectories()"/> unless a test passes another one to the internal
    /// constructor.</summary>
    private readonly Func<DirectoryInfo, IEnumerable<DirectoryInfo>> listJobs;

    private readonly HostSystem system;

    private readonly SemaphoreSlim wake = new(0, 1);

    /// <summary>Held while a request file is written and its tap recorded, and while an expired one is checked and
    /// removed, so a removal never takes a new tap's file.</summary>
    internal object RequestGate { get; } = new();

    /// <summary>Test-only: called between the check of an expired request file and its removal. Null in
    /// production.</summary>
    internal Action? BeforeRemove { get; set; }

    private readonly object notedGate = new();

    /// <summary>The recent requests, at most one per PR (<see cref="PrRules.RunKey"/>, latest wins), each with
    /// its sequence number. Only in memory; every poll drops what it does not keep.</summary>
    private readonly Dictionary<string, NotedRequest> noted = new(StringComparer.Ordinal);

    private long notedSequence;

    /// <summary>The polls and the waiting taps received, counted in the order in which they began.</summary>
    private long orderSequence;

    /// <summary>By root kind the last good poll: the root it polled and when it began, by
    /// <see cref="orderSequence"/>. Only in memory, so after a restart a waiting tap needs a new poll.</summary>
    private readonly Dictionary<string, GoodPoll> goodPolls = new(StringComparer.Ordinal);

    private int pollNow;

    public Watcher(SettingsStore settings, StatusStore status, PollRunner poll, IRepositoryCheck check,
        IReviewTag tag, IReviewRunner runner, UsageLedger ledger, TimeProvider time, HostSystem? system = null)
        : this(settings, status, poll, check, tag, runner, ledger, time, null, system)
    {
    }

    /// <summary>Test-only: as the public constructor, with <paramref name="listJobs"/> listing the job folders
    /// (<see cref="ActiveProjects"/>); null lists them with <see cref="DirectoryInfo.EnumerateDirectories()"/>,
    /// as the public constructor does.</summary>
    internal Watcher(SettingsStore settings, StatusStore status, PollRunner poll, IRepositoryCheck check,
        IReviewTag tag, IReviewRunner runner, UsageLedger ledger, TimeProvider time,
        Func<DirectoryInfo, IEnumerable<DirectoryInfo>>? listJobs, HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(poll);
        ArgumentNullException.ThrowIfNull(check);
        ArgumentNullException.ThrowIfNull(tag);
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(time);
        this.settings = settings;
        this.status = status;
        this.poll = poll;
        this.check = check;
        this.tag = tag;
        this.runner = runner;
        this.ledger = ledger;
        this.time = time;
        this.system = system ?? HostSystem.Current;
        this.listJobs = listJobs ?? (jobs => jobs.EnumerateDirectories());
        settings.Changed += OnSettingsChanged;
    }

    /// <summary>Polls every root of the settings that has a path, in <see cref="RootKinds"/> order, each once with
    /// its own cwd (<see cref="PollRootAsync"/>), then checks and hands on at most one PR of the roots polled well
    /// (<see cref="StartNextAsync"/>). With no root at all the poll fails (<c>poll_failed</c>). PRs, skips, runs,
    /// taps and errors of a kind without a path are dropped. On Windows a Game Factory root counts as none, and nothing
    /// is checked, claimed or started (<see cref="HostSystem"/>).</summary>
    public async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        Settings current = settings.Current;
        List<string> kinds = [.. RootKinds.Names.Where(
            kind => system.Watches(kind) && current.Root(kind).Path is not null)];
        status.Update(previous => DropUnconfigured(previous, kinds));
        if (kinds.Count == 0)
        {
            RecordFailure(StatusError.PollFailed);
            return;
        }

        ImmutableSortedDictionary<string, RunStatus> before = status.Current.Runs;
        Dictionary<string, string> polled = new(StringComparer.Ordinal);
        foreach (string kind in kinds)
        {
            string root = current.Root(kind).Path!;
            if (await PollRootAsync(kind, root, current, before, cancellationToken))
            {
                polled[kind] = root;
            }
        }

        if (polled.Count > 0 && system.HasReviews)
        {
            await StartNextAsync(polled, cancellationToken);
        }
    }

    /// <summary>Polls one root: runs <c>job.py pr poll</c> there, judges the review runs of that root that had
    /// ended before (<see cref="RunJudge"/>), and stores that root's PRs and skipped projects (the other roots'
    /// stay), the token brake (<see cref="TokenBrake.Evaluate"/> on the plan usage and the usage ledger) and
    /// <c>login.expiresSoon</c>, sets the root's time in <c>rootPolls</c> and <c>lastPoll</c>, and clears the root's
    /// entry in <c>rootErrors</c>. Then it removes that root's expired request files
    /// (<see cref="RemoveExpiredRequests"/>). A failed poll (an invalid root, a non-zero exit, a timeout, invalid
    /// output) records its fixed code in <c>rootErrors</c> and <c>lastError</c>, keeps that root's <c>prs</c> and
    /// <c>rootPolls</c> time, and returns false: nothing of that root starts in this tick, and the noted requests (<see
    /// cref="NoteRequest"/>) stay until a successful poll drops them.</summary>
    private async Task<bool> PollRootAsync(string kind, string root, Settings current,
        ImmutableSortedDictionary<string, RunStatus> before, CancellationToken cancellationToken)
    {
        if (!SettingsRules.IsFactoryRoot(root))
        {
            RecordRootFailure(kind, StatusError.PollFailed);
            return false;
        }

        long pollStart = NotedSequence();
        long began = NextInOrder();
        using PollOutcome outcome = await poll.RunAsync(root, cancellationToken);
        if (outcome.Output is null)
        {
            RecordRootFailure(kind, outcome.Error ?? StatusError.PollFailed);
            return false;
        }

        DateTimeOffset now = time.GetUtcNow();
        FactoryInfo info = FactoryInfoReader.Read(root);
        HashSet<string> known = new(info.Projects, StringComparer.Ordinal);
        HashSet<string> allowed = AllowedProjects(info.Projects, current.Root(kind).Projects);
        JsonElement top = outcome.Output.RootElement;
        SortedSet<string> active = ActiveProjects(root, allowed);
        HashSet<string> prMerge = PrMergeProjects(root);
        List<string> blocking = [.. active.Where(name => !prMerge.Contains(name))];
        HashSet<string> activeKeys = new(blocking.Select(name => ActiveKey(kind, name)), StringComparer.Ordinal);
        HashSet<string> activePrKeys = new(
            active.Where(prMerge.Contains).Select(name => ActiveKey(kind, name)), StringComparer.Ordinal);
        List<SkipStatus> skipped = ReadSkipped(top.GetProperty("skipped"), allowed, kind);
        HashSet<string> polledSkips = new(skipped.Select(skip => skip.Project), StringComparer.Ordinal);
        skipped.AddRange(blocking.Select(name => new SkipStatus
        {
            Root = kind,
            Project = name,
            Reason = SkipStatus.JobActive,
        }));
        IReadOnlyList<LedgerEntry> entries = ledger.Entries;
        IReadOnlyDictionary<string, bool> verdicts = RunVerdicts.Judge(
            root,
            ReadPrs(top.GetProperty("prs"), allowed, [], now, kind).Where(pr => !polledSkips.Contains(pr.Project)),
            before);
        status.Update(previous =>
        {
            List<PrStatus> prs = ApplyNoted(
                ReadPrs(top.GetProperty("prs"), allowed, previous.Prs, now, kind), pollStart, kind);
            // A tap of a PR that a fully read project of this root no longer lists (closed, merged) is dropped, so
            // the taps stay within PrRules.MaxPrs per root; a project job.py skipped keeps its taps.
            HashSet<string> listed = new(prs.Select(Key), StringComparer.Ordinal);
            HashSet<string> read = new(allowed.Where(name => !polledSkips.Contains(name)), StringComparer.Ordinal);
            ImmutableSortedDictionary<string, StatusError> rootErrors = previous.RootErrors.Remove(kind);
            Status next = previous with
            {
                LastPoll = now,
                RootPolls = previous.RootPolls.SetItem(kind, now),
                Login = previous.Login with
                {
                    ExpiresSoon = LoginStatus.IsExpiringSoon(previous.Login.CredentialExpiresAt, now),
                },
                Prs = Ordered(previous.Prs.Where(pr => pr.Root != kind).Concat(prs)),
                Skipped = [.. previous.Skipped.Where(skip => skip.Root != kind).Concat(skipped)
                    .OrderBy(skip => RootKinds.Order(skip.Root))],
                Brake = TokenBrake.Evaluate(previous.PlanUsage, entries, current, now),
                Runs = RunVerdicts.Apply(
                    previous.Runs.RemoveRange(
                        previous.Runs.Keys.Where(key => PrRules.RunKeyRoot(key) == kind
                            && !known.Contains(PrRules.RunKeyProject(key))).ToList()),
                    before,
                    verdicts),
                Taps = MarkTaken(previous.Taps.RemoveRange(
                    previous.Taps.Keys.Where(key => PrRules.RunKeyRoot(key) == kind
                        && (!known.Contains(PrRules.RunKeyProject(key))
                            || (read.Contains(PrRules.RunKeyProject(key)) && !listed.Contains(key)))).ToList()),
                    prs, now),
                RootErrors = rootErrors,
                // The poll error goes once no root's poll is failing any more.
                LastError = previous.LastError is { } error
                    && StatusError.PollCodes.Contains(error.Code, StringComparer.Ordinal)
                    && rootErrors.IsEmpty
                        ? null
                        : previous.LastError,
            };
            next = next with
            {
                Prs = [.. next.Prs.Select(pr => pr.Root != kind ? pr : pr with
                {
                    RequestUnused = PrRules.IsRequestUsed(next, pr),
                }).Select(pr => pr.Root != kind
                    || IsDue(next, pr, current, activeKeys, activePrKeys, now, out _, out _)
                        ? pr
                        : pr with { Waiting = null, WaitingOn = null })],
                Pick = null,
            };
            return next;
        });
        lock (notedGate)
        {
            goodPolls[kind] = new GoodPoll(root, began);
        }

        RemoveExpiredRequests(kind, root);
        return true;
    }

    /// <summary>Marks the signed taps whose request the factory has taken: this good poll, which ended at
    /// <paramref name="now"/> within the tap's time, lists the PR at the tapped head without a request.
    /// <paramref name="prs"/> come from <see cref="ApplyNoted"/>, so a poll that started before the tap still shows its
    /// request.</summary>
    private static ImmutableSortedDictionary<string, TapStatus> MarkTaken(
        ImmutableSortedDictionary<string, TapStatus> taps, IEnumerable<PrStatus> prs, DateTimeOffset now)
    {
        foreach (PrStatus pr in prs)
        {
            if (pr.Request is null
                && taps.TryGetValue(Key(pr), out TapStatus? tap)
                && tap.HeadSha == pr.HeadSha
                && tap.ExpiresAt is { } expiresAt
                && now <= expiresAt)
            {
                taps = taps.SetItem(Key(pr), tap with { Taken = true });
            }
        }

        return taps;
    }

    /// <summary>Removes the request file of each listed <c>game</c> PR whose last tap was signed and has expired, when
    /// no run of the PR is going (<see cref="RequestWriter.RemoveExpired"/> checks the file itself): the next
    /// automatic run would stop at it without a review. A file that stays stops nothing.</summary>
    private void RemoveExpiredRequests(string kind, string root)
    {
        if (kind != RootKinds.Game)
        {
            return;
        }

        foreach (PrStatus pr in status.Current.Prs.Where(pr => pr.Root == kind))
        {
            lock (RequestGate)
            {
                Status current = status.Current;
                DateTimeOffset now = time.GetUtcNow();
                if (current.Taps.TryGetValue(Key(pr), out TapStatus? tap)
                    && now > tap.ExpiresAt
                    && !(current.Runs.TryGetValue(Key(pr), out RunStatus? run) && run.EndedAt is null))
                {
                    RequestWriter.RemoveExpired(root, pr.Project, pr.Number, now, BeforeRemove);
                }
            }
        }
    }

    /// <summary>The status without the PRs, skips, runs, taps, root polls and root errors of a kind outside
    /// <paramref name="kinds"/> (a root the settings no longer have).</summary>
    private static Status DropUnconfigured(Status previous, IReadOnlyList<string> kinds)
    {
        HashSet<string> keep = new(kinds, StringComparer.Ordinal);
        if (previous.Prs.All(pr => keep.Contains(pr.Root))
            && previous.Skipped.All(skip => keep.Contains(skip.Root))
            && previous.Runs.Keys.All(key => keep.Contains(PrRules.RunKeyRoot(key)))
            && previous.Taps.Keys.All(key => keep.Contains(PrRules.RunKeyRoot(key)))
            && previous.RootErrors.Keys.All(keep.Contains)
            && previous.RootPolls.Keys.All(keep.Contains))
        {
            return previous;
        }

        return previous with
        {
            Prs = [.. previous.Prs.Where(pr => keep.Contains(pr.Root))],
            Skipped = [.. previous.Skipped.Where(skip => keep.Contains(skip.Root))],
            Runs = previous.Runs.RemoveRange(
                previous.Runs.Keys.Where(key => !keep.Contains(PrRules.RunKeyRoot(key))).ToList()),
            Taps = previous.Taps.RemoveRange(
                previous.Taps.Keys.Where(key => !keep.Contains(PrRules.RunKeyRoot(key))).ToList()),
            RootErrors = previous.RootErrors.RemoveRange(
                previous.RootErrors.Keys.Where(kind => !keep.Contains(kind)).ToList()),
            RootPolls = previous.RootPolls.RemoveRange(
                previous.RootPolls.Keys.Where(kind => !keep.Contains(kind)).ToList()),
        };
    }

    /// <summary>The PRs in the stored order: by root kind (<see cref="RootKinds"/> order), then project (ordinal)
    /// and number.</summary>
    private static List<PrStatus> Ordered(IEnumerable<PrStatus> prs)
    {
        return [.. prs
            .OrderBy(pr => RootKinds.Order(pr.Root))
            .ThenBy(pr => pr.Project, StringComparer.Ordinal)
            .ThenBy(pr => pr.Number)];
    }

    /// <summary>The key of a PR in <c>runs</c>, <c>taps</c> and the noted requests:
    /// <see cref="PrRules.RunKey"/>.</summary>
    private static string Key(PrStatus pr)
    {
        return PrRules.RunKey(pr.Root, pr.Project, pr.Number);
    }

    /// <summary>The key of a project with an active job, as <see cref="Choose"/> takes it:
    /// <c>&lt;kind&gt;/&lt;project&gt;</c>.</summary>
    public static string ActiveKey(string kind, string project)
    {
        return kind + "/" + project;
    }

    /// <summary>Checks the next due PR (<see cref="IRepositoryCheck"/> in its own root, outside the status lock), tags it on
    /// GitHub (<see cref="IReviewTag"/>; a cancel needs no tag) and hands it to the runner, which writes the run's start; the
    /// pick is stored only for a run that started. A failed check is the PR's <c>waiting</c>, and the next PR of a project
    /// whose check did not fail in this poll follows. A claim that was not given is the PR's <c>waiting</c> too, and the next
    /// due PR follows, of the same project as well. After a passed check, and again after the claim, the PR is judged
    /// again on the settings, the jobs and the status of that moment, and nothing starts when it is no longer the one to
    /// start (the next poll decides then). Only the roots in <paramref name="polled"/> (kind to path, the ones polled well
    /// in this tick) take part.</summary>
    private async Task StartNextAsync(IReadOnlyDictionary<string, string> polled,
        CancellationToken cancellationToken)
    {
        HashSet<string> failed = new(StringComparer.Ordinal);
        HashSet<string> untagged = new(StringComparer.Ordinal);
        while (FreshChoice(polled, failed, untagged)(status.Current) is { } candidate)
        {
            string candidateRoot = polled[candidate.Root];
            string? waiting = await check.CheckAsync(
                candidateRoot, candidate.Project, candidate.Number, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            ReviewPick? pick = Judge(candidate, waiting, null, FreshChoice(polled, failed, untagged));
            if (waiting is not null)
            {
                failed.Add(ActiveKey(candidate.Root, candidate.Project));
                continue;
            }

            // The fresh pick, not the candidate: a tap during the check counts for the same head.
            if (pick is null || !IsSameHead(pick, candidate))
            {
                return;
            }

            DateTimeOffset at = time.GetUtcNow();
            if (pick.Request == RequestWriter.Cancel)
            {
                if (runner.TryStart(pick, null))
                {
                    StorePick(pick, at);
                }

                return;
            }

            // A refusal that lasts (no claude, no model, the updater's lock) must not set and remove the label at
            // every poll.
            if (!runner.CanStart(pick))
            {
                return;
            }

            TagAnswer answer = await tag.ClaimAsync(pick, candidateRoot, cancellationToken);
            if (answer.Claim is not { } claim)
            {
                Judge(pick, answer.Waiting ?? PrWaiting.TagFailed, answer.Machine, _ => null);
                untagged.Add(PrRules.RunKey(pick.Root, pick.Project, pick.Number));
                continue;
            }

            bool started = false;
            ReviewPick? judged = null;
            try
            {
                judged = cancellationToken.IsCancellationRequested
                    ? null
                    : FreshChoice(polled, failed, untagged)(status.Current);
                at = time.GetUtcNow();
                started = judged is not null
                    && IsSameHead(judged, pick)
                    && judged.Url == pick.Url
                    && judged.Request == pick.Request
                    && runner.TryStart(judged, claim);
            }
            finally
            {
                if (!started)
                {
                    await claim.TakeOffAsync();
                }
            }

            if (started)
            {
                StorePick(pick, at);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Another tap for the same head came during the claim: it needs a claim of its own.
            if (judged is null || !IsSameHead(judged, pick) || judged.Request == pick.Request)
            {
                return;
            }
        }
    }

    /// <summary>Stores why the PR of <paramref name="candidate"/> waits (<c>null</c>: no reason) with the other machine's
    /// name, and gives what <paramref name="choose"/> picks from that status; nothing while the PR waits.</summary>
    private ReviewPick? Judge(ReviewPick candidate, string? waiting, string? machine, Func<Status, ReviewPick?> choose)
    {
        ReviewPick? pick = null;
        status.Update(previous =>
        {
            Status next = previous with
            {
                Prs = [.. previous.Prs.Select(pr => IsFor(candidate, pr)
                    ? pr with { Waiting = waiting, WaitingOn = machine }
                    : pr)],
            };
            pick = waiting is null ? choose(next) : null;
            return next;
        });
        return pick;
    }

    private void StorePick(ReviewPick pick, DateTimeOffset at)
    {
        status.Update(previous => previous with
        {
            Pick = new PickStatus
            {
                Root = pick.Root,
                Project = pick.Project,
                Number = pick.Number,
                HeadSha = pick.HeadSha,
                At = at,
            },
        });
    }

    private static bool IsSameHead(ReviewPick pick, ReviewPick other)
    {
        return pick.Root == other.Root
            && pick.Project == other.Project
            && pick.Number == other.Number
            && pick.HeadSha == other.HeadSha;
    }

    /// <summary><see cref="Choose"/> on the settings, projects, active jobs (split by each root's
    /// <c>factory/projects.json</c>, <see cref="PrMergeProjects"/>), usage ledger, runner and clock of this
    /// moment (all read here, so the function reads no file): it picks nothing while <c>enabled</c> is off or the
    /// runner is busy, and no PR of a root outside <paramref name="polled"/>, of a root whose path changed since,
    /// of a kind whose argv is not pinned (<see cref="RootKinds.IsReady"/>), of a project in
    /// <paramref name="failed"/> (<c>&lt;kind&gt;/&lt;project&gt;</c>) or outside the root's allowed projects, and none in
    /// <paramref name="untagged"/> (<see cref="PrRules.RunKey"/>).</summary>
    private Func<Status, ReviewPick?> FreshChoice(IReadOnlyDictionary<string, string> polled, HashSet<string> failed,
        HashSet<string> untagged)
    {
        Settings current = settings.Current;
        if (!current.Enabled || runner.IsBusy)
        {
            return _ => null;
        }

        HashSet<string> allowed = new(StringComparer.Ordinal);
        HashSet<string> active = new(StringComparer.Ordinal);
        HashSet<string> activePr = new(StringComparer.Ordinal);
        foreach ((string kind, string root) in polled)
        {
            RootSettings rootSettings = current.Root(kind);
            if (!RootKinds.IsReady(kind) || rootSettings.Path != root || !SettingsRules.IsFactoryRoot(root))
            {
                continue;
            }

            HashSet<string> projects = AllowedProjects(FactoryInfoReader.Read(root).Projects, rootSettings.Projects);
            allowed.UnionWith(projects.Select(name => ActiveKey(kind, name)));
            HashSet<string> prMerge = PrMergeProjects(root);
            foreach (string name in ActiveProjects(root, projects))
            {
                (prMerge.Contains(name) ? activePr : active).Add(ActiveKey(kind, name));
            }
        }

        IReadOnlyList<LedgerEntry> entries = ledger.Entries;
        DateTimeOffset now = time.GetUtcNow();
        return judged => Choose(
            judged with
            {
                Prs = [.. judged.Prs.Where(pr => allowed.Contains(ActiveKey(pr.Root, pr.Project))
                    && !failed.Contains(ActiveKey(pr.Root, pr.Project))
                    && !untagged.Contains(Key(pr)))],
                Brake = TokenBrake.Evaluate(judged.PlanUsage, entries, current, now),
            },
            current, active, now, activePr);
    }

    private static bool IsFor(ReviewPick pick, PrStatus pr)
    {
        return pr.Root == pick.Root
            && pr.Project == pick.Project
            && pr.Number == pick.Number
            && pr.HeadSha == pick.HeadSha;
    }

    /// <summary>The projects a poll keeps PRs, picks, skips and active jobs of: every discovered project (the
    /// factory's own <c>factory</c> included) when <paramref name="selected"/> is <c>null</c>, else only the
    /// discovered projects named in it. <c>factory</c> has no special case: left out of the list, its PRs are
    /// neither stored nor picked.</summary>
    public static HashSet<string> AllowedProjects(IEnumerable<string> discovered, IReadOnlyList<string>? selected)
    {
        ArgumentNullException.ThrowIfNull(discovered);
        return new HashSet<string>(
            discovered.Where(name => selected is null || selected.Contains(name, StringComparer.Ordinal)),
            StringComparer.Ordinal);
    }

    /// <summary>The first PR that needs a run now, in root order (<see cref="RootKinds"/>: <c>claude</c> before
    /// <c>game</c>) and then <c>prs</c> order, or <c>null</c> (also while the brake holds or the login is needed; both
    /// are shared by every root). <paramref name="activeProjects"/> holds the <see cref="ActiveKey"/>s of projects
    /// with an active job that merge locally (no PR of them starts); <paramref name="activePrProjects"/> those of
    /// projects with an active job whose merge setting is <c>pr</c> (their PRs start as usual, but a release,
    /// <see cref="PrStatus.Release"/>, never does, request or not). A PR of a kind
    /// whose argv is not pinned is never picked (both kinds of the table are pinned, so PRs of both roots are). A PR
    /// with a <c>review</c>, <c>merge</c> or <c>cancel</c> request is picked past the round, trust and same-head rules,
    /// but never during the quiet time or while a job of its project is active. A request a run already used
    /// (<see cref="PrRules.IsRequestUsed"/>) or that expired (<see cref="PrRules.ExpiredTap"/>) skips no rule: the PR
    /// is judged, and handed on, as if it had no request. A failed run is started once more (<see
    /// cref="RunJudge.IsRetry"/>) with the request of the failed one.</summary>
    public static ReviewPick? Choose(Status status, Settings settings, IReadOnlySet<string> activeProjects,
        DateTimeOffset now, IReadOnlySet<string>? activePrProjects = null)
    {
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(activeProjects);
        if (status.Brake.Holding || status.Login.State == LoginStatus.NeedsLogin)
        {
            return null;
        }

        foreach (PrStatus pr in status.Prs.OrderBy(pr => RootKinds.Order(pr.Root)))
        {
            if (IsDue(status, pr, settings, activeProjects, activePrProjects ?? EmptyKeys, now, out bool requested,
                out RunStatus? failed))
            {
                string? request = requested ? pr.Request : failed?.Request;
                return new ReviewPick(pr.Root, pr.Project, pr.Number, pr.HeadSha, pr.Trusted, request,
                    failed is not null, pr.Job, pr.Release, pr.Ci, pr.Url);
            }
        }

        return null;
    }

    /// <summary>The rules of <see cref="Choose"/> for one PR, without the brake and the login:
    /// <paramref name="requested"/> tells whether its request counts, <paramref name="failed"/> is the run
    /// a retry repeats. A project in <paramref name="activeProjects"/> (an active job, merged locally) starts
    /// nothing; a release PR of a project in <paramref name="activePrProjects"/> (an active job, merge setting
    /// <c>pr</c>) starts nothing either, as the factory reviews a release only with no job active.</summary>
    private static bool IsDue(Status status, PrStatus pr, Settings settings, IReadOnlySet<string> activeProjects,
        IReadOnlySet<string> activePrProjects, DateTimeOffset now, out bool requested, out RunStatus? failed)
    {
        failed = null;
        requested = false;
        // A kind whose argv is not pinned (none of the table today) starts nothing: no check, no run, no ledger
        // entry.
        if (!RootKinds.IsReady(pr.Root))
        {
            return false;
        }

        // A request is the user's tap for this head: it is handed to the run even when the round is current,
        // the author is untrusted, auto-review is off or a run already ran for this head.
        // Each tap starts at most one run: once a run used the request, or the author pushed past the tapped
        // head, a request file left behind (a failed `job.py pr request`, a run that never reached it) counts
        // for nothing until the user taps again.
        requested = pr.Request is not null
            && PrRules.Requests.Contains(pr.Request, StringComparer.Ordinal)
            && !PrRules.IsRequestUsed(status, pr)
            && PrRules.ExpiredTap(status, pr, now) is null;
        if (now - pr.HeadSeenAt < TimeSpan.FromMinutes(settings.QuietMinutes)
            || activeProjects.Contains(ActiveKey(pr.Root, pr.Project))
            || (pr.Release && activePrProjects.Contains(ActiveKey(pr.Root, pr.Project))))
        {
            return false;
        }

        // `pr fetch` refuses this base, so a run would only cost tokens; a cancel fetches nothing.
        if (pr.BaseRefused)
        {
            return requested && pr.Request == RequestWriter.Cancel;
        }

        if (requested)
        {
            return true;
        }

        if (status.Runs.TryGetValue(Key(pr), out RunStatus? run)
            && run.HeadSha == pr.HeadSha)
        {
            failed = RunJudge.IsRetry(pr, run, settings) ? run : null;
            return failed is not null;
        }

        // A current round without a run of this head may be a person's review that is still going.
        return pr.Round is not { Current: true } && pr.Trusted && settings.Root(pr.Root).AutoReviewTrusted;
    }

    /// <summary>Notes a request just written by <c>POST /api/prs/&lt;action&gt;</c>, so that a poll that started
    /// before it (and so may print no <c>request</c>) still shows it for the same head. One entry per PR, the
    /// latest wins; a request of one root never names a PR of another.</summary>
    public void NoteRequest(PrRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (notedGate)
        {
            notedSequence++;
            noted[PrRules.RunKey(request.Root, request.Project, request.Number)] =
                new NotedRequest(request.Action, request.HeadSha, notedSequence);
        }
    }

    /// <summary>A number above that of every poll that has begun: the moment when a waiting tap was
    /// received.</summary>
    public long NextInOrder()
    {
        lock (notedGate)
        {
            orderSequence++;
            return orderSequence;
        }
    }

    /// <summary>True when the last good poll of <paramref name="kind"/>, at the folder <paramref name="root"/>, began
    /// after <paramref name="moment"/> (<see cref="NextInOrder"/>), so that its result, the status, is newer.</summary>
    public bool HasPolledSince(string kind, string root, long moment)
    {
        lock (notedGate)
        {
            return goodPolls.TryGetValue(kind, out GoodPoll? last) && last.Root == root && last.Began > moment;
        }
    }

    /// <summary>Wakes the loop for one poll at once (as turning <c>enabled</c> on does); the loop polls only while
    /// <c>enabled</c> is on.</summary>
    public void PollSoon()
    {
        Interlocked.Exchange(ref pollNow, 1);
        Wake();
    }

    public override void Dispose()
    {
        settings.Changed -= OnSettingsChanged;
        wake.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        DateTimeOffset? lastStart = null;
        while (!stoppingToken.IsCancellationRequested)
        {
            Settings current = settings.Current;
            bool forced = Interlocked.Exchange(ref pollNow, 0) == 1;
            TimeSpan interval = TimeSpan.FromMinutes(current.PollMinutes);
            if (!current.Enabled)
            {
                lastStart = null;
            }
            else if (forced || lastStart is null || time.GetUtcNow() - lastStart.Value >= interval)
            {
                lastStart = time.GetUtcNow();
                try
                {
                    await PollOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    // Never the exception's text: a fixed code only, and the loop goes on.
                    RecordFailure(StatusError.PollFailed);
                }

                continue;
            }

            DateTimeOffset? deadline = current.Enabled && lastStart is not null ? lastStart.Value + interval : null;
            if (deadline is { } due && due <= time.GetUtcNow())
            {
                continue;
            }

            await WaitAsync(deadline, stoppingToken);
        }
    }

    private long NotedSequence()
    {
        lock (notedGate)
        {
            return notedSequence;
        }
    }

    /// <summary>Sets the noted action on each PR of the poll (of root <paramref name="kind"/>) whose request is
    /// newer than the poll's start and names the same head; drops every noted request of that root that is not
    /// newer than the start, or whose PR is gone or has another head. A poll that started after a request was noted
    /// decides the value itself.</summary>
    private List<PrStatus> ApplyNoted(List<PrStatus> prs, long pollStart, string kind)
    {
        lock (notedGate)
        {
            if (noted.Count == 0)
            {
                return prs;
            }

            Dictionary<string, PrStatus> listed = new(StringComparer.Ordinal);
            foreach (PrStatus pr in prs)
            {
                listed.TryAdd(Key(pr), pr);
            }

            foreach ((string key, NotedRequest entry) in noted.ToList())
            {
                if (PrRules.RunKeyRoot(key) != kind)
                {
                    continue;
                }

                if (entry.Sequence <= pollStart
                    || !listed.TryGetValue(key, out PrStatus? pr)
                    || pr.HeadSha != entry.HeadSha)
                {
                    noted.Remove(key);
                }
            }

            return [.. prs.Select(pr =>
                noted.TryGetValue(Key(pr), out NotedRequest? entry)
                    && entry.HeadSha == pr.HeadSha
                    ? pr with { Request = entry.Action }
                    : pr)];
        }
    }

    private void RecordFailure(string code)
    {
        status.Update(previous => previous with { Pick = null, LastError = new StatusError(code, time.GetUtcNow()) });
    }

    /// <summary>Records a failed poll of root <paramref name="kind"/>: its fixed code in <c>rootErrors</c> and as
    /// the last error.</summary>
    private void RecordRootFailure(string kind, string code)
    {
        status.Update(previous =>
        {
            StatusError error = new(code, time.GetUtcNow());
            return previous with
            {
                Pick = null,
                LastError = error,
                RootErrors = previous.RootErrors.SetItem(kind, error),
            };
        });
    }

    private void OnSettingsChanged(object? sender, SettingsChangedEventArgs change)
    {
        if (!change.Previous.Enabled && change.Current.Enabled)
        {
            Interlocked.Exchange(ref pollNow, 1);
        }

        Wake();
    }

    private void Wake()
    {
        try
        {
            if (wake.CurrentCount == 0)
            {
                wake.Release();
            }
        }
        catch (Exception exception) when (exception is SemaphoreFullException or ObjectDisposedException)
        {
            // Already woken, or the watcher is gone.
        }
    }

    /// <summary>Waits until <paramref name="deadline"/> on the clock (forever when <c>null</c>) or a settings
    /// change, whichever comes first. The clock is read again once the timer is armed, so a clock that moved past
    /// the deadline in between never leaves the loop waiting on a timer set too late.</summary>
    private async Task WaitAsync(DateTimeOffset? deadline, CancellationToken stoppingToken)
    {
        using CancellationTokenSource done = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        Task signal = wake.WaitAsync(done.Token);
        Task delay = deadline is { } due
            ? Task.Delay(Positive(due - time.GetUtcNow()), time, done.Token)
            : Task.Delay(Timeout.Infinite, done.Token);
        if (deadline is null || deadline.Value > time.GetUtcNow())
        {
            await Task.WhenAny(signal, delay);
        }

        await done.CancelAsync();
        try
        {
            await Task.WhenAll(signal, delay);
        }
        catch (OperationCanceledException)
        {
            // The other one, cancelled.
        }
    }

    private static TimeSpan Positive(TimeSpan span)
    {
        return span > TimeSpan.Zero ? span : TimeSpan.Zero;
    }

    /// <summary>Test-only: called by <see cref="ActiveProjects"/> with the root and the job id after the job
    /// folders are listed and before that job's <c>state.json</c> is read, so a test can swap a folder in that
    /// window. Null by default, and no production code sets it.</summary>
    internal static Action<string, string>? BeforeJobRead { get; set; }

    /// <summary>The allowed projects that have a factory job in an active stage: each
    /// <c>factory/jobs/&lt;id&gt;/state.json</c> read through
    /// <see cref="FolderHandleWriter.ReadNoFollow(string, string[], string, int)"/> (64 KiB cap): job folders are
    /// listed by name (through the lister of the constructor, <see cref="DirectoryInfo.EnumerateDirectories()"/>
    /// unless a test passes another one), then <c>factory</c>, <c>jobs</c> and <c>&lt;id&gt;</c> are opened
    /// no-follow, each relative to its parent's descriptor, and the file is checked with <c>fstat</c> on its
    /// opened descriptor, so a folder swapped for a link between the listing and the read is never followed. The gate
    /// fails closed (story 095):
    /// a job whose state cannot be trusted makes every allowed project of the root active, since its
    /// <c>project</c> field is unknown. That is a linked <c>factory</c> or <c>factory/jobs</c> folder, a listing
    /// that fails, a linked job folder, a file over 64 KiB, and a null read while something is at the path: each
    /// component below the root is checked with <c>lstat</c> (no follow, no read), so a link anywhere on it, a
    /// dangling link, a FIFO or a folder named <c>state.json</c> count. A missing <c>factory/jobs</c> folder, a job
    /// folder with no <c>state.json</c> (or gone since the listing) and a readable but invalid file are ignored.
    /// Nothing of an unreadable file is read or stored. The callers split them by
    /// <see cref="PrMergeProjects"/>: a project that merges locally shares its checkout with the job and is
    /// skipped (<c>job_active</c>); a <c>pr</c> project is not, but its release PRs wait.</summary>
    private SortedSet<string> ActiveProjects(string root, IReadOnlySet<string> allowed)
    {
        SortedSet<string> active = new(StringComparer.Ordinal);
        SortedSet<string> all = new(allowed, StringComparer.Ordinal);
        DirectoryInfo jobs = new(Path.Combine(root, "factory", "jobs"));
        IEnumerable<DirectoryInfo> folders;
        try
        {
            if (LinkAt(Path.Combine(root, "factory")) == true || LinkAt(jobs.FullName) == true)
            {
                return all;
            }

            if (LinkAt(jobs.FullName) is null)
            {
                return active;
            }

            folders = [.. listJobs(jobs)];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return all;
        }

        foreach (DirectoryInfo folder in folders)
        {
            if (folder.LinkTarget is not null)
            {
                return all;
            }

            BeforeJobRead?.Invoke(root, folder.Name);
            byte[]? bytes = FolderHandleWriter.ReadNoFollow(root, ["factory", "jobs", folder.Name], "state.json",
                (int)MaxStateBytes);
            if (bytes is null)
            {
                if (Present(root, folder.Name))
                {
                    return all;
                }

                continue;
            }

            if (bytes.Length > MaxStateBytes)
            {
                return all;
            }

            try
            {
                using JsonDocument document = JsonDocument.Parse(bytes);
                JsonElement state = document.RootElement;
                if (state.ValueKind == JsonValueKind.Object
                    && ReadString(state, "project") is { } project
                    && allowed.Contains(project)
                    && ReadString(state, "stage") is { } stage
                    && ActiveStages.Contains(stage, StringComparer.Ordinal))
                {
                    active.Add(project);
                }
            }
            catch (JsonException)
            {
                // A readable but invalid state file is ignored.
            }
        }

        return active;

        // True when something is at <root>/factory/jobs/<id>/state.json that the no-follow read refused: a link on
        // any component, or the file itself in any form. False when a component is missing. A failed check (for
        // example a job folder that cannot be searched) counts as present.
        // Existence check only (lstat per component): the path is never opened by name here, so do not reuse it
        // for reads.
        static bool Present(string root, string id)
        {
            try
            {
                string path = root;
                foreach (string name in new[] { "factory", "jobs", id, "state.json" })
                {
                    path = Path.Combine(path, name);
                    switch (LinkAt(path))
                    {
                        case null:
                            return false;
                        case true:
                            return true;
                        default:
                            break;
                    }
                }

                return true;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return true;
            }
        }

        // No follow on the last component (lstat through File.GetAttributes): true for a link (dangling or not),
        // null when nothing is there, false for anything else. Any other failure, such as a parent folder that
        // cannot be searched, throws, so the callers count it as busy instead of missing.
        static bool? LinkAt(string path)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(path);
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                return null;
            }

            return (attributes & FileAttributes.ReparsePoint) != 0 || new FileInfo(path).LinkTarget is not null;
        }
    }

    /// <summary>The projects whose merge setting is <c>pr</c> in the root's <c>factory/projects.json</c>, read
    /// through <see cref="FolderHandleWriter.ReadNoFollow(string, string[], string, int)"/> (64 KiB cap; the
    /// <c>factory</c> folder and the file are opened no-follow, the file relative to the folder's descriptor, so
    /// neither can be swapped for a link between a check and the open): those whose
    /// row in the top-level object is an object with <c>merge</c> the JSON string <c>"pr"</c>, the name matched
    /// exactly. Anything else (a missing, linked, too large or invalid file, a missing row or key, another value
    /// or type) means local, so the project stays skipped while a job is active. Only <c>merge</c> is read, and
    /// nothing of the file is stored, shown or logged.</summary>
    private static HashSet<string> PrMergeProjects(string root)
    {
        HashSet<string> projects = new(StringComparer.Ordinal);
        byte[]? bytes = FolderHandleWriter.ReadNoFollow(root, ["factory"], "projects.json", (int)MaxStateBytes);
        if (bytes is null || bytes.Length > MaxStateBytes)
        {
            return projects;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return projects;
            }

            // A name given twice counts as local, whatever its rows say.
            HashSet<string> seen = new(StringComparer.Ordinal);
            HashSet<string> twice = new(StringComparer.Ordinal);
            foreach (JsonProperty row in document.RootElement.EnumerateObject())
            {
                if (!seen.Add(row.Name))
                {
                    twice.Add(row.Name);
                }

                if (row.Value.ValueKind == JsonValueKind.Object && IsPrMerge(row.Value))
                {
                    projects.Add(row.Name);
                }
            }

            projects.ExceptWith(twice);
        }
        catch (JsonException)
        {
            // An invalid file means every project merges locally.
        }

        return projects;
    }

    /// <summary>True when the row's only <c>merge</c> key is the JSON string <c>"pr"</c>.</summary>
    private static bool IsPrMerge(JsonElement row)
    {
        int count = 0;
        bool pr = false;
        foreach (JsonProperty property in row.EnumerateObject())
        {
            if (property.NameEquals("merge"))
            {
                count++;
                pr = property.Value.ValueKind == JsonValueKind.String && property.Value.ValueEquals("pr");
            }
        }

        return count == 1 && pr;
    }

    /// <summary>The skipped projects from <c>job.py</c>, each reason turned into a fixed code; the text itself is
    /// never kept.</summary>
    private static List<SkipStatus> ReadSkipped(JsonElement skipped, IReadOnlySet<string> allowed, string kind)
    {
        List<SkipStatus> list = [];
        foreach (JsonElement item in skipped.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || ReadString(item, "project") is not { } project
                || !allowed.Contains(project))
            {
                continue;
            }

            list.Add(new SkipStatus
            {
                Root = kind,
                Project = project,
                Reason = SkipReason(ReadString(item, "reason")),
            });
        }

        return list;
    }

    /// <summary>The fixed code for a <c>job.py</c> skip text.</summary>
    public static string SkipReason(string? text)
    {
        return text switch
        {
            "gh is not installed" => SkipStatus.GhMissing,
            "no origin remote" => SkipStatus.NoRemote,
            not null when text.StartsWith("gh pr list failed", StringComparison.Ordinal) => SkipStatus.GhFailed,
            _ => SkipStatus.Unknown,
        };
    }

    /// <summary>The valid PRs of root <paramref name="kind"/>'s poll, sorted by project (ordinal) and number, at
    /// most <see cref="PrRules.MaxPrs"/>, each with its <c>headSeenAt</c> and <c>waiting</c> kept from
    /// <paramref name="previous"/> (the same root's PR) while the head is the same.</summary>
    private static List<PrStatus> ReadPrs(JsonElement prs, IReadOnlySet<string> allowed,
        IReadOnlyList<PrStatus> previous, DateTimeOffset now, string kind)
    {
        Dictionary<string, PrStatus> seen = new(StringComparer.Ordinal);
        foreach (PrStatus pr in previous)
        {
            seen.TryAdd(Key(pr), pr);
        }

        Dictionary<string, PrStatus> kept = new(StringComparer.Ordinal);
        foreach (JsonElement item in prs.EnumerateArray())
        {
            PrStatus? pr = ReadPr(item, allowed, now, kind);
            if (pr is null)
            {
                continue;
            }

            string key = Key(pr);
            if (seen.TryGetValue(key, out PrStatus? before) && before.HeadSha == pr.HeadSha)
            {
                pr = pr with { HeadSeenAt = before.HeadSeenAt, Waiting = before.Waiting,
                    WaitingOn = before.WaitingOn };
            }

            kept.TryAdd(key, pr);
        }

        return [.. kept.Values
            .OrderBy(pr => pr.Project, StringComparer.Ordinal)
            .ThenBy(pr => pr.Number)
            .Take(PrRules.MaxPrs)];
    }

    /// <summary>One PR of root <paramref name="kind"/> when it keeps every rule, else <c>null</c>. Its base is
    /// judged by that kind's rule (<see cref="PrRules.IsBase"/>) and its <c>ci</c> kept as
    /// <see cref="PrRules.ReadCi"/> reads it.</summary>
    private static PrStatus? ReadPr(JsonElement item, IReadOnlySet<string> allowed, DateTimeOffset now, string kind)
    {
        if (item.ValueKind != JsonValueKind.Object
            || ReadString(item, "project") is not { } project
            || !PrRules.IsProjectName(project)
            || !allowed.Contains(project)
            || !item.TryGetProperty("number", out JsonElement numberValue)
            || numberValue.ValueKind != JsonValueKind.Number
            || !numberValue.TryGetInt32(out int number)
            || !PrRules.IsNumber(number)
            || ReadString(item, "headSha") is not { } headSha
            || !PrRules.IsSha(headSha)
            || ReadBool(item, "trusted") is not { } trusted
            || !ReadRequest(item, out string? request)
            || !ReadRound(item, out RoundStatus? round))
        {
            return null;
        }

        string? url = ReadString(item, "url");
        return new PrStatus
        {
            Root = kind,
            Project = project,
            Number = number,
            Title = PrRules.Cap(ReadString(item, "title") ?? "", PrRules.MaxTitle),
            Author = PrRules.Cap(ReadString(item, "author") ?? "", PrRules.MaxAuthor),
            Url = PrRules.IsPullUrl(url, number) ? url : null,
            HeadSha = headSha,
            HeadSeenAt = now,
            Trusted = trusted,
            Request = request,
            Round = round,
            BaseRefused = !PrRules.IsBase(kind, project, ReadString(item, "base")),
            Stage = ReadString(item, "stage") is { } stage && PrRules.IsStage(stage) ? stage : null,
            Job = PrRules.ReadJob(item),
            Release = PrRules.IsRelease(ReadString(item, "base"), PrRules.ReadRelease(item)),
            Rework = PrRules.ReadRework(item),
            Ci = PrRules.ReadCi(item),
        };
    }

    private static bool ReadRequest(JsonElement item, out string? request)
    {
        request = null;
        if (!item.TryGetProperty("request", out JsonElement value))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        request = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        return request is not null && PrRules.IsRequest(request);
    }

    private static bool ReadRound(JsonElement item, out RoundStatus? round)
    {
        round = null;
        if (!item.TryGetProperty("round", out JsonElement value))
        {
            return false;
        }

        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Object
            || !value.TryGetProperty("k", out JsonElement k)
            || k.ValueKind != JsonValueKind.Number
            || !k.TryGetInt32(out int number)
            || ReadString(value, "headSha") is not { } headSha
            || !PrRules.IsSha(headSha)
            || ReadBool(value, "current") is not { } current
            || ReadBool(value, "clean") is not { } clean)
        {
            return false;
        }

        string? tests = ReadString(value, "tests");
        round = new RoundStatus
        {
            K = number,
            HeadSha = headSha,
            Current = current,
            Clean = clean,
            Tests = tests is not null && PrRules.IsTests(tests) ? tests : null,
            Mergeable = ReadBool(value, "mergeable"),
            Commented = ReadBool(value, "commented") ?? false,
            Reuse = PrRules.ReadReuse(value),
            NitsOnly = PrRules.ReadNitsOnly(value),
            LowNitsOnly = PrRules.ReadLowNitsOnly(value),
            Nits = PrRules.ReadNits(value),
        };
        return true;
    }

    private static string? ReadString(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool? ReadBool(JsonElement item, string name)
    {
        if (!item.TryGetProperty(name, out JsonElement value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }
}

/// <summary>A request noted by <see cref="Watcher.NoteRequest"/>: its action, the head it named and its sequence
/// number.</summary>
internal sealed record NotedRequest(string Action, string HeadSha, long Sequence);

/// <summary>A good poll: the root's folder and its place in the order of <see cref="Watcher.NextInOrder"/>.</summary>
internal sealed record GoodPoll(string Root, long Began);
