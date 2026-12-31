namespace PRWatch.Link;

/// <summary>What the worker tells the page: the status (its <c>updateLock</c> is who holds the lock now), the
/// settings, the usage ledger's entries (oldest start first) and what each root offers.</summary>
internal sealed record WorkerState
{
    public required Status Status { get; init; }

    public required Settings Settings { get; init; }

    public required IReadOnlyList<LedgerEntry> Ledger { get; init; }

    public required RootInfos Roots { get; init; }

    /// <summary>True for a worker on Windows, where no review runs, no tap is taken and no Game Factory is watched
    /// yet.</summary>
    public required bool ReviewsUnavailable { get; init; }

    /// <summary>The devices registered for Face ID; <c>null</c> on Windows, where there are none yet.</summary>
    public required DeviceState? Devices { get; init; }

    /// <summary>True when a tap from this machine's own page needs Face ID (one from a page server elsewhere always
    /// does) and when a settings change needs it from any page.</summary>
    public required bool FaceId { get; init; }

    /// <summary>What a tap is signed with while the worker is away; <c>null</c> when none can be signed and on
    /// Windows.</summary>
    public required WaitingSetup? WaitingSetup { get; init; }
}

/// <summary>One <see cref="FactoryInfo"/> per kind of <see cref="RootKinds"/>, read from that kind's root by the
/// worker (<see cref="FactoryInfo.Empty"/> while the root is unset or invalid).</summary>
internal sealed record RootInfos
{
    public required FactoryInfo Claude { get; init; }

    public required FactoryInfo Game { get; init; }

    /// <summary>The info of <paramref name="kind"/>; throws for a kind outside the table.</summary>
    public FactoryInfo Get(string kind)
    {
        return kind switch
        {
            RootKinds.Claude => Claude,
            RootKinds.Game => Game,
            _ => throw new ArgumentException("unknown root kind", nameof(kind)),
        };
    }
}
