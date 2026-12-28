using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>The real review runner: one headless <c>claude -p</c> run at a time, with the review command of the
/// PR's root kind: <c>/factory pr --headless --project &lt;P&gt; &lt;n&gt;</c> with <see cref="ClaudeArgs.Argv"/> for
/// <c>claude</c>, <c>/game pr --headless --project &lt;P&gt; &lt;n&gt;</c> with <see cref="GameArgs.Argv"/> for
/// <c>game</c> (<see cref="BuildArgv"/>; a kind whose argv is not pinned, <see cref="RootKinds.IsReady"/>, or that
/// has no argv builder starts nothing), as its
/// <see cref="ProcessStartInfo.ArgumentList"/> (no shell), cwd that root, stdin closed and only <c>HOME</c>,
/// <c>USER</c>, <c>TMPDIR</c>, <c>FACTORY_PRS_DIR</c> (of that root), <c>FACTORY_PR_HEADLESS=1</c>,
/// <c>FACTORY_PR_AUTOMERGE=1</c> (only while that root's <c>autoMergeTrusted</c> setting is on at the start, the PR
/// is no release and its <c>ci</c> passes <see cref="PrRules.MayAutoMerge"/>; else left out, never read from
/// PRWatch's own environment), <c>PATH</c>
/// (= <see cref="PollRunner.FixedPath"/>) and the git variables of <see cref="GitAccess.Variables"/> in its
/// environment; without an executable <c>gh</c> nothing starts. The
/// <c>claudePath</c> setting is resolved to its final target right before each start and only that target runs.
/// The stream-json output is read line by line and only figures are kept (cost, token counts, plan usage, the
/// credential's expiry and fixed codes), and of a review run the text of the last <c>result</c> event after
/// <see cref="RunReason.Sanitize"/> (<c>reason</c>, never of an <c>auth</c> run); no other text of the output, stderr
/// or the prompt is stored, and none is logged. A run
/// past the timeout (on the <see cref="TimeProvider"/>), with too much output or still going when the app stops
/// is killed with its process tree. Every run holds the update lock (<see cref="UpdateLock"/>) from before its
/// process starts to the end of its <c>finally</c>, touched every <see cref="LockTouchInterval"/> on the
/// <see cref="TimeProvider"/>, so RoomKit's updater never swaps the server under a review.</summary>
internal sealed partial class ClaudeReviewRunner : IReviewRunner, IDisposable
{
    public const int MaxLineBytes = 1024 * 1024;

    public const long MaxOutputBytes = 32L * 1024 * 1024;

    public const int MaxErrorBytes = 64 * 1024;

    public const int DefaultTimeoutSeconds = 3600;

    public const string PrsDirVariable = "FACTORY_PRS_DIR";

    public const string HeadlessVariable = "FACTORY_PR_HEADLESS";

    /// <summary>Set to <c>1</c> only while the PR's root has <c>autoMergeTrusted</c> on at the run's start, the PR
    /// is no release (<see cref="ReviewPick.Release"/>) and its <c>ci</c> passes <see cref="PrRules.MayAutoMerge"/>
    /// (for the pick and the stored PR): then
    /// <c>job.py pr merge</c> merges a trusted author's clean round headless without a merge request.</summary>
    public const string AutoMergeVariable = "FACTORY_PR_AUTOMERGE";

    public const string BudgetSubtype = "error_max_budget_usd";

    public const int MaxModels = 20;

    public const int MaxModelFields = 20;

    /// <summary>How often a run sets the lock folder's mtime (the updater counts a lock past 60 min as stale).</summary>
    public static readonly TimeSpan LockTouchInterval = TimeSpan.FromMinutes(10);

    /// <summary>The <c>rate_limit_info.status</c> values that are not a limit.</summary>
    public static readonly string[] AllowedStatuses = ["allowed", "allowed_warning"];

    /// <summary>How often a run's tag is checked for being over (<see cref="ITagClaim.IsOver"/>).</summary>
    public static readonly TimeSpan TagCheckInterval = TimeSpan.FromSeconds(10);

    public static readonly TimeSpan TagRenewInterval = TimeSpan.FromMinutes(5);

    /// <summary>After a renewal that failed.</summary>
    public static readonly TimeSpan TagRetryInterval = TimeSpan.FromMinutes(1);

    /// <summary>How long a start that failed waits for its killed process.</summary>
    private static readonly TimeSpan KillWait = TimeSpan.FromSeconds(5);

    private readonly object gate = new();

    private readonly SettingsStore settings;

    private readonly StatusStore status;

    private readonly UsageLedger ledger;

    private readonly TimeProvider time;

    private readonly UpdateLock updateLock;

    private Run? current;

    private bool stopping;

