namespace PRWatch;

/// <summary>What a run and its PR's round say about the review. A round is finished for a head when it is the head's
/// and the poll says <c>commented</c>. Pure: it reads the records only.</summary>
internal static class RunJudge
{
    /// <summary>True for a run that was handed no request or <c>review</c>; <c>merge</c> and <c>cancel</c> runs are
    /// never judged.</summary>
    public static bool IsReview(RunStatus run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Request is null or PrActions.Review;
    }

    /// <summary>True when the PR's round is finished for its head.</summary>
    public static bool IsFinished(PrStatus pr)
    {
        ArgumentNullException.ThrowIfNull(pr);
        return pr.Round is { Commented: true } round && round.HeadSha == pr.HeadSha;
    }

    /// <summary>True while <paramref name="run"/> is judged failed, names the PR's head and the round is
    /// unfinished.</summary>
    public static bool IsFailed(PrStatus pr, RunStatus? run)
    {
        ArgumentNullException.ThrowIfNull(pr);
        return run is { Failed: true } && run.HeadSha == pr.HeadSha && !IsFinished(pr);
    }

    /// <summary>True when <paramref name="run"/> is a failed run that PRWatch starts once more on its own: of a
    /// trusted PR with auto-review on in its root, whose base is reviewed and whose head was not retried yet.</summary>
    public static bool IsRetry(PrStatus pr, RunStatus? run, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(pr);
        ArgumentNullException.ThrowIfNull(settings);
        return IsFailed(pr, run) && !run!.Retried && pr.Trusted && settings.Root(pr.Root).AutoReviewTrusted
            && !pr.BaseRefused;
    }
}
