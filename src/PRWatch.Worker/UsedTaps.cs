using System.Collections.Immutable;
using System.Text.Json;
using PRWatch.Link;

namespace PRWatch;

/// <summary><c>used-taps.json</c> in the data folder: the <c>id</c> and time of every waiting tap that counted, so that
/// none counts twice, also after a restart (<c>docs/waiting-taps.md</c>). It is read and replaced through
/// <see cref="PrivateFolder"/> only. A file that can't be read or saved, or is full, lets no waiting tap
/// count.</summary>
internal sealed class UsedTaps
{
    public const string FileName = "used-taps.json";

    /// <summary>With this many entries no further tap counts.</summary>
    public const int MaxEntries = 1000;

    /// <summary>How long an entry stays, from the tap on: longer than a tap may wait, whatever the clocks
    /// say.</summary>
    public static readonly TimeSpan Kept = TimeSpan.FromHours(48);

    private const int MaxBytes = 256 * 1024;

    private readonly object gate = new();

    private readonly string folder;

    private readonly TimeProvider time;

    public UsedTaps(string folder, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        this.folder = folder;
        this.time = time;
    }

    /// <summary><see cref="RequestErrors.TapUsed"/> for a tap that counted already,
    /// <see cref="RequestErrors.UsedTapsUnusable"/> when that can't be told, else <c>null</c>.</summary>
    public string? Refusal(string id)
    {
        ArgumentNullException.ThrowIfNull(id);
        lock (gate)
        {
            return Refusal(Read(), id);
        }
    }

    /// <summary>Saves that <paramref name="tap"/> counts now and gives <c>null</c>, or gives the code of
    /// <see cref="Refusal(string)"/>; also when the entry can't be saved or the file is full.</summary>
    public string? Take(WaitingMark tap)
    {
        ArgumentNullException.ThrowIfNull(tap);
        lock (gate)
        {
            ImmutableArray<WaitingMark>? used = Read();
            if (Refusal(used, tap.Id) is { } refusal)
            {
                return refusal;
            }

            DateTimeOffset now = time.GetUtcNow();
            ImmutableArray<WaitingMark> kept = [.. used!.Value.Where(entry => now - entry.TappedAt <= Kept)];
            return kept.Length < MaxEntries
                && PrivateFolder.Replace(folder, FileName, LinkJson.Write(new Content { Taps = kept.Add(tap) }))
                ? null
                : RequestErrors.UsedTapsUnusable;
        }
    }

    private static string? Refusal(ImmutableArray<WaitingMark>? used, string id)
    {
        if (used is not { } entries)
        {
            return RequestErrors.UsedTapsUnusable;
        }

        return entries.Any(entry => entry.Id == id) ? RequestErrors.TapUsed : null;
    }

    /// <summary>The entries, none without a file, or <c>null</c> when they can't be told.</summary>
    private ImmutableArray<WaitingMark>? Read()
    {
        PrivateEntry entry = PrivateFolder.Read(folder, FileName, MaxBytes, out byte[] bytes);
        if (entry != PrivateEntry.Read)
        {
            return entry == PrivateEntry.Missing ? ImmutableArray<WaitingMark>.Empty : null;
        }

        try
        {
            ImmutableArray<WaitingMark> taps = LinkJson.Read<Content>(bytes).Taps;
            return !taps.IsDefault && taps.Length <= MaxEntries
                && taps.All(tap => tap is not null && WaitingMark.IsId(tap.Id))
                ? taps
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record Content
    {
        public required ImmutableArray<WaitingMark> Taps { get; init; }
    }
}