    public ClaudeReviewRunner(SettingsStore settings, StatusStore status, UsageLedger ledger, TimeProvider time,
        UpdateLock updateLock, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(updateLock);
        this.settings = settings;
        this.status = status;
        this.ledger = ledger;
        this.time = time;
        this.updateLock = updateLock;
        Timeout = timeout;
    }

    public TimeSpan Timeout { get; }

    /// <summary>Test-only: reads the <see cref="PollRunner.PassedVariables"/> from PRWatch's own environment. Always
    /// <see cref="Environment.GetEnvironmentVariable(string)"/> in production; never set from config or a request.
    /// Only the tests set it (through <c>InternalsVisibleTo</c>), so they never write the process environment.</summary>
    internal Func<string, string?> ReadVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Where <c>gh</c> is looked up (<see cref="GitAccess.Variables"/>): <see cref="PollRunner.FixedPath"/>,
    /// after the <c>--ToolPath</c> of a <c>dev</c> build (<see cref="WorkerServices.SearchPath"/>); never set from
    /// config or a request.</summary>
    internal string SearchPath { get; init; } = PollRunner.FixedPath;

    public bool IsBusy
    {
        get
        {
            lock (gate)
            {
                return current is not null;
            }
        }
    }

    /// <summary>The run timeout from the config value <c>RunTimeoutSeconds</c> (default 3600).</summary>
    public static TimeSpan TimeoutFrom(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        int seconds = configuration.GetValue("RunTimeoutSeconds", DefaultTimeoutSeconds);
        return TimeSpan.FromSeconds(seconds > 0 ? seconds : DefaultTimeoutSeconds);
    }

    /// <summary><c>job.py</c>'s default PR folder: <c>&lt;parent of root&gt;/&lt;root name&gt;-factory-prs</c>, or
    /// <c>null</c> for a root without a parent.</summary>
    public static string? PrsDir(string root)
    {
        ArgumentNullException.ThrowIfNull(root);
        string trimmed = Path.TrimEndingDirectorySeparator(root);
        string? parent = Path.GetDirectoryName(trimmed);
        string name = Path.GetFileName(trimmed);
        return parent is null || name.Length == 0 ? null : Path.Combine(parent, name + "-factory-prs");
    }

    /// <summary>Starts the run, or returns false and starts nothing: while a run is going or the app stops, while
    /// <c>enabled</c> is off, while the token brake holds (written to the status then), while the update lock is
    /// taken by anyone else (its holder written to the status then), for a project not in the discovered list, a number outside 1..999999999 or a head that
    /// is no sha, with no model for the mode (<c>model_unknown</c>), no usable claude (<c>claude_not_found</c>)
    /// or no usable <c>gh</c> (the check before the start shows that as <c>unreachable</c>), without a claim (only a
    /// cancel needs none) or when the claim's time is over.
    /// On true the run's <c>headSha</c> and <c>startedAt</c> are in the status and its start is in the usage
    /// ledger.</summary>
    public bool TryStart(ReviewPick pick, ITagClaim? claim)
    {
        ArgumentNullException.ThrowIfNull(pick);
        if (claim is null && pick.Request != RequestWriter.Cancel)
        {
            return false;
        }

        lock (gate)
        {
            if (current is not null || stopping)
            {
                return false;
            }

            if (PlanStart(pick) is not { } plan)
            {
                return false;
            }

            // A release merges only on the user's Merge tap: neither the pick nor the stored PR may be a release,
            // and the ci of both must pass the root's rule.
            List<PrStatus> stored = [.. status.Current.Prs.Where(pr =>
                pr.Root == pick.Root && pr.Project == pick.Project && pr.Number == pick.Number)];
            bool release = pick.Release || stored.Any(pr => pr.Release);
            bool ciPasses = PrRules.MayAutoMerge(pick.Root, pick.Ci)
                && stored.All(pr => PrRules.MayAutoMerge(pr.Root, pr.Ci));
            bool autoMerge = plan.RootSettings.AutoMergeTrusted && !release && ciPasses;
            IReadOnlyList<string>? argv;
            try
            {
                TapStatus? tap = status.Current.Taps.GetValueOrDefault(
                    PrRules.RunKey(pick.Root, pick.Project, pick.Number));
                argv = BuildArgv(pick, plan.Claude, plan.Model, plan.Settings.MaxBudgetUsd, plan.Prs,
                    autoMerge, tap, claim is { HasEarlierRounds: true });
            }
            catch (ArgumentException)
            {
                status.RecordError(StatusError.RunFailed);
                return false;
            }

            if (argv is null)
            {
                return false;
            }

            IReadOnlyDictionary<string, string>? git = GitAccess.Variables(SearchPath);
            if (git is null)
            {
                return false;
            }

            if (!updateLock.TryAcquire())
            {
                string? holder = updateLock.Holder() ?? LockHolder.Updater;
                status.Update(previous => previous with { UpdateLock = holder });
                return false;
            }

            // The last look before the start: this machine may have slept since its claim.
            if (claim is { IsOver: true })
            {
                updateLock.Release();
                status.Update(previous => previous with { UpdateLock = updateLock.Holder() });
                return false;
            }

            Process? process = Start(argv, plan.Root, plan.Prs, git, autoMerge);
            if (process is null)
            {
                updateLock.Release();
                status.Update(previous => previous with
                {
                    UpdateLock = updateLock.Holder(),
                    LastError = new StatusError(StatusError.RunFailed, time.GetUtcNow()),
                });
                return false;
            }

            // From here on the process runs: every way out either hands it to a monitor (current set, Monitor
            // started) or kills it in Abandon, so no claude run is left without a monitor, timeout or record.
            LedgerEntry? entry = null;
            CancellationTokenSource? timeout = null;
            ITimer? touch = null;
            try
            {
                AfterProcessStart();
                string key = PrRules.RunKey(pick.Root, pick.Project, pick.Number);
                DateTimeOffset startedAt = time.GetUtcNow();
                entry = ledger.Start(startedAt);
                status.Update(previous => previous with
                {
                    Runs = previous.Runs.SetItem(key, new RunStatus
                    {
                        Root = pick.Root,
                        HeadSha = pick.HeadSha,
                        StartedAt = startedAt,
                        Request = pick.Request,
                        Retried = pick.Retry || (previous.Runs.TryGetValue(key, out RunStatus? last)
                            && last.HeadSha == pick.HeadSha && last.Retried),
                    }),
                    LastError = previous.LastError is { } error
                        && StatusError.RunCodes.Contains(error.Code, StringComparer.Ordinal)
                            ? null
                            : previous.LastError,
                    UpdateLock = LockHolder.Run,
                });
                timeout = new CancellationTokenSource(Timeout, time);
                Run run = new(process, key, pick.HeadSha, entry, timeout, claim);
                touch = time.CreateTimer(_ => updateLock.Touch(time.GetUtcNow()), null, LockTouchInterval,
                    LockTouchInterval);
                run.Touch = touch;
                current = run;
                if (claim is { IsOver: true })
                {
                    run.End(RunStatus.Stopped);
                }

                run.Monitor = Task.Run(() => MonitorAsync(run));
                return true;
            }
            catch (Exception)
            {
                // Broad on purpose: whatever failed, the process is killed and the start undone (fixed code only).
                Abandon(process, touch, timeout, entry);
                return false;
            }
        }
    }

