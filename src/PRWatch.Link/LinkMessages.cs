namespace PRWatch.Link;

/// <summary>The fixed values of the connection between the two programs (<c>docs/worker-link.md</c>).</summary>
internal static class LinkProtocol
{
    /// <summary>The page server's route that the worker connects to.</summary>
    public const string Route = "/api/worker";

    /// <summary>The request header with the worker's version, which must be the page server's.</summary>
    public const string VersionHeader = "PRWatch-Version";

    /// <summary>The largest message; a larger one closes the connection.</summary>
    public const int MaxMessageBytes = 8 * 1024 * 1024;
}

/// <summary>One call from the page server to the worker: a tap, a settings change, a step of
/// registering a device or, with none of them, the question for the <see cref="WorkerState"/>.</summary>
internal sealed record LinkCall
{
    public required long Id { get; init; }

    public RequestCommand? Request { get; init; }

    public SettingsCommand? Settings { get; init; }

    public DeviceCommand? Device { get; init; }
}

/// <summary>The worker's answer to the <see cref="LinkCall"/> with the same <see cref="Id"/>: exactly the part that
/// was asked for.</summary>
internal sealed record LinkAnswer
{
    public required long Id { get; init; }

    public WorkerState? State { get; init; }

    public RequestAnswer? Request { get; init; }

    public SettingsAnswer? Settings { get; init; }

    public DeviceAnswer? Device { get; init; }

    /// <summary>True when this holds what <paramref name="call"/> asked for and nothing else.</summary>
    public bool Fits(LinkCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return Request is not null == call.Request is not null
            && Settings is not null == call.Settings is not null
            && Device is not null == call.Device is not null
            && State is not null == (call.Request is null && call.Settings is null && call.Device is null);
    }
}

/// <summary>The worker gave no answer: <see cref="Code"/> is one of <see cref="LinkErrors.All"/>.</summary>
internal sealed class WorkerLinkException : Exception
{
    public WorkerLinkException(string code)
        : base(code)
    {
        Code = code;
    }

    public string Code { get; }
}

/// <summary>The fixed codes of a call without an answer.</summary>
internal static class LinkErrors
{
    /// <summary>No worker is connected; nothing was sent.</summary>
    public const string NotRunning = "worker_not_running";

    /// <summary>A tap, a settings change or a device's registration was sent, and no answer came. It may have been
    /// carried out.</summary>
    public const string NoAnswer = "worker_no_answer";

    public static readonly string[] All = [NotRunning, NoAnswer];
}
