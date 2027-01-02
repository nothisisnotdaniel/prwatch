namespace PRWatch.Link;

/// <summary>One step of registering a device for Face ID, or the question for a tap's challenge, on its way to the
/// worker. The body's bytes are as the client sent them, so the worker alone judges them. No step trusts or removes a
/// device: only the command <c>devices</c> on the worker's machine does.</summary>
internal sealed record DeviceCommand
{
    /// <summary>The largest body; the page sends none above it and the worker refuses one.</summary>
    public const int MaxBodyBytes = 8 * 1024;

    /// <summary>Asks for a new challenge; the body is empty.</summary>
    public const string Start = "start";

    /// <summary>Hands on the new passkey, a <see cref="DeviceRegistration"/>.</summary>
    public const string Register = "register";

    /// <summary>Asks for a challenge that one tap signs; the body is empty.</summary>
    public const string Tap = "tap";

    public required string Action { get; init; }

    public required byte[] Body { get; init; }
}

/// <summary>The worker's answer to a <see cref="DeviceCommand"/>: a challenge, the end of the request it wrote, or a
/// fixed error code.</summary>
internal sealed record DeviceAnswer
{
    public DeviceChallenge? Challenge { get; init; }

    public TapChallenge? Tap { get; init; }

    /// <summary>When the request that waits for the command on the machine ends.</summary>
    public DateTimeOffset? RequestExpiresAt { get; init; }

    /// <summary>One of <see cref="DeviceErrors.All"/>, or <c>null</c>.</summary>
    public string? Error { get; init; }
}

/// <summary>What the page needs to make a passkey for one machine.</summary>
internal sealed record DeviceChallenge
{
    /// <summary>The random bytes in base64url.</summary>
    public required string Challenge { get; init; }

    /// <summary>The page's address as the machine's own setup has it.</summary>
    public required string Address { get; init; }

    /// <summary>The host of <see cref="Address"/>, which the passkey belongs to.</summary>
    public required string Host { get; init; }

    /// <summary>The machine's name, for the passkey's name.</summary>
    public required string Machine { get; init; }

    /// <summary>The credential IDs that are registered on the machine already, in base64url.</summary>
    public required IReadOnlyList<string> Registered { get; init; }
}

/// <summary>What the page needs to have one tap signed.</summary>
internal sealed record TapChallenge
{
    /// <summary>The random bytes in base64url.</summary>
    public required string Challenge { get; init; }

    /// <summary>The page's address as the machine's own setup has it.</summary>
    public required string Address { get; init; }

    /// <summary>The machine's <c>machine-id</c>, a line of the signed text.</summary>
    public required Guid Machine { get; init; }

    /// <summary>The credential IDs of the devices registered for <see cref="Address"/>, in base64url.</summary>
    public required IReadOnlyList<string> Credentials { get; init; }
}

/// <summary>A tap's signature, <c>faceId</c> in its body: what the device answered to
/// <c>navigator.credentials.get</c>. All of it is base64url.</summary>
internal sealed record TapFaceId
{
    /// <summary>The <see cref="TapChallenge.Challenge"/> that the signed text ends with.</summary>
    public required string Challenge { get; init; }

    public required string CredentialId { get; init; }

    public required string AuthenticatorData { get; init; }

    public required string ClientDataJson { get; init; }

    /// <summary>ECDSA in the DER form.</summary>
    public required string Signature { get; init; }
}

/// <summary>A new passkey as the page hands it on. Bytes are base64url, but for the public key.</summary>
internal sealed record DeviceRegistration
{
    /// <summary>The device's name (<see cref="RemoteForms.IsName"/>).</summary>
    public required string Name { get; init; }

    public required string CredentialId { get; init; }

    /// <summary>The public key as SPKI in base64 (<see cref="RemoteKeys.PublicText"/>).</summary>
    public required string PublicKey { get; init; }

    /// <summary>The COSE number of the key's algorithm.</summary>
    public required int Algorithm { get; init; }

    public required string AuthenticatorData { get; init; }

    public required string ClientDataJson { get; init; }
}

/// <summary>What a machine says about its registered devices; no key and no credential ID.</summary>
internal sealed record DeviceState
{
    /// <summary>The page's address as the machine's own setup has it, or <c>null</c>.</summary>
    public string? Address { get; init; }

    /// <summary>True when the machine's list can't be read; <see cref="Devices"/> is then empty.</summary>
    public required bool Unreadable { get; init; }

    public required IReadOnlyList<DeviceInfo> Devices { get; init; }

    /// <summary>When the request that waits for the command on the machine ends; <c>null</c> without one.</summary>
    public DateTimeOffset? RequestExpiresAt { get; init; }
}

/// <summary>One registered device for the page.</summary>
internal sealed record DeviceInfo
{
    public required string Name { get; init; }

    public required DateTimeOffset RegisteredAt { get; init; }

    /// <summary>True when it was registered for <see cref="DeviceState.Address"/>. Any other one doesn't
    /// count.</summary>
    public required bool Current { get; init; }
}

/// <summary>The fixed codes of a refused <see cref="DeviceCommand"/>.</summary>
internal static class DeviceErrors
{
    public const string NotOnWindows = RequestErrors.NotOnWindows;

    /// <summary>The machine's own setup has no address for the page.</summary>
    public const string NoAddress = RequestErrors.NoAddress;

    /// <summary>The body or one of the passkey's checks is wrong.</summary>
    public const string Invalid = "invalid_registration";

    /// <summary>The challenge isn't the newest one, was used or is too old.</summary>
    public const string ChallengeExpired = "challenge_expired";

    public const string NameTaken = "name_taken";

    /// <summary>The passkey itself is registered on the machine already.</summary>
    public const string AlreadyRegistered = "already_registered";

    public const string TooMany = "too_many_devices";

    /// <summary>The machine's list of devices can't be read, so nothing is registered.</summary>
    public const string Unreadable = RequestErrors.DevicesUnreadable;

    public const string SaveFailed = "save_failed";

    /// <summary>For a tap's challenge: no device is registered for the page's address.</summary>
    public const string NoDevice = RequestErrors.NoDevice;

    /// <summary>For a tap's challenge: the machine's <c>machine-id</c> can't be used.</summary>
    public const string MachineIdUnusable = RequestErrors.MachineIdUnusable;

    public static readonly string[] All =
    [
        NotOnWindows, NoAddress, Invalid, ChallengeExpired, NameTaken, AlreadyRegistered, TooMany, Unreadable, SaveFailed,
        NoDevice, MachineIdUnusable,
    ];
}
