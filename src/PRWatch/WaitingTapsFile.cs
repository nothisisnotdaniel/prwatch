using System.Collections.Immutable;
using System.Text.Json;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch;

/// <summary><c>waiting-taps.json</c> in the data folder: the taps for workers that are away. It is read and replaced
/// through <see cref="PrivateFolder"/> only.</summary>
internal sealed class WaitingTapsFile : IWaitingTaps
{
    public const string FileName = "waiting-taps.json";

    /// <summary>Room for <see cref="WaitingTaps.MaxTaps"/> bodies of the largest size.</summary>
    private const int MaxBytes = 1024 * 1024;

    private const int WorkerIdLength = 64;

    private static readonly string[] Actions = [PrActions.Review, PrActions.Consent, PrActions.Merge];

    private readonly string folder;

    public WaitingTapsFile(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        this.folder = folder;
    }

    public ImmutableArray<KeptTap>? Read()
    {
        PrivateEntry entry = PrivateFolder.Read(folder, FileName, MaxBytes, out byte[] bytes);
        if (entry != PrivateEntry.Read)
        {
            return entry == PrivateEntry.Missing ? ImmutableArray<KeptTap>.Empty : null;
        }

        try
        {
            ImmutableArray<KeptTap> taps = LinkJson.Read<Content>(bytes).Taps;
            return IsValid(taps) ? taps : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public bool Save(ImmutableArray<KeptTap> taps)
    {
        return IsValid(taps) && PrivateFolder.Replace(folder, FileName, LinkJson.Write(new Content { Taps = taps }));
    }

    private static bool IsValid(ImmutableArray<KeptTap> taps)
    {
        return !taps.IsDefault
            && taps.Length <= WaitingTaps.MaxTaps
            && taps.All(tap => tap is not null && IsValid(tap))
            && taps.DistinctBy(tap => (tap.Worker, tap.Id)).Count() == taps.Length;
    }

    private static bool IsValid(KeptTap tap)
    {
        return (tap.Worker is null
                || (tap.Worker.Length == WorkerIdLength && tap.Worker.All(char.IsAsciiHexDigitLower)))
            && RootKinds.IsKind(tap.Root)
            && PrRules.IsProjectName(tap.Project)
            && PrRules.IsNumber(tap.Number)
            && Actions.Contains(tap.Action, StringComparer.Ordinal)
            && PrRules.IsSha(tap.Commit)
            && WaitingMark.IsId(tap.Id)
            && tap.TappedAt < DateTimeOffset.MaxValue - WaitingMark.Lifetime
            && (tap.Error is null) == (tap.EndedAt is null)
            && (tap.Error is null
                || (tap.FaceId is null && RequestErrors.All.Contains(tap.Error, StringComparer.Ordinal)));
    }

    private sealed record Content
    {
        public required ImmutableArray<KeptTap> Taps { get; init; }
    }
}