    /// <summary>False when <see cref="TryStart"/> would refuse <paramref name="pick"/> whatever its claim says, with
    /// the same codes in the status. The watcher asks before each claim, so a refusal that lasts sets no label at every
    /// poll.</summary>
    public bool CanStart(ReviewPick pick)
    {
        ArgumentNullException.ThrowIfNull(pick);
        lock (gate)
        {
            if (current is not null || stopping || PlanStart(pick) is null || GitAccess.Variables(SearchPath) is null)
            {
                return false;
            }

            if (updateLock.Holder() is { } holder)
            {
                status.Update(previous => previous with { UpdateLock = holder });
                return false;
            }

            return true;
        }
    }

    /// <summary>What a start of <paramref name="pick"/> needs from the settings, the root and the brake, or <c>null</c>
    /// when they refuse it (the brake, <c>model_unknown</c> and <c>claude_not_found</c> are written to the status then).
    /// Called under the gate.</summary>
    private StartPlan? PlanStart(ReviewPick pick)
    {
        Settings now = settings.Current;
        if (!now.Enabled
            || !RootKinds.IsReady(pick.Root)
            || now.Root(pick.Root) is not { Path: { } root } rootSettings
            || !SettingsRules.IsFactoryRoot(root)
            || !PrRules.IsNumber(pick.Number)
            || !PrRules.IsSha(pick.HeadSha)
            || PrsDir(root) is not { } prs)
        {
            return null;
        }

        IReadOnlyList<LedgerEntry> entries = ledger.Entries;
        DateTimeOffset checkedAt = time.GetUtcNow();
        BrakeStatus brake = TokenBrake.Evaluate(status.Current.PlanUsage, entries, now, checkedAt);
        if (brake.Holding)
        {
            status.Update(previous => previous with { Brake = brake });
            return null;
        }

        FactoryInfo info = FactoryInfoReader.Read(root);
        if (!info.Projects.Contains(pick.Project, StringComparer.Ordinal))
        {
            return null;
        }

        string? mode = rootSettings.ReviewerMode ?? info.DefaultMode;
        string? model = mode is not null && info.ReviewerModels.TryGetValue(mode, out string? found) ? found : null;
        if (model is null || !ClaudeArgs.IsModel(model))
        {
            status.RecordError(StatusError.ModelUnknown);
            return null;
        }

        string? claude = now.ClaudePath is null ? null : SettingsRules.ResolveExecutable(now.ClaudePath);
        if (claude is null)
        {
            status.RecordError(StatusError.ClaudeNotFound);
            return null;
        }

        return new StartPlan(now, rootSettings, root, prs, model, claude);
    }

