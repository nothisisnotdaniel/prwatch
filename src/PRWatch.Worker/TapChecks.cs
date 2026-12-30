using PRWatch.Link;

namespace PRWatch;

/// <summary>The worker's part of a tap signed with Face ID: it gives out the challenges and judges the signatures, with
/// the devices, the address and the machine's GUID read from its own files at each call. The open challenges are in
/// memory only, so none outlives the worker. It logs nothing.</summary>
internal sealed class TapChecks
{
    /// <summary>The most open challenges; above it the oldest goes.</summary>
    public const int MaxOpen = 64;

    private readonly object gate = new();

    private readonly string folder;

    private readonly DeviceFiles files;

    private readonly TimeProvider time;

    private readonly DeviceRandom random;

    /// <summary>The open challenges in base64url, the oldest first.</summary>
    private readonly List<(string Text, DateTimeOffset At)> open = [];

    public TapChecks(string folder, TimeProvider time, DeviceRandom random)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(random);
        this.folder = folder;
        this.time = time;
        this.random = random;
        files = new DeviceFiles(folder, time);
    }

    /// <summary>True when a tap from this machine's own page needs a signature.</summary>
    public bool IsNeeded()
    {
        return files.NeedsFaceId();
    }

    /// <summary>A new challenge for one tap, or why no tap can be signed now.</summary>
    public DeviceAnswer Open()
    {
        if (Find(out Setup setup) is { } refusal)
        {
            return new DeviceAnswer { Error = refusal };
        }

        string challenge = PasskeyRules.Text(random.Challenge());
        lock (gate)
        {
            DateTimeOffset now = time.GetUtcNow();
            open.RemoveAll(item => !IsOpen(item.At, now));
            if (open.Count >= MaxOpen)
            {
                open.RemoveAt(0);
            }

            open.Add((challenge, now));
        }

        return new DeviceAnswer
        {
            Tap = new TapChallenge
            {
                Challenge = challenge,
                Address = setup.Address.Text,
                Machine = setup.Machine,
                Credentials = [.. setup.Devices.Select(device => device.CredentialId)],
            },
        };
    }

    /// <summary>Why <paramref name="request"/> may not be carried out, one of <see cref="RequestErrors.All"/>, or
    /// <c>null</c>. A signature is needed for every tap that isn't proven local, and for a local one once a device was
    /// registered; one that is there is always checked. Its challenge is used up first, whatever the outcome.</summary>
    public string? Refusal(PrRequest request, TapFaceId? faceId, TapOrigin origin)
    {
        ArgumentNullException.ThrowIfNull(request);
        bool isFresh = faceId is not null && Take(faceId.Challenge);
        files.KeepFaceId();
        if (faceId is null && origin == TapOrigin.Local && !files.NeedsFaceId())
        {
            return null;
        }

        if (Find(out Setup setup) is { } refusal)
        {
            return refusal;
        }

        if (faceId is null)
        {
            return RequestErrors.FaceIdRequired;
        }

        if (!isFresh)
        {
            return RequestErrors.FaceIdExpired;
        }

        Device? device = setup.Devices.FirstOrDefault(item => item.CredentialId == faceId.CredentialId);
        byte[] tapHash = PasskeyRules.TapHash(request, setup.Machine, faceId.Challenge);
        return device is not null && PasskeyRules.IsSigned(faceId, tapHash, setup.Address, device.PublicKey)
            ? null
            : RequestErrors.FaceIdRefused;
    }

    /// <summary>Ends the challenge; true when it was open and not too old.</summary>
    private bool Take(string challenge)
    {
        lock (gate)
        {
            int index = open.FindIndex(item => item.Text == challenge);
            if (index < 0)
            {
                return false;
            }

            DateTimeOffset at = open[index].At;
            open.RemoveAt(index);
            return IsOpen(at, time.GetUtcNow());
        }
    }

    /// <summary>False also when the clock was set back before the challenge.</summary>
    private static bool IsOpen(DateTimeOffset at, DateTimeOffset now)
    {
        return now >= at && now - at < PasskeyRules.Lifetime;
    }

    /// <summary>What a signature is checked against, or the first reason why there is none.</summary>
    private string? Find(out Setup setup)
    {
        setup = null!;
        if (files.ReadList() is not { } devices)
        {
            return RequestErrors.DevicesUnreadable;
        }

        if (files.ReadAddress().Address is not { } address)
        {
            return RequestErrors.NoAddress;
        }

        Device[] current = [.. devices.Where(device => device.Address == address.Text)];
        if (current.Length == 0)
        {
            return RequestErrors.NoDevice;
        }

        if (MachineId.ReadOrMake(folder) is not { } machine)
        {
            return RequestErrors.MachineIdUnusable;
        }

        setup = new Setup(address, current, machine);
        return null;
    }

    private sealed record Setup(PageAddress Address, IReadOnlyList<Device> Devices, Guid Machine);
}
