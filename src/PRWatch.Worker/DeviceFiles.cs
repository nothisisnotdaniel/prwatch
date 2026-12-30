using System.Text.Json;
using PRWatch.Link;

namespace PRWatch;

/// <summary>A device whose passkey this machine trusts, as <c>devices.json</c> holds it.</summary>
internal sealed record Device
{
    public required string Name { get; init; }

    public required string CredentialId { get; init; }

    public required string PublicKey { get; init; }

    /// <summary>The page's address it was registered for; it counts for no other one.</summary>
    public required string Address { get; init; }

    public required DateTimeOffset RegisteredAt { get; init; }
}

/// <summary>A checked passkey that waits for the yes on this machine, as <c>device-request.json</c> holds it.</summary>
internal sealed record DeviceRequest
{
    public required string Name { get; init; }

    public required string CredentialId { get; init; }

    public required string PublicKey { get; init; }

    public required string Address { get; init; }

    public required string Challenge { get; init; }

    /// <summary>When the challenge was made; <see cref="PasskeyRules.Lifetime"/> runs from here.</summary>
    public required DateTimeOffset ChallengedAt { get; init; }

    public DateTimeOffset ExpiresAt()
    {
        return ChallengedAt + PasskeyRules.Lifetime;
    }

    /// <summary>True from the challenge until its end; false when the clock was set back before the challenge.</summary>
    public bool IsOpen(DateTimeOffset now)
    {
        return now >= ChallengedAt && now - ChallengedAt < PasskeyRules.Lifetime;
    }

    public string Code()
    {
        return PasskeyRules.Code(Address, Challenge, CredentialId, PublicKey, Name);
    }
}

/// <summary>The two files of the registered devices in the data folder, read and written through
/// <see cref="PrivateFolder"/> only: <c>devices.json</c>, which only the command <c>devices</c> writes, and
/// <c>device-request.json</c>, which the worker leaves for it.</summary>
internal sealed class DeviceFiles
{
    public const string ListFileName = "devices.json";

    public const string RequestFileName = "device-request.json";

    public const string LockFileName = ".prwatch-devices.lock";

    public const int MaxDevices = 20;

    private const int MaxListBytes = 64 * 1024;

    private const int MaxRequestBytes = 16 * 1024;

    private readonly string folder;

    private readonly TimeProvider time;

    public DeviceFiles(string folder, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        this.folder = folder;
        this.time = time;
    }

    /// <summary>The lock that every change of the two files holds, or <c>null</c> when it can't be had.</summary>
    public SettingsLock? Lock()
    {
        return SettingsLock.Take(folder, time, LockFileName);
    }

    /// <summary>The registered devices, none without a file; <c>null</c> when the file (or its folder) can't be used or
    /// anything in it isn't valid.</summary>
    public IReadOnlyList<Device>? ReadList()
    {
        PrivateEntry entry = PrivateFolder.Read(folder, ListFileName, MaxListBytes, out byte[] bytes);
        if (entry != PrivateEntry.Read)
        {
            return entry == PrivateEntry.Missing ? [] : null;
        }

        try
        {
            IReadOnlyList<Device> devices = LinkJson.Read<Content>(bytes).Devices;
            return IsValid(devices) ? devices : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the list. It would replace even a link, so only after <see cref="ReadList"/> gave one under the
    /// same lock.</summary>
    public bool SaveList(IReadOnlyList<Device> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        return PrivateFolder.Replace(folder, ListFileName, LinkJson.Write(new Content { Devices = devices }));
    }

    /// <summary>The waiting request, expired or not; <c>null</c> without one that can be used.</summary>
    public DeviceRequest? ReadRequest()
    {
        if (PrivateFolder.Read(folder, RequestFileName, MaxRequestBytes, out byte[] bytes) != PrivateEntry.Read)
        {
            return null;
        }

        try
        {
            DeviceRequest request = LinkJson.Read<DeviceRequest>(bytes);
            return IsValid(request.Name, request.CredentialId, request.PublicKey, request.Address)
                && PasskeyRules.Bytes(request.Challenge) is { Length: RemoteProtocol.ChallengeBytes }
                ? request
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool SaveRequest(DeviceRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PrivateFolder.Replace(folder, RequestFileName, LinkJson.Write(request));
    }

    public bool RemoveRequest()
    {
        return PrivateFolder.Delete(folder, RequestFileName);
    }

    /// <summary>Why a device with this name and passkey can't join <paramref name="devices"/>, or <c>null</c>.</summary>
    public static string? Refusal(IReadOnlyList<Device> devices, string name, string credentialId)
    {
        ArgumentNullException.ThrowIfNull(devices);
        if (devices.Any(device => device.CredentialId == credentialId))
        {
            return DeviceErrors.AlreadyRegistered;
        }

        if (devices.Any(device => IsNamed(device, name)))
        {
            return DeviceErrors.NameTaken;
        }

        return devices.Count >= MaxDevices ? DeviceErrors.TooMany : null;
    }

    public static bool IsNamed(Device device, string name)
    {
        ArgumentNullException.ThrowIfNull(device);
        return string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValid(IReadOnlyList<Device> devices)
    {
        return devices.Count <= MaxDevices
            && devices.All(device => device is not null
                && IsValid(device.Name, device.CredentialId, device.PublicKey, device.Address))
            && devices.DistinctBy(device => device.Name, StringComparer.OrdinalIgnoreCase).Count() == devices.Count
            && devices.DistinctBy(device => device.CredentialId, StringComparer.Ordinal).Count() == devices.Count;
    }

    private static bool IsValid(string name, string credentialId, string publicKey, string address)
    {
        return RemoteForms.IsName(name)
            && PasskeyRules.IsCredentialId(credentialId)
            && RemoteKeys.IsPublic(publicKey)
            && PageAddress.Read(address)?.Text == address;
    }

    private sealed record Content
    {
        public required IReadOnlyList<Device> Devices { get; init; }
    }
}
