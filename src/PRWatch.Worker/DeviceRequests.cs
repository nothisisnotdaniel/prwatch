using System.Security.Cryptography;
using System.Text.Json;
using PRWatch.Link;

namespace PRWatch;

/// <summary>Where the challenges come from; a test gives a fixed source.</summary>
internal sealed record DeviceRandom
{
    public static readonly DeviceRandom Secure = new()
    {
        Challenge = () => RandomNumberGenerator.GetBytes(RemoteProtocol.ChallengeBytes),
    };

    public required Func<byte[]> Challenge { get; init; }
}

/// <summary>The worker's part of registering a device, and through <see cref="Taps"/> of signing a tap: it makes the
/// challenge, checks the new passkey and leaves <c>device-request.json</c> for the command <see cref="DevicesCommand"/>.
/// It never writes <c>devices.json</c> or the page's address, which it takes from <see cref="DeviceFiles.ReadAddress"/>
/// alone, at each call. It logs nothing.</summary>
internal sealed class DeviceRequests
{
    private readonly object gate = new();

    private readonly DeviceFiles files;

    private readonly string machineName;

    private readonly TimeProvider time;

    private readonly DeviceRandom random;

    /// <summary>The newest challenge, until any registration uses it up.</summary>
    private (byte[] Bytes, DateTimeOffset At)? open;

    public DeviceRequests(string folder, string machineName, TimeProvider time, DeviceRandom random)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(machineName);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(random);
        files = new DeviceFiles(folder, time);
        this.machineName = RemoteForms.DefaultName(machineName);
        this.time = time;
        this.random = random;
        Taps = new TapChecks(folder, time, random);
    }

    /// <summary>The challenges and checks of signed taps, on the same files.</summary>
    public TapChecks Taps { get; }

    /// <summary>What the page shows of this machine.</summary>
    public DeviceState State()
    {
        string? address = files.ReadAddress().Address?.Text;
        IReadOnlyList<Device>? devices = files.ReadList();
        DeviceRequest? request = files.ReadRequest();
        return new DeviceState
        {
            Address = address,
            Unreadable = devices is null,
            Devices =
            [
                .. (devices ?? []).Select(device => new DeviceInfo
                {
                    Name = device.Name,
                    RegisteredAt = device.RegisteredAt,
                    Current = device.Address == address,
                }),
            ],
            RequestExpiresAt = request is not null && request.IsOpen(time.GetUtcNow()) ? request.ExpiresAt() : null,
        };
    }

    public DeviceAnswer Answer(DeviceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        lock (gate)
        {
            return command.Action switch
            {
                DeviceCommand.Start => Start(),
                DeviceCommand.Register => Register(command.Body),
                DeviceCommand.Tap => Taps.Open(),
                _ => Refused(DeviceErrors.Invalid),
            };
        }
    }

    private DeviceAnswer Start()
    {
        DeviceAddress page = files.ReadAddress();
        if (page.Address is not { } address)
        {
            return Refused(DeviceErrors.NoAddress);
        }

        if (files.ReadList() is not { } devices)
        {
            return Refused(DeviceErrors.Unreadable);
        }

        if (devices.Count >= DeviceFiles.MaxDevices)
        {
            return Refused(DeviceErrors.TooMany);
        }

        byte[] challenge = random.Challenge();
        open = (challenge, time.GetUtcNow());
        return new DeviceAnswer
        {
            Challenge = new DeviceChallenge
            {
                Challenge = PasskeyRules.Text(challenge),
                Address = address.Text,
                Host = address.Host,
                Machine = page.MachineName.Length > 0 ? page.MachineName : machineName,
                Registered = [.. devices.Select(device => device.CredentialId)],
            },
        };
    }

    /// <summary>Checks the passkey and writes the request. The challenge is used up first, whatever the
    /// outcome.</summary>
    private DeviceAnswer Register(byte[] body)
    {
        (byte[] Bytes, DateTimeOffset At)? used = open;
        open = null;
        if (body.Length > DeviceCommand.MaxBodyBytes || Read(body) is not { } registration)
        {
            return Refused(DeviceErrors.Invalid);
        }

        if (files.ReadAddress().Address is not { } address)
        {
            return Refused(DeviceErrors.NoAddress);
        }

        if (used is not { } challenge)
        {
            return Refused(DeviceErrors.ChallengeExpired);
        }

        DeviceRequest request = new()
        {
            Name = registration.Name,
            CredentialId = registration.CredentialId,
            PublicKey = registration.PublicKey,
            Address = address.Text,
            Challenge = PasskeyRules.Text(challenge.Bytes),
            ChallengedAt = challenge.At,
        };
        string? refusal = request.IsOpen(time.GetUtcNow())
            ? PasskeyRules.Refusal(registration, challenge.Bytes, address)
            : DeviceErrors.ChallengeExpired;
        if (refusal is not null)
        {
            return Refused(refusal);
        }

        // The command compares and removes a request under the same lock, so it never removes a newer one.
        using SettingsLock? held = files.Lock();
        if (held is null)
        {
            return Refused(DeviceErrors.SaveFailed);
        }

        // The command deletes a waiting request and changes the address under this lock: no request for the old address
        // may follow.
        if (files.ReadAddress().Address is not { } current)
        {
            return Refused(DeviceErrors.NoAddress);
        }

        if (current != address)
        {
            return Refused(DeviceErrors.Invalid);
        }

        if (files.ReadList() is not { } devices)
        {
            return Refused(DeviceErrors.Unreadable);
        }

        refusal = DeviceFiles.Refusal(devices, request.Name, request.CredentialId);
        if (refusal is not null)
        {
            return Refused(refusal);
        }

        return files.SaveRequest(request)
            ? new DeviceAnswer { RequestExpiresAt = request.ExpiresAt() }
            : Refused(DeviceErrors.SaveFailed);
    }

    private static DeviceRegistration? Read(byte[] body)
    {
        try
        {
            return LinkJson.Read<DeviceRegistration>(body);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static DeviceAnswer Refused(string code)
    {
        return new DeviceAnswer { Error = code };
    }
}
