using System.Collections.Immutable;
using System.Security.Cryptography;

namespace PRWatch.Page;

/// <summary>A paired worker: its public key (<see cref="Link.RemoteKeys.PublicText"/>) and its name.</summary>
internal sealed record KnownWorker
{
    public required string Key { get; init; }

    public required string Name { get; init; }

    /// <summary>What a request names this worker by: the SHA-256 of the public key's bytes, 64 lower-case hex digits. A
    /// method, so that it doesn't get into the file.</summary>
    public string GetId()
    {
        return IdOf(Key);
    }

    /// <summary>The <see cref="GetId"/> of the worker with the public key <paramref name="key"/>.</summary>
    public static string IdOf(string key)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Convert.FromBase64String(key)));
    }
}

/// <summary>The paired workers. The page ends here: behind it is a file.</summary>
internal interface IKnownWorkers
{
    /// <summary>The paired workers, none when none was ever paired, or <c>null</c> when that can't be told: then nobody
    /// may pair or connect.</summary>
    public ImmutableArray<KnownWorker>? Read();

    /// <summary>Replaces the list; false when that failed.</summary>
    public bool Save(ImmutableArray<KnownWorker> workers);
}
