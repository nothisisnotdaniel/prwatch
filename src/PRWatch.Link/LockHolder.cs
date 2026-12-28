namespace PRWatch;

/// <summary>The fixed codes for who holds <c>.update.lock</c> (<see cref="UpdateLock.Holder"/>). Pure, so the page side
/// may read them without the lock.</summary>
internal static class LockHolder
{
    /// <summary>PRWatch holds the lock for a run.</summary>
    public const string Run = "run";

    /// <summary>Any other <c>.update.lock</c>.</summary>
    public const string Updater = "updater";

    public static readonly string[] All = [Run, Updater];
}
