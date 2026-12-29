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
    /// nothing: its PR gets the taps it would have without it, and so does one with an expired tap,
    /// <c>requestExpired</c>). Otherwise <c>consent</c> for an untrusted author whose round
    /// is missing, not current or has no tests verdict; <c>review</c> for a trusted author while no run of the PR is
    /// going, when the head has no finished round (<see cref="RunJudge.IsFinished"/>) or the finished current round
    /// has the tests verdict exactly <c>fail</c> (ordinal; the web app labels it Review again, so a round that failed
    /// on flaky tests runs again for the same head); <c>merge</c> for a current clean or nit-only round
    /// (<see cref="PrRules.IsNitsOnly"/>) whose tests verdict is exactly <c>pass</c> or <c>none</c>
    /// (ordinal; <c>fail</c>, a missing verdict or any other value offers none) unless it merges on its own
    /// (<see cref="PrRules.MergesAlone"/>: a trusted author, the root's <c>autoMergeTrusted</c>, a <c>ci</c> that
    /// passes <see cref="PrRules.MayAutoMerge"/>, no release, and a clean round, or a round whose nits are all low
    /// on a <c>claude</c> root). So a release (<see cref="PrStatus.Release"/>) offers it whenever its tests verdict
    /// allows, and a nit-only round with any nit above low, or of a <c>game</c> root, offers it for every author
    /// whatever <c>autoMergeTrusted</c> says, since <c>job.py pr merge</c> merges one only on a merge request; <c>cancel</c>
    /// while the PR is in <c>review</c>. A PR that waits for its repository (<c>waiting</c>) keeps its taps. A PR
    /// whose base is refused only gets <c>cancel</c>, also with a leftover review or merge request.</summary>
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

        if (pr.Request is not null && !pr.RequestUnused && pr.RequestExpired is null)
        {
            return [];
        }

        List<string> actions = [];
        RoundStatus? round = pr.Round;
        if (!pr.Trusted && (round is null || !round.Current || round.Tests is null))
        {
            actions.Add(Consent);
        }

        if (pr.Trusted && run is not { EndedAt: null }
            && (!RunJudge.IsFinished(pr)
                || (round is { Current: true } && string.Equals(round.Tests, "fail", StringComparison.Ordinal))))
        {
            actions.Add(Review);
        }

        if (round is { Current: true }
            && (round.Clean || PrRules.IsNitsOnly(round))
            && (string.Equals(round.Tests, "pass", StringComparison.Ordinal)
                || string.Equals(round.Tests, "none", StringComparison.Ordinal))
            && !PrRules.MergesAlone(pr, settings))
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
