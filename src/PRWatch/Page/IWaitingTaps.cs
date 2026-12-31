using System.Collections.Immutable;
using PRWatch.Link;

namespace PRWatch.Page;

/// <summary>A tap that the page server keeps for a worker that is away, and nothing about its pull request beyond what
/// the tap needs (<c>docs/waiting-taps.md</c>). Once it ended it has a code and a time and no signature.</summary>
internal sealed record KeptTap
{
    /// <summary>The machine's <see cref="KnownWorker.GetId"/>; <c>null</c> for the only worker of one
    /// machine.</summary>
    public required string? Worker { get; init; }

    public required string Root { get; init; }

    public required string Project { get; init; }

    public required int Number { get; init; }

    /// <summary><see cref="PrActions.Review"/>, <see cref="PrActions.Consent"/> or
    /// <see cref="PrActions.Merge"/>.</summary>
    public required string Action { get; init; }

    public required string Commit { get; init; }

    /// <summary><see cref="WaitingMark.Id"/>.</summary>
    public required string Id { get; init; }

    public required DateTimeOffset TappedAt { get; init; }

    /// <summary>The signature; <c>null</c> for a tap without one and for an ended one.</summary>
    public required TapFaceId? FaceId { get; init; }

    /// <summary>Why it ended, one of <see cref="RequestErrors.All"/>; <c>null</c> while it waits.</summary>
    public required string? Error { get; init; }

    /// <summary>When it ended; <c>null</c> while it waits.</summary>
    public required DateTimeOffset? EndedAt { get; init; }
}

/// <summary>The waiting taps. The page ends here: behind it is a file.</summary>
internal interface IWaitingTaps
{
    /// <summary>The taps, none when none was ever kept, or <c>null</c> when that can't be told: then nothing may be
    /// kept or sent.</summary>
    public ImmutableArray<KeptTap>? Read();

    /// <summary>Replaces the list; false when that failed. Only after a <see cref="Read"/> that gave one.</summary>
    public bool Save(ImmutableArray<KeptTap> taps);
}