    /// <summary>The argv of the pick's kind, never another kind's: <see cref="ClaudeArgs.Argv"/> for <c>claude</c>
    /// (with the pick's job), <see cref="GameArgs.Argv"/> for <c>game</c>, whose merge deny rule is left out only
    /// when <paramref name="autoMerge"/> (the rule that sets <c>FACTORY_PR_AUTOMERGE</c>) holds or the run is handed
    /// a fresh Merge tap (<see cref="IsMergeTapForHead"/>), and <c>null</c> (no start) for any other kind. Throws as
    /// those do.</summary>
    internal static IReadOnlyList<string>? BuildArgv(ReviewPick pick, string claude, string model, double budget,
        string prs, bool autoMerge, TapStatus? tap, bool earlierRounds = false)
    {
        ArgumentNullException.ThrowIfNull(pick);
        // A merge or a cancel posts no review, so it is told nothing about earlier ones.
        bool rounds = earlierRounds && pick.Request is not (RequestWriter.Merge or RequestWriter.Cancel);
        return pick.Root switch
        {
            RootKinds.Claude => ClaudeArgs.Argv(claude, pick.Project, pick.Number, model, budget, prs, pick.Job, rounds),
            RootKinds.Game => GameArgs.Argv(claude, pick.Project, pick.Number, model, budget, prs,
                mayMerge: autoMerge || IsMergeTapForHead(pick, tap), rounds),
            _ => null,
        };
    }

    /// <summary>True only when the pick hands over a <c>merge</c> request and the PR's last tap (<c>taps</c> in the
    /// status, under the pick's key) is a Merge tap for the pick's head: a merge request without a tap, a tap of
    /// another action, root or head keeps a game run's <c>pr merge</c> deny rule. What stays open: a push after the
    /// run has started makes the request stale inside the run (<c>job.py pr request</c> exits 8), but the run keeps
    /// its argv, so with the deny lifted only the game skill's own stop on that exit keeps it from merging the new
    /// head; closing that needs GameFactory's <c>job.py pr merge</c> to read <c>FACTORY_PR_AUTOMERGE</c>.</summary>
    internal static bool IsMergeTapForHead(ReviewPick pick, TapStatus? tap)
    {
        ArgumentNullException.ThrowIfNull(pick);
        return pick.Request == RequestWriter.Merge
            && tap is not null
            && tap.Action == RequestWriter.Merge
            && tap.Root == pick.Root
            && tap.HeadSha == pick.HeadSha;
    }

    /// <summary>Test-only: called right after the process has started and before its ledger entry, so a test can
    /// make the rest of the start fail. A no-op in production; never set from config or a request.</summary>
    internal Action AfterProcessStart { get; init; } = () => { };

    /// <summary>Test-only: called in the monitor after stdout has been read and before stderr and the exit are
    /// awaited, so a test can make the monitor fail after the stream was read. A no-op in production; never set
    /// from config or a request.</summary>
    internal Action AfterOutputRead { get; init; } = () => { };

