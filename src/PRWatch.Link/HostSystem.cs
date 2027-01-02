namespace PRWatch;

/// <summary>Which system the programs run on, for what PRWatch offers there. Injected, so a test on one system can show
/// what the other one does; calls into the system itself still ask <see cref="OperatingSystem"/>.</summary>
internal sealed record HostSystem
{
    /// <summary>The page's line while reviews, taps and pairing are not built for Windows.</summary>
    public const string NoReviewsText = "Reviews and actions don't work on Windows yet.";

    /// <summary>The answer to a Game Factory root on Windows.</summary>
    public const string NoGameText = "The Game Factory doesn't work on Windows yet.";

    /// <summary>The answer of the command <c>devices</c> on Windows.</summary>
    public const string NoFaceIdText = "Face ID doesn't work on Windows yet.";

    public static readonly HostSystem Mac = new() { IsWindows = false };

    public static readonly HostSystem Windows = new() { IsWindows = true };

    /// <summary>The system this process runs on.</summary>
    public static HostSystem Current => OperatingSystem.IsWindows() ? Windows : Mac;

    public required bool IsWindows { get; init; }

    /// <summary>True when reviews can run and taps are taken.</summary>
    public bool HasReviews => !IsWindows;

    /// <summary>True when the root of <paramref name="kind"/> can be watched.</summary>
    public bool Watches(string kind)
    {
        return !IsWindows || kind == RootKinds.Claude;
    }
}
