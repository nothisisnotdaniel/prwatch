namespace PRWatch.Tests;

/// <summary>A review runner for tests: <see cref="IsBusy"/> and the <see cref="TryStart"/> result are set by the
/// test, and every call is recorded. Like the real runner, a true result writes the run's <c>headSha</c> and
/// <c>startedAt</c>, <c>request</c> and <c>retried</c> to <see cref="Status"/> (when set) at <see cref="Clock"/>'s time. It never starts a
/// process.</summary>
internal sealed class FakeReviewRunner : IReviewRunner
{
    private readonly object gate = new();

    private readonly List<ReviewPick> calls = [];

    public bool IsBusy { get; set; }

    public bool Result { get; set; } = true;

    /// <summary>The answer of <see cref="CanStart"/>.</summary>
    public bool Ready { get; set; } = true;

    public StatusStore? Status { get; set; }

    public TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>The claim of the last call.</summary>
    public ITagClaim? Claim { get; private set; }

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

    public bool CanStart(ReviewPick pick)
    {
        return Ready;
    }

    public bool TryStart(ReviewPick pick, ITagClaim? claim)
    {
        lock (gate)
        {
            calls.Add(pick);
            Claim = claim;
        }

        if (Result && Status is not null)
        {
            DateTimeOffset now = Clock.GetUtcNow();
            Status.Update(previous => previous with
            {
                Runs = previous.Runs.SetItem(
                    PrRules.RunKey(pick.Root, pick.Project, pick.Number), new RunStatus
                    {
                        Root = pick.Root,
                        HeadSha = pick.HeadSha,
                        StartedAt = now,
                        Request = pick.Request,
                        Retried = pick.Retry || (previous.Runs.TryGetValue(
                            PrRules.RunKey(pick.Root, pick.Project, pick.Number), out RunStatus? last)
                            && last.HeadSha == pick.HeadSha && last.Retried),
                    }),
            });
        }

        return Result;
    }
}
