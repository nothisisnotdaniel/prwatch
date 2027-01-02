using System.Buffers.Binary;
using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PRWatch.Link;

/// <summary>The checks of a new passkey (WebAuthn, attestation <c>none</c>), the code that the page and the machine show
/// for it, and the checks of a tap or a settings change signed with one. Pure: it reads no file and no clock.</summary>
internal static class PasskeyRules
{
    /// <summary>ECDSA with P-256 and SHA-256, the only accepted algorithm.</summary>
    public const int Es256 = -7;

    /// <summary>How long a registration may take, from the challenge to the yes on the machine, and a tap or a settings
    /// change from its challenge to the worker.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    /// <summary>The first line of what the code is made from.</summary>
    private const string Context = "PRWatch device registration 1";

    /// <summary>The first line of the text that a tap's signature covers.</summary>
    private const string TapContext = "PRWatch tap 1";

    /// <summary>The first line of the text that a waiting tap's signature covers.</summary>
    private const string WaitingTapContext = "PRWatch waiting tap 1";

    /// <summary>The first line of the text that a settings change's signature covers.</summary>
    private const string SettingsContext = "PRWatch settings 1";

    private const string CreateType = "webauthn.create";

    private const string AssertType = "webauthn.get";

    /// <summary>The longest credential ID that WebAuthn allows.</summary>
    private const int MaxCredentialBytes = 1023;

    // authenticatorData: SHA-256 of the host, flags, counter, authenticator's ID, length of the credential ID, that ID,
    // key.
    private const int FlagsAt = 32;

    /// <summary>The hash, the flags and the counter: all that the data of a signature must hold.</summary>
    private const int MinDataBytes = 37;

    private const int CredentialLengthAt = 53;

    private const int CredentialAt = 55;

    private const byte UserPresent = 0x01;

    private const byte UserVerified = 0x04;

    private const byte HasCredential = 0x40;

    private const byte VerifiedFlags = UserPresent | UserVerified;

    private static readonly JsonDocumentOptions NoDuplicates = new() { AllowDuplicateProperties = false };

    /// <summary><c>null</c> when <paramref name="registration"/> is a passkey made for <paramref name="challenge"/> at
    /// <paramref name="address"/> by a verified user, else <see cref="DeviceErrors.ChallengeExpired"/> for another
    /// challenge or <see cref="DeviceErrors.Invalid"/>.</summary>
    public static string? Refusal(DeviceRegistration registration, byte[] challenge, PageAddress address)
    {
        ArgumentNullException.ThrowIfNull(registration);
        ArgumentNullException.ThrowIfNull(challenge);
        ArgumentNullException.ThrowIfNull(address);
        if (!RemoteForms.IsName(registration.Name)
            || registration.Algorithm != Es256
            || !RemoteKeys.IsPublic(registration.PublicKey)
            || !IsCredentialId(registration.CredentialId)
            || Bytes(registration.AuthenticatorData) is not { } data
            || !IsFor(data, address.Host, Bytes(registration.CredentialId)!)
            || Bytes(registration.ClientDataJson) is not { } client)
        {
            return DeviceErrors.Invalid;
        }

        return ClientRefusal(client, CreateType, challenge, address);
    }

