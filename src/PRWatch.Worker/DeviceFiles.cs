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

    /// <summary>True from the challenge until its end; false when the clock was set back before the
    /// challenge.</summary>
    public bool IsOpen(DateTimeOffset now)
    {
        return now >= ChallengedAt && now - ChallengedAt < PasskeyRules.Lifetime;
    }

    public string Code()
    {
        return PasskeyRules.Code(Address, Challenge, CredentialId, PublicKey, Name);
    }
}

/// <summary>The page's address for Face ID as this machine's data folder says it now.</summary>
internal sealed record DeviceAddress
{
    /// <summary><c>null</c> when none is set or the file that counts can't be used.</summary>
    public PageAddress? Address { get; init; }

    /// <summary>The file that counts can't be used.</summary>
    public bool Unusable { get; init; }

    /// <summary>The machine is connected to a page server elsewhere: <c>page-address.json</c> counts.</summary>
    public bool Elsewhere { get; init; }

    /// <summary>The name this worker paired with, with an <see cref="Elsewhere"/> address only.</summary>
    public string MachineName { get; init; } = "";
}

/// <summary>The files for Face ID in the data folder, read and written through <see cref="PrivateFolder"/> only:
/// <c>devices.json</c> and <c>face-id-address.json</c>, which only the command <c>devices</c> writes,
/// <c>device-request.json</c>, which the worker leaves for it, and the marker <c>face-id-required.json</c>, which both
/// make and nothing deletes.</summary>
internal sealed class DeviceFiles
{
    public const string ListFileName = "devices.json";

    public const string RequestFileName = "device-request.json";

    /// <summary>The page's address, for Face ID only: it never changes where the worker connects to.</summary>
    public const string AddressFileName = "face-id-address.json";

    /// <summary>Says that a device was registered once, so that a tap needs Face ID also after <c>devices.json</c> was
    /// deleted by hand. Only its presence counts.</summary>
    public const string RequiredFileName = "face-id-required.json";

    public const string LockFileName = ".prwatch-devices.lock";

    public const int MaxDevices = 20;

    private const int MaxListBytes = 64 * 1024;

    private const int MaxRequestBytes = 16 * 1024;

    private const int MaxAddressBytes = 4096;

    private const string TailnetSuffix = ".ts.net";

    private readonly string folder;

    private readonly TimeProvider time;

    public DeviceFiles(string folder, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        this.folder = folder;
        this.time = time;
    }

    /// <summary>The lock that every change of these files holds, or <c>null</c> when it can't be had.</summary>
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

    /// <summary>True when a tap from this machine's own page needs Face ID: a list or the marker is there, usable or
    /// not.</summary>
    public bool NeedsFaceId()
    {
        return PrivateFolder.HasEntry(folder, ListFileName) || PrivateFolder.HasEntry(folder, RequiredFileName);
    }

    /// <summary>Makes the marker when there is a list without it. A failure changes nothing: the list itself still counts,
    /// and the next call tries again.</summary>
    public void KeepFaceId()
    {
        if (PrivateFolder.HasEntry(folder, ListFileName) && !PrivateFolder.HasEntry(folder, RequiredFileName))
        {
            _ = PrivateFolder.Create(folder, RequiredFileName, "{}\n"u8.ToArray());
        }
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

    /// <summary>The address that counts, for the worker and the command alike: an entry <c>page-address.json</c> wins,
    /// usable or not; without one it is the address that the command <c>devices address</c> stored.</summary>
    public DeviceAddress ReadAddress()
    {
        PageTarget target = new RemoteFiles(folder).ReadTarget();
        return target.IsSet
            ? new DeviceAddress
            {
                Address = target.Address,
                Unusable = target.Address is null,
                Elsewhere = true,
                MachineName = target.Name,
            }
            : ReadStoredAddress();
    }

    /// <summary>Only what <c>face-id-address.json</c> says, whether it counts or not.</summary>
    public DeviceAddress ReadStoredAddress()
    {
        PrivateEntry entry = PrivateFolder.Read(folder, AddressFileName, MaxAddressBytes, out byte[] bytes);
        if (entry != PrivateEntry.Read)
        {
            return new DeviceAddress { Unusable = entry != PrivateEntry.Missing };
        }

        try
        {
            string stored = LinkJson.Read<AddressContent>(bytes).Address;
            PageAddress? address = ReadTailnetAddress(stored);
            return address?.Text == stored
                ? new DeviceAddress { Address = address }
                : new DeviceAddress { Unusable = true };
        }
        catch (JsonException)
        {
            return new DeviceAddress { Unusable = true };
        }
    }

    /// <summary>Takes the place of whatever the entry is, a link included, whose target stays.</summary>
    public bool SaveAddress(PageAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return PrivateFolder.Replace(
            folder, AddressFileName, LinkJson.Write(new AddressContent { Address = address.Text }));
    }

    public bool RemoveAddress()
    {
        return PrivateFolder.Delete(folder, AddressFileName);
    }

    /// <summary>The address in <paramref name="text"/> when its host is a full Tailscale name
    /// (<c>&lt;machine&gt;.&lt;tailnet&gt;.ts.net</c>), else <c>null</c>.</summary>
    public static PageAddress? ReadTailnetAddress(string? text)
    {
        return PageAddress.Read(text) is { } address
            && address.Host.EndsWith(TailnetSuffix, StringComparison.Ordinal)
            && address.Host[..^TailnetSuffix.Length].Contains('.', StringComparison.Ordinal)
                ? address
                : null;
    }

    /// <summary>Why a device with this name and passkey can't join <paramref name="devices"/>, or
    /// <c>null</c>.</summary>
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

    private sealed record AddressContent
    {
        public required string Address { get; init; }
    }

    private sealed record Content
    {
        public required IReadOnlyList<Device> Devices { get; init; }
    }
}
