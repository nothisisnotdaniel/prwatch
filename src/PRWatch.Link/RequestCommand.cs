namespace PRWatch.Link;

/// <summary>A tap on its way to the worker: the action (one of <see cref="PrRules.Requests"/>) and the body's bytes as
/// the client sent them, so the worker alone judges them.</summary>
internal sealed record RequestCommand
{
    /// <summary>The largest body; the page sends none above it and the worker refuses one. A signature with the longest
    /// credential ID and host name fits.</summary>
    public const int MaxBodyBytes = 4096;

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

    /// <summary>The machine's list of devices can't be read, so no signature can be checked.</summary>
    public const string DevicesUnreadable = "devices_unreadable";

    /// <summary>The machine's own setup has no address for the page.</summary>
    public const string NoAddress = "no_address";

    /// <summary>No device is registered for the page's address.</summary>
    public const string NoDevice = "face_id_no_device";

    /// <summary>The machine's <c>machine-id</c> can't be read or made.</summary>
    public const string MachineIdUnusable = "machine_id_unusable";

    /// <summary>The tap needs a signature and has none.</summary>
    public const string FaceIdRequired = "face_id_required";

    /// <summary>The signature's challenge is unknown, used or too old.</summary>
    public const string FaceIdExpired = "face_id_expired";

    /// <summary>Anything else about the signature is wrong.</summary>
    public const string FaceIdRefused = "face_id_refused";

    /// <summary>The signing key or its folder belongs to another account, or others may open it.</summary>
    public const string KeyNotPrivate = "key_not_private";

    /// <summary>The signing key or its folder is there but is a link, the wrong kind or holds no key.</summary>
    public const string KeyInvalid = "key_invalid";

    /// <summary>The worker runs on Windows, where reviews and actions aren't built yet.</summary>
    public const string NotOnWindows = "not_on_windows";

    public static readonly string[] All =
    [
        Invalid, RootNotReady, UnknownPr, Stale, BaseRefused, WriteFailed, DevicesUnreadable, NoAddress, NoDevice,
        MachineIdUnusable, FaceIdRequired, FaceIdExpired, FaceIdRefused, KeyNotPrivate, KeyInvalid, NotOnWindows,
    ];
}
