namespace PRWatch.Tests;

/// <summary>A claim for tests that does nothing on GitHub: the test sets what it answers.</summary>
internal sealed class FakeClaim : ITagClaim
{
    private int renewals;

    private int takeOffs;

    public bool HasEarlierRounds { get; init; }

    public bool IsOver => Over();

    /// <summary>What <see cref="IsOver"/> answers.</summary>
    public Func<bool> Over { get; set; } = () => false;

    /// <summary>What a renewal answers, given its number from 1.</summary>
    public Func<int, TagRenewal> Renewal { get; set; } = _ => TagRenewal.Renewed;

    /// <summary>Called when the label is taken off.</summary>
    public Action TakingOff { get; set; } = () => { };

    public int Renewals => Volatile.Read(ref renewals);

    public int TakeOffs => Volatile.Read(ref takeOffs);

    public Task<TagRenewal> RenewAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Renewal(Interlocked.Increment(ref renewals)));
    }

    public Task TakeOffAsync()
    {
        TakingOff();
        Interlocked.Increment(ref takeOffs);
        return Task.CompletedTask;
    }
}

/// <summary>Gives every claim at once, unless the test sets <see cref="Answer"/>, and records the picks.</summary>
internal sealed class FakeReviewTag : IReviewTag
{
    private readonly object gate = new();

    private readonly List<ReviewPick> calls = [];

    public Func<ReviewPick, TagAnswer> Answer { get; set; } = _ => new TagAnswer(new FakeClaim(), null, null);

    public IReadOnlyList<ReviewPick> Calls
    {
        get
        {
            lock (gate)
            {
                return [.. calls];
            }
        }
    }

    public Task<TagAnswer> ClaimAsync(ReviewPick pick, string root, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            calls.Add(pick);
        }

        return Task.FromResult(Answer(pick));
    }
}

/// <summary>For the runner's tests that are not about the tag.</summary>
internal static class RunnerStarts
{
    /// <summary>Starts <paramref name="pick"/> with a claim that holds for ever.</summary>
    public static bool TryStart(this IReviewRunner runner, ReviewPick pick)
    {
        return runner.TryStart(pick, new FakeClaim());
    }
}
