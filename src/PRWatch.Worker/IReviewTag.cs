namespace PRWatch;

/// <summary>How a renewal of a tag ended.</summary>
internal enum TagRenewal
{
    Renewed,

    /// <summary>GitHub could not be read or written; the tag still runs until its time is over.</summary>
    Failed,

    /// <summary>The own label is no longer on the PR.</summary>
    Gone,

    /// <summary>The claim's time was over before the answer came.</summary>
    Over,
}

/// <summary>A PR that this machine has tagged, from the claim until <see cref="TakeOffAsync"/>.</summary>
internal interface ITagClaim
{
    /// <summary>True when the rounds of other machines were written to <see cref="EarlierRounds.FileName"/>.</summary>
    public bool HasEarlierRounds { get; }

    /// <summary>True once <see cref="ReviewTag.RunTime"/> has passed since the last sign of the tag: nothing may start
    /// and a run must be killed. Stays true.</summary>
    public bool IsOver { get; }

    public Task<TagRenewal> RenewAsync(CancellationToken cancellationToken);

    /// <summary>Takes the own label off the PR. Only after the run's processes have ended. Never throws; a failure changes
    /// nothing else.</summary>
    public Task TakeOffAsync();
}

/// <summary>What a claim gave: the <see cref="Claim"/>, or why the PR waits (one of <see cref="PrWaiting.All"/>) and, when it
/// may be shown, the name of the machine it waits for.</summary>
internal sealed record TagAnswer(ITagClaim? Claim, string? Waiting, string? Machine)
{
    public static readonly TagAnswer Failed = new(null, PrWaiting.TagFailed, null);
}

/// <summary>Tags a PR on GitHub before a review or a merge, so that two machines never work on the same one
/// (<see cref="ReviewTag"/> in production).</summary>
internal interface IReviewTag
{
    /// <summary>Claims the PR of <paramref name="pick"/>. Whoever gets a <see cref="TagAnswer.Claim"/> has to take it off
    /// again. Cancelling throws <see cref="OperationCanceledException"/> after the own label was taken off.</summary>
    public Task<TagAnswer> ClaimAsync(ReviewPick pick, string root, CancellationToken cancellationToken);
}
