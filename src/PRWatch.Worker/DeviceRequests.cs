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

/// <summary>The worker's part of registering a device: it makes the challenge, checks the new passkey and leaves
/// <c>device-request.json</c> for the command <see cref="DevicesCommand"/>. It never writes <c>devices.json</c>. The
/// page's address comes from this machine's own setup alone: <c>page-address.json</c>, or without that entry the worker's
/// start arguments. It logs nothing.</summary>
internal sealed class DeviceRequests
{
    private readonly object gate = new();

    private readonly DeviceFiles files;

    private readonly RemoteFiles pageFiles;

    private readonly PageAddress? ownAddress;

    private readonly string machineName;

    private readonly TimeProvider time;

    private readonly DeviceRandom random;

    /// <summary>The newest challenge, until any registration uses it up.</summary>
    private (byte[] Bytes, DateTimeOffset At)? open;

    public DeviceRequests(string folder, PageAddress? ownAddress, string machineName, TimeProvider time,
        DeviceRandom random)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(machineName);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(random);
        files = new DeviceFiles(folder, time);
        pageFiles = new RemoteFiles(folder);
        this.ownAddress = ownAddress;
        this.machineName = RemoteForms.DefaultName(machineName);
        this.time = time;
        this.random = random;
    }

    /// <summary>The address of the page server on this machine from the worker's start arguments <c>--TailnetHost</c> and
    /// <c>--TailnetPort</c>, or <c>null</c>.</summary>
    public static PageAddress? OwnAddress(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration["TailnetHost"] is not { Length: > 0 } host)
        {
            return null;
        }

        string? port = configuration["TailnetPort"];
        return PageAddress.Read(string.IsNullOrEmpty(port) ? "https://" + host : "https://" + host + ":" + port);
    }

    /// <summary>What the page shows of this machine.</summary>
    public DeviceState State()
    {
        string? address = Page().Address?.Text;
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
                _ => Refused(DeviceErrors.Invalid),
            };
        }
    }

    private DeviceAnswer Start()
    {
        (PageAddress? address, string machine) = Page();
        if (address is null)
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
                Machine = machine,
                Registered = [.. devices.Select(device => device.CredentialId)],
            },
        };
    }

    /// <summary>Checks the passkey and writes the request. The challenge is used up first, whatever the outcome.</summary>
    private DeviceAnswer Register(byte[] body)
    {
        (byte[] Bytes, DateTimeOffset At)? used = open;
        open = null;
        if (body.Length > DeviceCommand.MaxBodyBytes || Read(body) is not { } registration)
        {
            return Refused(DeviceErrors.Invalid);
        }

        if (Page().Address is not { } address)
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

    /// <summary>The page's address and this machine's name there, read at each call.</summary>
    private (PageAddress? Address, string Machine) Page()
    {
        PageTarget target = pageFiles.ReadTarget();
        return target.IsSet
            ? (target.Address, target.Name.Length > 0 ? target.Name : machineName)
            : (ownAddress, machineName);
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
