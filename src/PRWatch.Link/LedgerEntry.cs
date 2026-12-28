namespace PRWatch;

/// <summary>One started run in the ledger: when it started, and when it ended with the cost of its last
/// <c>result</c> (numbers and times only).</summary>
internal sealed record LedgerEntry
{
    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? EndedAt { get; init; }

    public double? CostUsd { get; init; }
}
