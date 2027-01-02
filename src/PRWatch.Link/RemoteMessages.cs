namespace PRWatch.Link;

/// <summary>The fixed values of the connection between a worker and a page server on another machine
/// (<c>docs/remote-worker.md</c>). Messages in the order they are sent: <see cref="RemoteChallenge"/>,
/// <see cref="RemoteProof"/>, then <see cref="RemoteNews"/> from the page server and <see cref="RemoteReply"/> from the
/// worker. Once a <see cref="RemotePurposes.Work"/> connection is accepted, it carries the same calls as the connection
/// on one Mac.</summary>
internal static class RemoteProtocol
{
    /// <summary>The page server's route. It is outside <c>/api/</c>, where RoomKit asks for the page's token.</summary>
    public const string Route = "/worker";

    /// <summary>The largest message of the handshake and of a pairing.</summary>
    public const int MaxMessageBytes = 4 * 1024;

    public const int ChallengeBytes = 32;

    /// <summary>Both ends ping after this time, and give up <see cref="PingTimeout"/> after a ping without an
    /// answer.</summary>
    public static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(15);

    public static readonly TimeSpan PingTimeout = TimeSpan.FromSeconds(15);
}

/// <summary>What a worker connects for. It is part of what the worker signs.</summary>
internal static class RemotePurposes
{
    public const string Work = "work";

    public const string Pair = "pair";

    public const string Confirm = "confirm";

    public static readonly string[] All = [Work, Pair, Confirm];
}

/// <summary>The page server's first message: random bytes in base64, new for each connection.</summary>
internal sealed record RemoteChallenge
{
    public required string Challenge { get; init; }
}

/// <summary>The worker's answer: its public key and its signature of <see cref="RemoteKeys.Text"/>, both in
/// base64.</summary>
internal sealed record RemoteProof
{
    public required string Purpose { get; init; }

    public required string Key { get; init; }

    public required string Name { get; init; }

    public required string Signature { get; init; }
}

/// <summary>What the page server says after the proof: one of <see cref="RemoteStates"/> with its parts.</summary>
internal sealed record RemoteNews
{
    public required string State { get; init; }

    /// <summary>The pairing code, with <see cref="RemoteStates.Code"/> and <see cref="RemoteStates.Confirm"/>.</summary>
    public string? Code { get; init; }

    /// <summary>The name of the worker that waits, with <see cref="RemoteStates.Confirm"/>.</summary>
    public string? Name { get; init; }

    /// <summary>One of <see cref="RemoteErrors"/>, with <see cref="RemoteStates.Refused"/>.</summary>
    public string? Error { get; init; }
}

/// <summary>The states of <see cref="RemoteNews"/>.</summary>
internal static class RemoteStates
{
    /// <summary>A work connection: the calls start now.</summary>
    public const string Accepted = "accepted";

    /// <summary>A pairing began, with its code.</summary>
    public const string Code = "code";

    /// <summary>The pairing waits for a worker that is paired already.</summary>
    public const string Waiting = "waiting";

    /// <summary>The waiting pairing, for the worker that may confirm it.</summary>
    public const string Confirm = "confirm";

    /// <summary>The pairing succeeded, or its confirmation counted.</summary>
    public const string Paired = "paired";

    public const string Refused = "refused";
}

/// <summary>The user's answer to a shown code, with that code, so that it never counts for another pairing.</summary>
internal sealed record RemoteReply
{
    public required string Code { get; init; }

    public required bool Yes { get; init; }
}

/// <summary>The fixed codes of a refusal on <c>/worker</c>, before or after the connection opened.</summary>
internal static class RemoteErrors
{
    /// <summary>The proof is missing, late or wrong.</summary>
    public const string BadProof = "bad_proof";

    /// <summary>The key isn't one of a paired worker.</summary>
    public const string UnknownKey = "unknown_key";

    /// <summary>The page server can't read its list of paired workers.</summary>
    public const string WorkersUnknown = "workers_unknown";

    /// <summary>Another key is paired under this name.</summary>
    public const string NameTaken = "name_taken";

    /// <summary>As many workers are paired as may be.</summary>
    public const string TooManyWorkers = "too_many_workers";

    /// <summary>Another pairing runs.</summary>
    public const string PairingBusy = "pairing_busy";

    /// <summary>There is no pairing that waits for a confirmation.</summary>
    public const string NoPairing = "no_pairing";

    /// <summary>The code is used, declined, not the shown one, or its connection ended.</summary>
    public const string CodeEnded = "code_ended";

    /// <summary>The code ran out: 3 minutes without an answer or 10 minutes in total.</summary>
    public const string CodeExpired = "code_expired";

    /// <summary>The page server couldn't save the paired worker.</summary>
    public const string NotSaved = "not_saved";

    /// <summary>Too many connections wait to be accepted.</summary>
    public const string TooMany = "too_many";

    public static readonly string[] All =
        [BadProof, UnknownKey, WorkersUnknown, NameTaken, TooManyWorkers, PairingBusy, NoPairing, CodeEnded, CodeExpired,
            NotSaved, TooMany];
}
