namespace PRWatch;

/// <summary>The PR the watcher hands to the runner: its root kind (<see cref="RootKinds"/>; the runner builds that
/// kind's own argv, <c>claude</c> or <c>game</c>, and starts nothing for a kind whose argv is not pinned), its checked
/// project and number, the head it saw, whether its author is trusted and its pending request (<c>null</c> or one of
/// <see cref="PrRules.Requests"/>, recorded as the run's <c>request</c>). <see cref="Retry"/> marks the one more run
/// PRWatch starts on its own after a failed one (recorded as <c>retried</c>); its request is then the failed run's, so
/// a request file left behind stays used. <see cref="Job"/> is the PR's polled job id (<see cref="PrRules.IsJobId"/>)
/// or <c>null</c>: it only adds the job's Read rule to the run's allow-list and changes no start rule.
/// <see cref="Release"/> marks a release PR (<see cref="PrRules.IsRelease"/>): its run never gets
/// <c>FACTORY_PR_AUTOMERGE</c>. <see cref="Ci"/> is the PR's polled <c>ci</c> (<see cref="PrRules.ReadCi"/>), read only
/// by <see cref="PrRules.MayAutoMerge"/>. <see cref="Url"/> is the PR's page (<see cref="PrStatus.Url"/>), which the claim
/// compares with GitHub's.</summary>
internal sealed record ReviewPick(string Root, string Project, int Number, string HeadSha, bool Trusted,
    string? Request, bool Retry = false, string? Job = null, bool Release = false, bool? Ci = null,
    string? Url = null);

/// <summary>Starts one review run at a time (<see cref="ClaudeReviewRunner"/> in production). A runner that
/// returns true has written the run's <c>headSha</c> and <c>startedAt</c> to the status.</summary>
internal interface IReviewRunner
{
    /// <summary>True while a run is going; the watcher picks nothing then.</summary>
    public bool IsBusy { get; }

    /// <summary>False while a run for <paramref name="pick"/> would not start whatever its claim says; asked before a
    /// claim, so that no label is set for nothing.</summary>
    public bool CanStart(ReviewPick pick);

    /// <summary>Starts a run for <paramref name="pick"/>; false when nothing was started. Every run but a cancel needs a
    /// <paramref name="claim"/>, which the runner takes off once a run that started has ended; the caller keeps the claim
    /// when nothing was started.</summary>
    public bool TryStart(ReviewPick pick, ITagClaim? claim);
}
