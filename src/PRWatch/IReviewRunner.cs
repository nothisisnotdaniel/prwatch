namespace PRWatch;

/// <summary>The PR the watcher hands to the runner: its checked project and number, the head it saw, whether its
/// author is trusted and its pending request (<c>null</c> or one of <see cref="PrRules.Requests"/>, recorded as the run's <c>request</c>).
/// <see cref="Retry"/> marks the one more run PRWatch starts on its own after a failed one (recorded as <c>retried</c>);
/// its request is then the failed run's, so a request file left behind stays used. <see cref="Job"/> is the PR's
/// polled job id (<see cref="PrRules.IsJobId"/>) or <c>null</c>: it only adds the job's Read rule to the run's
/// allow-list and changes no start rule. <see cref="Release"/> marks a release PR (<see cref="PrRules.IsRelease"/>):
/// its run never gets <c>FACTORY_PR_AUTOMERGE</c>.</summary>
internal sealed record ReviewPick(string Project, int Number, string HeadSha, bool Trusted, string? Request,
    bool Retry = false, string? Job = null, bool Release = false);

/// <summary>Starts one review run at a time (<see cref="ClaudeReviewRunner"/> in production). A runner that
/// returns true has written the run's <c>headSha</c> and <c>startedAt</c> to the status.</summary>
internal interface IReviewRunner
{
    /// <summary>True while a run is going; the watcher picks nothing then.</summary>
    public bool IsBusy { get; }

    /// <summary>Starts a run for <paramref name="pick"/>; false when nothing was started.</summary>
    public bool TryStart(ReviewPick pick);
}
