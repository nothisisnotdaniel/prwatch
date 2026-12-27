namespace PRWatch.Link;

/// <summary>A tap on its way to the worker: the action (one of <see cref="PrRules.Requests"/>) and the body's bytes as
/// the client sent them, so the worker alone judges them.</summary>
internal sealed record RequestCommand
{
    /// <summary>The largest body; the page sends none above it and the worker refuses one.</summary>
    public const int MaxBodyBytes = 1024;

    public required string Action { get; init; }

    public required byte[] Body { get; init; }
}

/// <summary>The worker's answer to a <see cref="RequestCommand"/>: the accepted request, or a fixed error
/// code.</summary>
internal sealed record RequestAnswer
{
    public PrRequest? Accepted { get; init; }

    /// <summary>One of <see cref="RequestErrors.All"/>, or <c>null</c> for an accepted request.</summary>
    public string? Error { get; init; }
}

/// <summary>The fixed codes of a refused <see cref="RequestCommand"/>.</summary>
internal static class RequestErrors
{
    public const string Invalid = "invalid_request";

    public const string RootNotReady = "root_not_ready";

    public const string UnknownPr = "unknown_pr";

    public const string Stale = "stale_request";

    public const string BaseRefused = "base_refused";

    public const string WriteFailed = "write_failed";

    public static readonly string[] All = [Invalid, RootNotReady, UnknownPr, Stale, BaseRefused, WriteFailed];
}