    /// <summary>Undoes a start that failed after its process started, under <see cref="gate"/>: kills the process
    /// tree, disposes the timer, the timeout and the process, releases the update lock (only while it holds
    /// PRWatch's marker), clears <see cref="current"/>, ends the ledger entry without a cost and, best effort,
    /// records <c>run_failed</c> with the lock's holder. Never throws.</summary>
    private void Abandon(Process process, ITimer? touch, CancellationTokenSource? timeout, LedgerEntry? entry)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
            or NotSupportedException or AggregateException)
        {
            // Already gone (or not all of the tree could be reached).
        }

        // The caller takes the tag off next, so the process has to be gone by then.
        process.WaitForExit(KillWait);
        touch?.Dispose();
        timeout?.Dispose();
        process.Dispose();
        updateLock.Release();
        current = null;
        DateTimeOffset now = time.GetUtcNow();
        try
        {
            if (entry is not null)
            {
                ledger.End(entry, now, null);
            }
        }
        catch (Exception)
        {
            // Only the status write that reports a failed ledger write can throw here; the entry is ended.
        }

        try
        {
            status.Update(previous => previous with
            {
                UpdateLock = updateLock.Holder(),
                LastError = new StatusError(StatusError.RunFailed, now),
            });
        }
        catch (Exception)
        {
            // Best effort: a second failure is ignored, the run is already killed.
        }
    }

    /// <summary>Starts no new run and kills the running one (recorded as <c>stopped</c>), then waits until its end
    /// is written.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        Run? run;
        lock (gate)
        {
            stopping = true;
            run = current;
        }

        if (run is null)
        {
            return;
        }

        run.End(RunStatus.Stopped);
        try
        {
            await run.Monitor!.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host gave up waiting; the run is killed anyway.
        }
    }

    public void Dispose()
    {
        Run? run;
        lock (gate)
        {
            stopping = true;
            run = current;
        }

        run?.End(RunStatus.Stopped);
    }

    private Process? Start(IReadOnlyList<string> argv, string root, string prs,
        IReadOnlyDictionary<string, string> git, bool autoMerge)
    {
        ProcessStartInfo start = new(argv[0])
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in argv.Skip(1))
        {
            start.ArgumentList.Add(argument);
        }

        GitAccess.SetEnvironment(start, ReadVariable, git);
        start.Environment[PrsDirVariable] = prs;
        start.Environment[HeadlessVariable] = "1";
        if (autoMerge)
        {
            start.Environment[AutoMergeVariable] = "1";
        }
        else
        {
            start.Environment.Remove(AutoMergeVariable);
        }
        Process process = new() { StartInfo = start };
        try
        {
            if (process.Start())
            {
                return process;
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            // A fixed code only.
        }

        process.Dispose();
        return null;
    }

    private async Task MonitorAsync(Run run)
    {
        StreamFigures figures = new();
        bool authInStderr = false;
        int? exitCode = null;
        bool failed = false;
        using CancellationTokenSource ended = new();
        Task tag = Task.WhenAll(WatchTagAsync(run, ended.Token), RenewTagAsync(run, ended.Token));
        try
        {
            using CancellationTokenRegistration onTimeout = run.Timeout.Token.Register(() => run.End(RunStatus.Timeout));
            try
            {
                run.Process.StandardInput.Close();
            }
            catch (IOException)
            {
                // Already gone.
            }

            // Both reads stop when the run is ended (Run.End cancels Reads after the kill), so a descendant that
            // escaped the tree kill and still holds the pipes cannot keep the monitor from reaching Finish.
            CancellationToken reads = run.Reads.Token;
            Task<bool> stderr = MatchErrorAsync(run.Process.StandardError.BaseStream, reads);
            try
            {
                await ReadOutputAsync(run.Process.StandardOutput.BaseStream, run, figures, reads);
            }
            catch (OperationCanceledException) when (reads.IsCancellationRequested)
            {
                // Stopped by End: the run already has its reason; go on to the exit and Finish.
            }

            AfterOutputRead();
            authInStderr = await stderr;
            await run.Process.WaitForExitAsync(CancellationToken.None);
            exitCode = run.Process.ExitCode;
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or ObjectDisposedException)
        {
            failed = true;
            run.End(RunStatus.Error);
        }
        finally
        {
            try
            {
                Finish(run, figures, authInStderr, exitCode, failed);
            }
            finally
            {
                await EndTagAsync(run, tag, ended);
                Release(run);
            }
        }
    }

    /// <summary>Kills the run once its tag is over: another machine may take the PR five minutes later.</summary>
    private async Task WatchTagAsync(Run run, CancellationToken ended)
    {
        if (run.Claim is not { } claim)
        {
            return;
        }

        try
        {
            while (!claim.IsOver)
            {
                await Task.Delay(TagCheckInterval, time, ended);
            }

            run.End(RunStatus.Stopped);
        }
        catch (OperationCanceledException)
        {
            // The run has ended.
        }
    }

    /// <summary>Renews the run's tag, and kills the run when the own label is gone from the PR or the tag is over. A renewal
    /// that failed is tried again a little later.</summary>
    private async Task RenewTagAsync(Run run, CancellationToken ended)
    {
        if (run.Claim is not { } claim)
        {
            return;
        }

        try
        {
            TimeSpan wait = TagRenewInterval;
            while (true)
            {
                await Task.Delay(wait, time, ended);
                switch (await claim.RenewAsync(ended))
                {
                    case TagRenewal.Renewed:
                        wait = TagRenewInterval;
                        break;
                    case TagRenewal.Failed:
                        wait = TagRetryInterval;
                        break;
                    default:
                        run.End(RunStatus.Stopped);
                        return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The run has ended.
        }
    }

    /// <summary>Stops the renewals and takes the tag off, after the run's process has ended. The runner stays busy until
    /// then, so this machine never sets the label again while its removal is under way.</summary>
    private static async Task EndTagAsync(Run run, Task tag, CancellationTokenSource ended)
    {
        try
        {
            await ended.CancelAsync();
            await tag;
        }
        catch (Exception exception) when (StoreWrites.IsNonFatal(exception))
        {
            // Without renewals the tag is over in time by itself.
        }

        if (run.Claim is { } claim)
        {
            await claim.TakeOffAsync();
        }
    }

    private void Finish(Run run, StreamFigures figures, bool authInStderr, int? exitCode, bool failed)
    {
        try
        {
            // Released before endedAt is written, so a status that shows the end never shows the lock still held;
            // for that short gap the lock is gone while the run still counts as going (the process has exited).
            run.Touch?.Dispose();
            updateLock.Release();
            DateTimeOffset now = time.GetUtcNow();
            // Only a run with no end reason can be an auth error: a killed run (timeout, output_too_large,
            // stopped) keeps its reason as the result, so it never sets "needs login", and the non-zero exit of
            // the kill says nothing about the login. A run with any end reason (error included) after an auth
            // result keeps the login state: it is no ok either.
            bool auth = run.Reason is null && !failed && (figures.AuthInResult
                || (figures.Results == 0 && exitCode is not 0 && exitCode is not null && authInStderr));
            bool keepLogin = run.Reason is not null && figures.AuthInResult;
            string result;
            if (run.Reason is { } reason)
            {
                result = reason;
            }
            else if (auth)
            {
                result = RunStatus.Auth;
            }
            else if (figures.Results > 0 && figures.LastSubtype == BudgetSubtype)
            {
                result = RunStatus.Budget;
            }
            else if (figures.Results > 0 && !figures.AnyError && exitCode == 0)
            {
                result = RunStatus.Ok;
            }
            else
            {
                result = RunStatus.Error;
            }

            string? shortReason = result == RunStatus.Auth || figures.AuthInResult
                ? null
                : RunReason.Sanitize(figures.ResultText);
            bool? isError = figures.AnyError ? true : figures.Results > 0 ? false : null;
            ledger.End(run.Entry, now, figures.CostUsd);
            IReadOnlyList<LedgerEntry> entries = ledger.Entries;
            Settings brakeSettings = settings.Current;
            status.Update(previous =>
            {
                RunStatus started = previous.Runs.TryGetValue(run.Key, out RunStatus? found)
                    ? found
                    : new RunStatus { HeadSha = run.HeadSha };
                LoginStatus login = previous.Login;
                if (auth)
                {
                    login = login with { State = LoginStatus.NeedsLogin };
                }
                else if (figures.Results > 0 && !keepLogin)
                {
                    login = login with { State = LoginStatus.Ok };
                }

                if (figures.CredentialExpiresAt is { } expires)
                {
                    login = login with { CredentialExpiresAt = expires };
                }

                login = login with { ExpiresSoon = LoginStatus.IsExpiringSoon(login.CredentialExpiresAt, now) };
                return previous with
                {
                    Runs = RunReason.Trim(previous.Runs.SetItem(run.Key, started with
                    {
                        EndedAt = now,
                        ExitCode = exitCode,
                        Result = result,
                        CostUsd = figures.CostUsd,
                        IsError = isError,
                        ModelUsage = figures.ModelUsage,
                        Reason = RunJudge.IsReview(started) ? shortReason : null,
                    })),
                    Login = login,
                    Brake = TokenBrake.Evaluate(previous.PlanUsage, entries, brakeSettings, now),
                    UpdateLock = updateLock.Holder(),
                };
            });
        }
        finally
        {
            // Again, in case the end could not be written: the lock never outlives the run.
            run.Touch?.Dispose();
            updateLock.Release();
        }
    }

    /// <summary>The last step of a run: the runner is free for the next one.</summary>
    private void Release(Run run)
    {
        run.Timeout.Dispose();
        run.Reads.Dispose();
        run.Process.Dispose();
        lock (gate)
        {
            if (ReferenceEquals(current, run))
            {
                current = null;
            }
        }
    }

    /// <summary>Reads the output line by line: a line over <see cref="MaxLineBytes"/> is skipped, and past
    /// <see cref="MaxOutputBytes"/> in total the run ends as <c>output_too_large</c>. Throws
    /// <see cref="OperationCanceledException"/> once <paramref name="reads"/> is cancelled (the run was
    /// ended).</summary>
    private async Task ReadOutputAsync(Stream stream, Run run, StreamFigures figures, CancellationToken reads)
    {
        byte[] chunk = new byte[64 * 1024];
        using MemoryStream line = new();
        bool skipping = false;
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(chunk, reads)) > 0)
        {
            total += read;
            if (total > MaxOutputBytes)
            {
                run.End(RunStatus.OutputTooLarge);
                return;
            }

            int start = 0;
            while (start < read)
            {
                int newline = Array.IndexOf(chunk, (byte)'\n', start, read - start);
                int end = newline < 0 ? read : newline;
                if (!skipping)
                {
                    if (line.Length + (end - start) > MaxLineBytes)
                    {
                        skipping = true;
                        line.SetLength(0);
                    }
                    else
                    {
                        line.Write(chunk, start, end - start);
                    }
                }

                if (newline < 0)
                {
                    break;
                }

                if (!skipping)
                {
                    Handle(line.GetBuffer(), (int)line.Length, figures);
                }

                line.SetLength(0);
                skipping = false;
                start = newline + 1;
            }
        }

        if (!skipping && line.Length > 0)
        {
            Handle(line.GetBuffer(), (int)line.Length, figures);
        }
    }

    /// <summary>Takes the figures of one stream-json line; a line that is no JSON object is ignored.</summary>
    private void Handle(byte[] buffer, int length, StreamFigures figures)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, length));
        }
        catch (JsonException)
        {
            return;
        }

        using (document)
        {
            JsonElement item = document.RootElement;
            if (item.ValueKind != JsonValueKind.Object || ReadString(item, "type") is not { } type)
            {
                return;
            }

            if (type == "result")
            {
                TakeResult(item, figures);
            }
            else if (type == "rate_limit_event")
            {
                PlanUsage usage = ReadPlanUsage(item, time.GetUtcNow());
                status.Update(previous => previous with { PlanUsage = usage });
            }
        }
    }

    private static void TakeResult(JsonElement item, StreamFigures figures)
    {
        figures.Results++;
        bool isError = item.TryGetProperty("is_error", out JsonElement error) && error.ValueKind == JsonValueKind.True;
        figures.AnyError |= isError;
        string? text = ReadText(item, "result");
        figures.ResultText = text;
        if (isError && text is not null && AuthPattern().IsMatch(text))
        {
            figures.AuthInResult = true;
        }

        figures.CostUsd = ReadNumber(item, "total_cost_usd");
        figures.LastSubtype = ReadString(item, "subtype") == BudgetSubtype ? BudgetSubtype : null;
        figures.ModelUsage = item.TryGetProperty("modelUsage", out JsonElement usage) ? ReadModelUsage(usage) : null;
        figures.CredentialExpiresAt = item.TryGetProperty("credential_expires_at", out JsonElement expires)
            ? ReadTime(expires)
            : null;
    }

    /// <summary>The model names (as <see cref="ClaudeArgs.IsModel"/> accepts them) with their numeric fields only,
    /// at most <see cref="MaxModels"/> models and <see cref="MaxModelFields"/> fields each.</summary>
    private static Dictionary<string, IReadOnlyDictionary<string, double>>? ReadModelUsage(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Dictionary<string, IReadOnlyDictionary<string, double>> models = new(StringComparer.Ordinal);
        foreach (JsonProperty model in usage.EnumerateObject())
        {
            if (models.Count >= MaxModels)
            {
                break;
            }

            if (!ClaudeArgs.IsModel(model.Name) || model.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            Dictionary<string, double> counts = new(StringComparer.Ordinal);
            foreach (JsonProperty field in model.Value.EnumerateObject())
            {
                if (counts.Count >= MaxModelFields)
                {
                    break;
                }

                if (FieldPattern().IsMatch(field.Name)
                    && field.Value.ValueKind == JsonValueKind.Number
                    && field.Value.TryGetDouble(out double number)
                    && double.IsFinite(number))
                {
                    counts.TryAdd(field.Name, number);
                }
            }

            models.TryAdd(model.Name, counts);
        }

        return models;
    }

    private static PlanUsage ReadPlanUsage(JsonElement item, DateTimeOffset now)
    {
        UsageWindow? fiveHour = null;
        UsageWindow? sevenDay = null;
        string? state = null;
        if (item.TryGetProperty("rate_limit_info", out JsonElement info) && info.ValueKind == JsonValueKind.Object)
        {
            state = ReadString(info, "status");
            if (info.TryGetProperty("unifiedWindows", out JsonElement windows) && windows.ValueKind == JsonValueKind.Object)
            {
                fiveHour = ReadWindow(windows, "five_hour");
                sevenDay = ReadWindow(windows, "seven_day");
            }
        }

        return new PlanUsage
        {
            FiveHour = fiveHour,
            SevenDay = sevenDay,
            Limited = state is null || !AllowedStatuses.Contains(state, StringComparer.Ordinal),
            At = now,
        };
    }

    private static UsageWindow? ReadWindow(JsonElement windows, string name)
    {
        if (!windows.TryGetProperty(name, out JsonElement window) || window.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return new UsageWindow
        {
            Utilization = ReadNumber(window, "utilization"),
            ResetsAt = window.TryGetProperty("resetsAt", out JsonElement resets) ? ReadTime(resets) : null,
        };
    }

    /// <summary>An ISO-8601 string, or a number of epoch seconds (milliseconds from 10^11 on).</summary>
    public static DateTimeOffset? ReadTime(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            return DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out DateTimeOffset parsed)
                    ? parsed.ToUniversalTime()
                    : null;
        }

        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out double number) || !double.IsFinite(number))
        {
            return null;
        }

        double milliseconds = Math.Abs(number) >= 1e11 ? number : number * 1000;
        if (milliseconds < -62_135_596_800_000 || milliseconds > 253_402_300_799_999)
        {
            return null;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds((long)milliseconds);
    }

    private static double? ReadNumber(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out JsonElement value)
            && value.ValueKind == JsonValueKind.Number
            && value.TryGetDouble(out double number)
            && double.IsFinite(number)
                ? number
                : null;
    }

    private static string? ReadString(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    /// <summary><see cref="ReadString"/>, and <c>null</c> for a string that is no valid text (a lone surrogate), so
    /// untrusted text never ends a run.</summary>
    private static string? ReadText(JsonElement item, string name)
    {
        try
        {
            return ReadString(item, name);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Reads stderr to its end so the child never blocks on a full pipe, keeps at most
    /// <see cref="MaxErrorBytes"/>, and only matches them against the auth pattern; the text is then thrown
    /// away. Once <paramref name="reads"/> is cancelled (the run was ended) it stops and returns <c>false</c>.</summary>
    private static async Task<bool> MatchErrorAsync(Stream stream, CancellationToken reads)
    {
        byte[] kept = new byte[MaxErrorBytes];
        int length = 0;
        byte[] chunk = new byte[8192];
        int read;
        try
        {
            while ((read = await stream.ReadAsync(chunk, reads)) > 0)
            {
                int take = Math.Min(read, MaxErrorBytes - length);
                Array.Copy(chunk, 0, kept, length, take);
                length += take;
            }

            return AuthPattern().IsMatch(Encoding.UTF8.GetString(kept, 0, length));
        }
        catch (IOException)
        {
            return false;
        }
        catch (OperationCanceledException) when (reads.IsCancellationRequested)
        {
            return false;
        }
        finally
        {
            Array.Clear(kept, 0, length);
        }
    }

    /// <summary><c>prwatch_smoke.AUTH</c>.</summary>
    [GeneratedRegex(@"authenticat|oauth|not logged in|/login|\b401\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AuthPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex FieldPattern();

    /// <summary>One running process, its <c>runs</c> key and head, its ledger entry, its timeout, the signal that
    /// stops its output reads and the first reason it was ended for (<c>timeout</c>, <c>output_too_large</c>,
    /// <c>stopped</c>).</summary>
    private sealed class Run
    {
        private string? reason;

        public Run(Process process, string key, string headSha, LedgerEntry entry, CancellationTokenSource timeout,
            ITagClaim? claim)
        {
            Claim = claim;
            Process = process;
            Key = key;
            HeadSha = headSha;
            Entry = entry;
            Timeout = timeout;
        }

        public Process Process { get; }

        public string Key { get; }

        public string HeadSha { get; }

        /// <summary>The run's entry in the usage ledger.</summary>
        public LedgerEntry Entry { get; }

        public CancellationTokenSource Timeout { get; }

        /// <summary>The tag on the PR; only a cancel has none.</summary>
        public ITagClaim? Claim { get; }

        /// <summary>Cancelled by <see cref="End"/> after the kill, so the stdout and stderr reads stop even while a
        /// descendant that escaped the tree kill still holds the pipes; disposed in <c>Release</c>.</summary>
        public CancellationTokenSource Reads { get; } = new();

        public Task? Monitor { get; set; }

        /// <summary>The timer that touches the update lock while the run goes.</summary>
        public ITimer? Touch { get; set; }

        public string? Reason => Volatile.Read(ref reason);

        /// <summary>Records <paramref name="why"/> unless a reason is already set, kills the process tree and then
        /// stops the output reads. Never throws, also after <c>Finish</c> (a late stop, dispose or
        /// timeout).</summary>
        public void End(string why)
        {
            Interlocked.CompareExchange(ref reason, why, null);
            try
            {
                Process.Kill(entireProcessTree: true);
            }
            catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
                or NotSupportedException)
            {
                // Already gone (or disposed).
            }

            try
            {
                Reads.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Finish has run: nothing is read any more.
            }
        }
    }

    /// <summary>The figures of the stream so far: the last <c>result</c>'s values, whether any was an error and
    /// whether one was an auth error.</summary>
    private sealed class StreamFigures
    {
        public int Results { get; set; }

        public bool AnyError { get; set; }

        public bool AuthInResult { get; set; }

        public double? CostUsd { get; set; }

        /// <summary>The raw text of the last <c>result</c> event, kept in memory until the run's end.</summary>
        public string? ResultText { get; set; }

        public string? LastSubtype { get; set; }

        public Dictionary<string, IReadOnlyDictionary<string, double>>? ModelUsage { get; set; }

        public DateTimeOffset? CredentialExpiresAt { get; set; }
    }

    private sealed record StartPlan(Settings Settings, RootSettings RootSettings, string Root, string Prs, string Model,
        string Claude);
}