    /// <summary>SHA-256 of the text that stands for one tap: what is done to which pull request at which head, on which
    /// machine (<paramref name="machine"/>, its <c>machine-id</c>) and for which challenge. It is the challenge that the
    /// device signs. No part can hold a line break, so no two taps share a text. <c>app.js</c> has the same.</summary>
    public static byte[] TapHash(PrRequest request, Guid machine, string challenge)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(challenge);
        string action = request.Consent ? PrActions.Consent : request.Action;
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', TapContext, action, machine.ToString("D"),
            request.Root, request.Project, request.Number.ToString(CultureInfo.InvariantCulture), request.HeadSha,
            challenge)));
    }

    /// <summary>The same for a waiting tap, whose <c>tappedAt</c> and <c>id</c> stand in for the challenge that an
    /// absent worker can't give out. Its first line differs from a live tap's, so neither signature fits the other.
    /// <c>app.js</c> has the same.</summary>
    public static byte[] WaitingTapHash(PrRequest request, Guid machine, WaitingMark waiting)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(waiting);
        string action = request.Consent ? PrActions.Consent : request.Action;
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', WaitingTapContext, action,
            machine.ToString("D"), request.Root, request.Project,
            request.Number.ToString(CultureInfo.InvariantCulture), request.HeadSha,
            WaitingMark.TimeText(waiting.TappedAt), waiting.Id)));
    }

    /// <summary>SHA-256 of the text that stands for one settings change: the bytes of its JSON text
    /// (<paramref name="change"/>), as their own hash, on which machine and for which challenge. Its first line differs
    /// from a tap's, so neither signature fits the other. <c>app.js</c> has the same.</summary>
    public static byte[] SettingsHash(byte[] change, Guid machine, string challenge)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(challenge);
        return SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', SettingsContext, machine.ToString("D"),
            Convert.ToHexStringLower(SHA256.HashData(change)), challenge)));
    }

    /// <summary>True when <paramref name="faceId"/> is the signature of <paramref name="signedHash"/> (<see
    /// cref="TapHash"/>, <see cref="WaitingTapHash"/> or <see cref="SettingsHash"/>), made at <paramref
    /// name="address"/> by a verified user with the passkey of <paramref name="publicKey"/>. A counter of 0 and the
    /// backup flags are fine: synced passkeys have both.</summary>
    public static bool IsSigned(TapFaceId faceId, byte[] signedHash, PageAddress address, string publicKey)
    {
        ArgumentNullException.ThrowIfNull(faceId);
        ArgumentNullException.ThrowIfNull(signedHash);
        ArgumentNullException.ThrowIfNull(address);
        return Bytes(faceId.AuthenticatorData) is { Length: >= MinDataBytes } data
            && IsVerifiedAt(data, address.Host)
            && Bytes(faceId.ClientDataJson) is { } client
            && ClientRefusal(client, AssertType, signedHash, address) is null
            && Bytes(faceId.Signature) is { } signature
            && RemoteKeys.IsSignedByDevice(publicKey, signature, [.. data, .. SHA256.HashData(client)]);
    }

    /// <summary>True for a credential ID in the one base64url form of its bytes.</summary>
    public static bool IsCredentialId(string? text)
    {
        return Bytes(text) is { Length: > 0 and <= MaxCredentialBytes };
    }

    /// <summary>The bytes in base64url without padding; <c>null</c> for any other form.</summary>
    public static byte[]? Bytes(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return null;
        }

        try
        {
            byte[] bytes = Base64Url.DecodeFromChars(text);
            // One form only: no padding, no white space and no stray bits at the end.
            return Text(bytes) == text ? bytes : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    public static string Text(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return Base64Url.EncodeToString(bytes);
    }

    /// <summary>The 8 digits that the page and the machine each work out themselves. No part can hold a line break, so
    /// no two registrations share a text. <c>app.js</c> has the same.</summary>
    public static string Code(string address, string challenge, string credentialId, string publicKey, string name)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join('\n', Context, address, challenge, credentialId, publicKey, name)));
        // 48 bits, which a number of JavaScript holds exactly.
        ulong number = BinaryPrimitives.ReadUInt64BigEndian(hash) >> 16;
        return (number % 100_000_000).ToString("D8", CultureInfo.InvariantCulture);
    }

    private static bool IsFor(byte[] data, string host, byte[] credentialId)
    {
        return data.Length > CredentialAt + credentialId.Length
            && IsVerifiedAt(data, host)
            && (data[FlagsAt] & HasCredential) != 0
            && BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(CredentialLengthAt)) == credentialId.Length
            && data.AsSpan(CredentialAt, credentialId.Length).SequenceEqual(credentialId);
    }

    /// <summary>True for data of <paramref name="host"/> with a user who was present and verified.</summary>
    private static bool IsVerifiedAt(byte[] data, string host)
    {
        return data.AsSpan(0, FlagsAt).SequenceEqual(SHA256.HashData(Encoding.ASCII.GetBytes(host)))
            && (data[FlagsAt] & VerifiedFlags) == VerifiedFlags;
    }

    private static string? ClientRefusal(byte[] client, string type, byte[] challenge, PageAddress address)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(client, NoDuplicates);
            JsonElement root = document.RootElement;
            if (root.GetProperty("type").GetString() != type
                || root.GetProperty("origin").GetString() != address.Text
                || (root.TryGetProperty("crossOrigin", out JsonElement cross) && cross.ValueKind != JsonValueKind.False))
            {
                return DeviceErrors.Invalid;
            }

            return Bytes(root.GetProperty("challenge").GetString()) is { } signed
                && CryptographicOperations.FixedTimeEquals(signed, challenge)
                ? null
                : DeviceErrors.ChallengeExpired;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            // InvalidOperationException: another kind of value, or a text that is no valid UTF-16.
            return DeviceErrors.Invalid;
        }
    }
}
