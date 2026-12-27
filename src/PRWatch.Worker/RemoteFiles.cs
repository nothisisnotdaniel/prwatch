using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PRWatch.Link;

namespace PRWatch;

/// <summary>Which page server the worker connects to, as its data folder says it now.</summary>
internal sealed record PageTarget
{
    /// <summary>No address is set: the page server on this machine.</summary>
    public static readonly PageTarget Loopback = new();

    /// <summary>There is an address entry that can't be used: no connection at all.</summary>
    public static readonly PageTarget Unusable = new() { IsSet = true };

    /// <summary>True when the data folder has an address entry, usable or not.</summary>
    public bool IsSet { get; private init; }

    public PageAddress? Address { get; private init; }

    /// <summary>The name this worker paired with.</summary>
    public string Name { get; private init; } = "";

    public static PageTarget To(PageAddress address, string name)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(name);
        return new PageTarget { IsSet = true, Address = address, Name = name };
    }
}

/// <summary>The worker's own files for a page server on another machine, in the data folder and read and written through
/// <see cref="PrivateFolder"/> only: the set address with the worker's name, and the worker's private key. The key never
/// leaves its file but into this process's memory.</summary>
internal sealed class RemoteFiles
{
    public const string AddressFileName = "page-address.json";

    public const string KeyFileName = "worker-key.pem";

    private const int MaxBytes = 4096;

    private readonly string folder;

    public RemoteFiles(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        this.folder = folder;
    }

    /// <summary>Makes a missing data folder; false for one that fails the check.</summary>
    public bool MakeOrCheckFolder()
    {
        return PrivateFolder.MakeOrCheck(folder);
    }

    /// <summary><see cref="PageTarget.Loopback"/> only when there is truly no address entry.</summary>
    public PageTarget ReadTarget()
    {
        if (!PrivateFolder.HasEntry(folder, AddressFileName))
        {
            return PageTarget.Loopback;
        }

        if (PrivateFolder.Read(folder, AddressFileName, MaxBytes, out byte[] bytes) != PrivateEntry.Read)
        {
            return PageTarget.Unusable;
        }

        try
        {
            Content content = LinkJson.Read<Content>(bytes);
            return PageAddress.Read(content.Address) is { } address && RemoteForms.IsName(content.Name)
                ? PageTarget.To(address, content.Name)
                : PageTarget.Unusable;
        }
        catch (JsonException)
        {
            return PageTarget.Unusable;
        }
    }

    public bool SaveTarget(PageAddress address, string name)
    {
        ArgumentNullException.ThrowIfNull(address);
        return PrivateFolder.Replace(
            folder, AddressFileName, LinkJson.Write(new Content { Address = address.Text, Name = name }));
    }

    public bool RemoveTarget()
    {
        return PrivateFolder.Delete(folder, AddressFileName);
    }

    /// <summary>This worker's key, or <c>null</c> when there is none that can be used.</summary>
    public ECDsa? ReadKey()
    {
        return ReadKey(out _);
    }

    /// <summary>This worker's key, made when there is none yet; <c>null</c> when the one there can't be used, or a new
    /// one can't be saved.</summary>
    public ECDsa? ReadOrMakeKey()
    {
        ECDsa? key = ReadKey(out bool missing);
        if (!missing)
        {
            return key;
        }

        key = RemoteKeys.Create();
        if (PrivateFolder.Create(folder, KeyFileName, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem())))
        {
            return key;
        }

        key.Dispose();
        return null;
    }

    private ECDsa? ReadKey(out bool missing)
    {
        PrivateEntry entry = PrivateFolder.Read(folder, KeyFileName, MaxBytes, out byte[] bytes);
        missing = entry == PrivateEntry.Missing;
        if (entry != PrivateEntry.Read)
        {
            return null;
        }

        ECDsa key = ECDsa.Create();
        try
        {
            key.ImportFromPem(Encoding.ASCII.GetString(bytes));
            // A file with only a public key can't sign.
            _ = key.ExportParameters(includePrivateParameters: true);
            if (RemoteKeys.IsRightCurve(key))
            {
                return key;
            }
        }
        catch (Exception exception) when (exception is ArgumentException or CryptographicException)
        {
            // Not a key.
        }

        key.Dispose();
        return null;
    }

    private sealed record Content
    {
        public required string Address { get; init; }

        public required string Name { get; init; }
    }
}
