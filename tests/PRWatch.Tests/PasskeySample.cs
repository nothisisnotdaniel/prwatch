using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>What a device answers to <c>navigator.credentials.create</c> and <c>get</c>, with a real P-256 key. A test
/// changes one part before <see cref="Body"/>, or by a parameter of <see cref="FaceId"/>.</summary>
internal sealed class PasskeySample
{
    public const string Host = "mac.example.ts.net";

    public const string Address = "https://mac.example.ts.net:8443";

    private readonly string publicKey;

    private readonly ECParameters secret;

    public PasskeySample(string challenge, string name = "iPhone")
    {
        using ECDsa key = RemoteKeys.Create();
        publicKey = RemoteKeys.PublicText(key);
        secret = key.ExportParameters(includePrivateParameters: true);
        Name = name;
        Client = new JsonObject
        {
            ["type"] = "webauthn.create",
            ["challenge"] = challenge,
            ["origin"] = Address,
            ["crossOrigin"] = false,
        };
    }

    public string Name { get; set; }

    public byte[] CredentialId { get; set; } = RandomNumberGenerator.GetBytes(20);

    public JsonObject Client { get; }

    public string RpId { get; set; } = Host;

    /// <summary>User present, user verified, both backup flags (a synced passkey) and the credential.</summary>
    public byte Flags { get; set; } = 0x5D;

    public string PublicKey => publicKey;

    /// <summary>The body of <c>POST /api/devices/register</c>.</summary>
    public JsonObject Body()
    {
        return new JsonObject
        {
            ["name"] = Name,
            ["credentialId"] = PasskeyRules.Text(CredentialId),
            ["publicKey"] = publicKey,
            ["algorithm"] = -7,
            ["authenticatorData"] = PasskeyRules.Text(Data()),
            ["clientDataJson"] = PasskeyRules.Text(Encoding.UTF8.GetBytes(Client.ToJsonString())),
        };
    }

    public DeviceRegistration Registration()
    {
        return JsonSerializer.Deserialize<DeviceRegistration>(Body(), PrWatchJson.Options)!;
    }

    /// <summary>The <c>faceId</c> of a tap: a good signature of <paramref name="tapHash"/>, as a synced passkey makes it
    /// (counter 0, both backup flags), but for what a test changes.</summary>
    public JsonObject FaceId(string challenge, byte[] tapHash, byte flags = 0x1D, string host = Host,
        Action<JsonObject>? change = null)
    {
        JsonObject client = new()
        {
            ["type"] = "webauthn.get",
            ["challenge"] = PasskeyRules.Text(tapHash),
            ["origin"] = Address,
            ["crossOrigin"] = false,
        };
        change?.Invoke(client);
        byte[] signedClient = Encoding.UTF8.GetBytes(client.ToJsonString());
        byte[] data = [.. SHA256.HashData(Encoding.ASCII.GetBytes(host)), flags, 0, 0, 0, 0];
        using ECDsa key = ECDsa.Create(secret);
        return new JsonObject
        {
            ["challenge"] = challenge,
            ["credentialId"] = PasskeyRules.Text(CredentialId),
            ["authenticatorData"] = PasskeyRules.Text(data),
            ["clientDataJson"] = PasskeyRules.Text(signedClient),
            ["signature"] = PasskeyRules.Text(key.SignData([.. data, .. SHA256.HashData(signedClient)],
                HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)),
        };
    }

    /// <summary>The device as the machine stores it.</summary>
    public Device Device(DateTimeOffset at, string address = Address)
    {
        return new Device
        {
            Name = Name,
            CredentialId = PasskeyRules.Text(CredentialId),
            PublicKey = publicKey,
            Address = address,
            RegisteredAt = at,
        };
    }

    /// <summary>The request that waits for the command.</summary>
    public DeviceRequest Request(DateTimeOffset at)
    {
        return new DeviceRequest
        {
            Name = Name,
            CredentialId = PasskeyRules.Text(CredentialId),
            PublicKey = publicKey,
            Address = Address,
            Challenge = (string)Client["challenge"]!,
            ChallengedAt = at,
        };
    }

    /// <summary>authenticatorData with counter 0; the key after the ID isn't read, so any bytes stand for it.</summary>
    private byte[] Data()
    {
        byte[] head = new byte[55];
        SHA256.HashData(Encoding.ASCII.GetBytes(RpId)).CopyTo(head, 0);
        head[32] = Flags;
        BinaryPrimitives.WriteUInt16BigEndian(head.AsSpan(53), (ushort)CredentialId.Length);
        return [.. head, .. CredentialId, .. new byte[77]];
    }
}
