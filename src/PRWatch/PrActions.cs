namespace PRWatch;

/// <summary>The taps the web app offers for a PR: <c>consent</c>, <c>review</c>, <c>merge</c> and <c>cancel</c>, only where
/// they apply. Pure: it reads the PR of the last poll, its last run and the settings of the PR's root, nothing
/// else. A <c>game</c> PR gets the same taps as a <c>claude</c> PR in the same state; a PR of a kind whose argv is
/// not pinned (<see cref="RootKinds.IsReady"/>; none of the table today) gets no tap at all.</summary>
internal static class PrActions
{
    public const string Consent = "consent";

    public const string Review = "review";

    public const string Merge = "merge";

    public const string Cancel = "cancel";

    public static readonly string[] All = [Consent, Review, Merge, Cancel];

    /// <summary>No tap while a request is waiting (a request a run already used, <c>requestUnused</c>, waits for
    /// nothing: its PR gets the taps it would have without it). Otherwise <c>consent</c> for an untrusted author whose round
    /// is missing, not current or has no tests verdict; <c>review</c> for a trusted author whose head has no finished
    /// round (<see cref="RunJudge.IsFinished"/>) while no run of the PR is going; <c>merge</c> for a current clean round unless a trusted
    /// author's round merges on its own (the root's <c>autoMergeTrusted</c> and a <c>ci</c> that passes
    /// <see cref="PrRules.MayAutoMerge"/>), and always for a release (<see cref="PrStatus.Release"/>),
    /// which merges only on a tap; <c>merge</c> also for every current nit-only round (<see cref="PrRules.IsNitsOnly"/>),
    /// trusted or not and whatever <c>autoMergeTrusted</c> says, since <c>job.py pr merge</c> merges one only on a merge
    /// request; <c>cancel</c> while the PR is in
    /// <c>review</c>. A PR that waits for its repository (<c>waiting</c>) keeps its taps. A PR whose base is refused only gets
    /// <c>cancel</c>, also with a leftover review or merge request.</summary>
    public static IReadOnlyList<string> For(PrStatus pr, Settings settings, RunStatus? run = null)
    {
        ArgumentNullException.ThrowIfNull(pr);
        ArgumentNullException.ThrowIfNull(settings);
        if (!RootKinds.IsReady(pr.Root))
        {
            return [];
        }

        bool cancel = string.Equals(pr.Stage, "review", StringComparison.Ordinal);
        if (pr.BaseRefused)
        {
            return cancel && (pr.Request != Cancel || pr.RequestUnused) ? [Cancel] : [];
        }

        if (pr.Request is not null && !pr.RequestUnused)
        {
            return [];
        }

        List<string> actions = [];
        RoundStatus? round = pr.Round;
        if (!pr.Trusted && (round is null || !round.Current || round.Tests is null))
        {
            actions.Add(Consent);
        }

        if (pr.Trusted && !RunJudge.IsFinished(pr) && run is not { EndedAt: null })
        {
            actions.Add(Review);
        }

        bool mergesAlone = pr.Trusted
            && settings.Root(pr.Root).AutoMergeTrusted
            && PrRules.MayAutoMerge(pr.Root, pr.Ci);
        if ((round is { Current: true, Clean: true } && (pr.Release || !mergesAlone))
            || (round is { Current: true } && PrRules.IsNitsOnly(round)))
        {
            actions.Add(Merge);
        }

        if (cancel)
        {
            actions.Add(Cancel);
        }

        return actions;
    }
}
