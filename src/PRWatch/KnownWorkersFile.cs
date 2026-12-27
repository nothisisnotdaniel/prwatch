using System.Collections.Immutable;
using System.Text.Json;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch;

/// <summary><c>workers.json</c> in the data folder: the names and public keys of the paired workers, no secret. It is
/// read and replaced through <see cref="PrivateFolder"/> only.</summary>
internal sealed class KnownWorkersFile : IKnownWorkers
{
    public const string FileName = "workers.json";

    /// <summary>More workers than this are neither saved nor read.</summary>
    public const int MaxWorkers = 50;

    private const int MaxBytes = 64 * 1024;

    private readonly string folder;

    public KnownWorkersFile(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        this.folder = folder;
    }

    public ImmutableArray<KnownWorker>? Read()
    {
        PrivateEntry entry = PrivateFolder.Read(folder, FileName, MaxBytes, out byte[] bytes);
        if (entry != PrivateEntry.Read)
        {
            return entry == PrivateEntry.Missing ? ImmutableArray<KnownWorker>.Empty : null;
        }

        try
        {
            ImmutableArray<KnownWorker> workers = LinkJson.Read<Content>(bytes).Workers;
            return IsValid(workers) ? workers : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool Save(ImmutableArray<KnownWorker> workers)
    {
        return IsValid(workers)
            && PrivateFolder.Replace(folder, FileName, LinkJson.Write(new Content { Workers = workers }));
    }

    private static bool IsValid(ImmutableArray<KnownWorker> workers)
    {
        return !workers.IsDefault
            && workers.Length <= MaxWorkers
            && workers.All(worker => worker is not null && RemoteForms.IsName(worker.Name)
                && RemoteKeys.IsPublic(worker.Key))
            && workers.DistinctBy(worker => worker.Key, StringComparer.Ordinal).Count() == workers.Length;
    }

    private sealed record Content
    {
        public required ImmutableArray<KnownWorker> Workers { get; init; }
    }
}
