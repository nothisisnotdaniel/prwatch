using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;

namespace PRWatch;

/// <summary>Whether a review run produced a finished review. A round is finished for a head when it is the head's
/// and the poll says <c>commented</c>. Only data decides (the poll's round and the PR's <c>state.json</c>), never
/// the text of a run.</summary>
internal static class RunJudge
{
    public const int MaxStateBytes = 1024 * 1024;

    public const string StateFile = "state.json";

    private const string StampFormat = "yyyy-MM-dd'T'HH:mm:ss'Z'";

    /// <summary>True for a run that was handed no request or <c>review</c>; <c>merge</c> and <c>cancel</c> runs are
    /// never judged.</summary>
    public static bool IsReview(RunStatus run)
    {
        ArgumentNullException.ThrowIfNull(run);
        return run.Request is null or RequestWriter.Review;
    }

    /// <summary>True when the PR's round is finished for its head.</summary>
    public static bool IsFinished(PrStatus pr)
    {
        ArgumentNullException.ThrowIfNull(pr);
        return pr.Round is { Commented: true } round && round.HeadSha == pr.HeadSha;
    }

    /// <summary>True while <paramref name="run"/> is judged failed, names the PR's head and the round is
    /// unfinished.</summary>
    public static bool IsFailed(PrStatus pr, RunStatus? run)
    {
        ArgumentNullException.ThrowIfNull(pr);
        return run is { Failed: true } && run.HeadSha == pr.HeadSha && !IsFinished(pr);
    }

    /// <summary>True when <paramref name="run"/> is a failed run that PRWatch starts once more on its own: of a
    /// trusted PR with auto-review on in its root, whose base is reviewed and whose head was not retried yet.</summary>
    public static bool IsRetry(PrStatus pr, RunStatus? run, Settings settings)
    {
        ArgumentNullException.ThrowIfNull(pr);
        ArgumentNullException.ThrowIfNull(settings);
        return IsFailed(pr, run) && !run!.Retried && pr.Trusted && settings.Root(pr.Root).AutoReviewTrusted
            && !pr.BaseRefused;
    }

    /// <summary>The verdicts of one poll: <c>true</c> (failed) or <c>false</c> per run key, for the review runs of
    /// <paramref name="before"/> (the runs as the poll started) that had ended, were not judged <c>false</c> yet and
    /// whose PR is in <paramref name="prs"/> with the run's head. A run judged failed is only looked at again for a
    /// round finished since. <paramref name="root"/> is the path of the PRs' own root.</summary>
    public static IReadOnlyDictionary<string, bool> Judge(string root, IEnumerable<PrStatus> prs,
        ImmutableSortedDictionary<string, RunStatus> before)
    {
        ArgumentNullException.ThrowIfNull(prs);
        ArgumentNullException.ThrowIfNull(before);
        Dictionary<string, bool> verdicts = new(StringComparer.Ordinal);
        foreach (PrStatus pr in prs)
        {
            string key = PrRules.RunKey(pr.Root, pr.Project, pr.Number);
            if (!before.TryGetValue(key, out RunStatus? run)
                || run.EndedAt is null
                || run.HeadSha != pr.HeadSha
                || run.Failed is false
                || !IsReview(run))
            {
                continue;
            }

            if (IsFinished(pr))
            {
                verdicts[key] = false;
            }
            else if (run.Failed is null)
            {
                verdicts[key] = !IsStoppedOnPurpose(root, PrRules.PrFolder(pr.Project, pr.Number), run);
            }
        }

        return verdicts;
    }

    /// <summary><paramref name="runs"/> with the verdicts set on the runs that are still the ones of
    /// <paramref name="before"/>: a failed <c>ok</c> becomes <c>no_round</c>, a run that did not fail loses its
    /// reason.</summary>
    public static ImmutableSortedDictionary<string, RunStatus> Apply(
        ImmutableSortedDictionary<string, RunStatus> runs, ImmutableSortedDictionary<string, RunStatus> before,
        IReadOnlyDictionary<string, bool> verdicts)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(before);
        ArgumentNullException.ThrowIfNull(verdicts);
        foreach ((string key, bool failed) in verdicts)
        {
            RunStatus judged = before[key];
            if (!runs.TryGetValue(key, out RunStatus? run)
                || run.StartedAt != judged.StartedAt
                || run.EndedAt != judged.EndedAt
                || run.HeadSha != judged.HeadSha)
            {
                continue;
            }

            runs = runs.SetItem(key, failed
                ? run with { Failed = true, Result = run.Result == RunStatus.Ok ? RunStatus.NoRound : run.Result }
                : run with { Failed = false, Reason = null });
        }

        return runs;
    }

    /// <summary>True when the PR's <c>factory/prs/&lt;repo&gt;-&lt;n&gt;/state.json</c> shows that the run stopped on
    /// purpose: a <c>stale</c> or <c>invalid</c> request recorded while it ran, or a latest round for its head that
    /// waits for consent. Read-only, through no-follow folder handles and at most <see cref="MaxStateBytes"/>; a
    /// missing, unreadable, linked or invalid file is no evidence.</summary>
    public static bool IsStoppedOnPurpose(string root, string folder, RunStatus run)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(run);
        byte[]? bytes = FolderHandleWriter.ReadNoFollow(root, ["factory", "prs", folder], StateFile, MaxStateBytes);
        if (bytes is null || bytes.Length > MaxStateBytes)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            JsonElement state = document.RootElement;
            return state.ValueKind == JsonValueKind.Object && (IsRefused(state, run) || IsWaiting(state, run));
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // Not JSON, or a string that is no valid text.
            return false;
        }
    }

    private static bool IsRefused(JsonElement state, RunStatus run)
    {
        if (run.StartedAt is not { } started
            || run.EndedAt is not { } ended
            || !state.TryGetProperty("requests", out JsonElement requests)
            || requests.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        // job.py stamps whole seconds.
        DateTimeOffset from = new(started.UtcTicks - (started.UtcTicks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        foreach (JsonElement request in requests.EnumerateArray())
        {
            if (request.ValueKind == JsonValueKind.Object
                && ReadString(request, "outcome") is "stale" or "invalid"
                && DateTimeOffset.TryParseExact(ReadString(request, "at"), StampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out DateTimeOffset at)
                && at >= from
                && at <= ended)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWaiting(JsonElement state, RunStatus run)
    {
        if (!state.TryGetProperty("rounds", out JsonElement rounds)
            || rounds.ValueKind != JsonValueKind.Array
            || rounds.GetArrayLength() == 0)
        {
            return false;
        }

        JsonElement round = rounds[rounds.GetArrayLength() - 1];
        return round.ValueKind == JsonValueKind.Object
            && run.HeadSha is not null
            && ReadString(round, "headSha") == run.HeadSha
            && round.TryGetProperty("trusted", out JsonElement trusted)
            && trusted.ValueKind == JsonValueKind.False
            && IsMissing(round, "consent")
            && IsMissing(round, "trustedByUser")
            && IsMissing(round, "tests");
    }

    private static bool IsMissing(JsonElement item, string name)
    {
        return !item.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null;
    }

    private static string? ReadString(JsonElement item, string name)
    {
        return item.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }
}
