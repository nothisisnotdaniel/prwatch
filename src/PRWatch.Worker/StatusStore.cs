using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch;

/// <summary>Holds the status in memory and writes it to <c>status.json</c> in the data folder after every
/// <see cref="Update"/>, atomically through <see cref="PrivateFileWriter"/> as <c>0600</c> (never through a symlink).
/// A failed serialization or write (any exception <see cref="StoreWrites.IsNonFatal"/> accepts) keeps the status in
/// memory with <c>lastError</c> <c>status_write_failed</c> (the fixed code and the clock's time only); a fatal
/// runtime exception, or one from the change or <see cref="BeforeSave"/>, leaves the call. On start a valid
/// existing file is loaded; an invalid one is ignored (and replaced by the next update).</summary>
internal sealed class StatusStore
{
    public const string FileName = "status.json";

    public const long MaxFileBytes = 1024 * 1024;

    private readonly object gate = new();

    private readonly TimeProvider time;

    private Status current;

    public StatusStore(string folder, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        Path = System.IO.Path.Combine(folder, FileName);
        this.time = time;
        current = Load(Path);
    }

    /// <summary>The full path of <c>status.json</c>.</summary>
    public string Path { get; }

    /// <summary>Test-only: applied to every new status before it is saved, so a test can make an
    /// <see cref="Update"/> throw. The identity in production; never set from config or a request.</summary>
    internal Func<Status, Status> BeforeSave { get; set; } = status => status;

    /// <summary>Test-only: writes the serialized status to its path, so a test can make a save fail.
    /// <see cref="PrivateFileWriter.Write"/> in production; never set from config or a request. The save reads it
    /// under the store's lock, but setting it takes no lock: tests set it only while no other save runs.</summary>
    internal Action<string, byte[]> Writer { get; set; } = PrivateFileWriter.Write;

    /// <summary>The current status.</summary>
    public Status Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>Applies <paramref name="change"/> to the current status and saves it; calls are serialized, so
    /// no update is lost. Returns the new status.</summary>
    public Status Update(Func<Status, Status> change)
    {
        ArgumentNullException.ThrowIfNull(change);
        lock (gate)
        {
            Status next = BeforeSave(change(current));
            try
            {
                Writer(Path, JsonSerializer.SerializeToUtf8Bytes(next, PrWatchJson.FileOptions));
            }
            catch (Exception exception) when (StoreWrites.IsNonFatal(exception))
            {
                next = next with { LastError = new StatusError(StatusError.StatusWriteFailed, time.GetUtcNow()) };
            }

            current = next;
            return next;
        }
    }

    /// <summary>Has the next run check the login again: saved settings are the user's way back from "needs
    /// login".</summary>
    public Status ResetLogin()
    {
        return Update(previous => previous with { Login = previous.Login with { State = LoginStatus.Unknown } });
    }

    /// <summary>Clears the last error when it is <paramref name="code"/>; writes nothing otherwise.</summary>
    public void ForgetError(string code)
    {
        if (Current.LastError?.Code == code)
        {
            Update(status => status.LastError?.Code == code ? status with { LastError = null } : status);
        }
    }

    /// <summary>Records <paramref name="code"/> as the last error, at the clock's time.</summary>
    public Status RecordError(string code)
    {
        return Update(status => status with { LastError = new StatusError(code, time.GetUtcNow()) });
    }

    /// <summary>The status in the file, or <see cref="Status.Initial"/> when it is missing or invalid. Invalid
    /// <c>prs</c>, <c>skipped</c>, <c>pick</c>, <c>taps</c>, <c>rootPolls</c> or <c>rootErrors</c> content loads as the
    /// empty value and the rest still loads, a brake without a reason from <see cref="TokenBrake.Reasons"/> loads as
    /// not holding;
    /// a <c>runs</c> or <c>taps</c> key of the old shape <c>&lt;repo&gt;-&lt;n&gt;</c> loads as
    /// <c>claude/&lt;repo&gt;-&lt;n&gt;</c> (an entry already under the new key wins), every entry's <c>root</c> is
    /// set from its key, and an entry without a <c>root</c> is <c>claude</c>; any other <c>runs</c> key
    /// (<see cref="PrRules.IsRunKey"/>) is dropped, and so is a run whose <c>request</c> is not one of
    /// <see cref="PrRules.Requests"/>; a run's
    /// <c>reason</c> goes through <see cref="RunReason.Sanitize"/> again, and an unusable one loads as
    /// <c>null</c>. Each PR's <c>job</c>, <c>release</c>, <c>rework</c>, <c>round.reuse</c>, <c>round.nits</c>,
    /// <c>round.nitsOnly</c> and <c>round.lowNitsOnly</c> are checked again (<see cref="CleanPrs"/>): an invalid
    /// one loads as <c>null</c> (<c>false</c>) and the PR still loads.</summary>
    private static Status Load(string path)
    {
        byte[]? bytes = SafeFileReader.ReadBytes(path, MaxFileBytes);
        if (bytes is null)
        {
            return Status.Initial;
        }

        try
        {
            if (JsonNode.Parse(bytes) is not JsonObject top)
            {
                return Status.Initial;
            }

            JsonNode? prs = CleanPrs(Detach(top, "prs"));
            JsonNode? skipped = Detach(top, "skipped");
            JsonNode? pick = Detach(top, "pick");
            JsonNode? taps = Detach(top, "taps");
            JsonNode? rootErrors = Detach(top, "rootErrors");
            JsonNode? rootPolls = Detach(top, "rootPolls");
            Dictionary<string, string> reasons = DetachReasons(top);
            Status? loaded = top.Deserialize<Status>(PrWatchJson.FileOptions);
            if (loaded is null || !IsValid(loaded))
            {
                return Status.Initial;
            }

            Dictionary<string, RunStatus> runs = MigrateKeys(
                loaded.Runs
                    .Where(run => PrRules.IsRequest(run.Value.Request))
                    .Select(run => KeyValuePair.Create(
                        run.Key,
                        reasons.TryGetValue(run.Key, out string? reason) ? run.Value with { Reason = reason } : run.Value)),
                (run, root) => run with { Root = root });
            return loaded with
            {
                Runs = RunReason.Trim(runs.ToImmutableSortedDictionary(
                    run => run.Key, run => run.Value, StringComparer.Ordinal)),
                Brake = loaded.Brake.Reason is { } reason && TokenBrake.Reasons.Contains(reason, StringComparer.Ordinal)
                    ? loaded.Brake
                    : new BrakeStatus(),
                Prs = LoadPart<List<PrStatus>>(prs, list => list.Count <= MaxStoredPrs
                    && list.All(pr => pr is not null && PrRules.IsValid(pr))) ?? [],
                Skipped = LoadPart<List<SkipStatus>>(skipped, list => list.All(skip => skip is not null
                    && RootKinds.IsKind(skip.Root)
                    && PrRules.IsProjectName(skip.Project)
                    && SkipStatus.Reasons.Contains(skip.Reason, StringComparer.Ordinal))) ?? [],
                Pick = LoadPart<PickStatus>(pick, found => RootKinds.IsKind(found.Root)
                    && PrRules.IsProjectName(found.Project)
                    && PrRules.IsNumber(found.Number)
                    && PrRules.IsSha(found.HeadSha)),
                Taps = LoadTaps(taps),
                RootErrors = LoadRootErrors(rootErrors),
                RootPolls = LoadRootPolls(rootPolls),
            };
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException)
        {
            // ArgumentException: a JSON object with a key twice.
            return Status.Initial;
        }
    }

    /// <summary>The most PRs (and taps) <c>status.json</c> keeps: <see cref="PrRules.MaxPrs"/> per root kind.</summary>
    public static int MaxStoredPrs => PrRules.MaxPrs * RootKinds.All.Count;

    /// <summary>The taps in <paramref name="node"/>: at most <see cref="MaxStoredPrs"/>, each keyed
    /// <c>&lt;kind&gt;/&lt;repo&gt;-&lt;n&gt;</c> (or the old <c>&lt;repo&gt;-&lt;n&gt;</c>, loaded as
    /// <c>claude</c>) with an action from <see cref="PrRules.Requests"/> and a valid sha; anything else loads as no
    /// taps at all.</summary>
    private static ImmutableSortedDictionary<string, TapStatus> LoadTaps(JsonNode? node)
    {
        Dictionary<string, TapStatus>? taps = LoadPart<Dictionary<string, TapStatus>>(node, found =>
            found.Count <= MaxStoredPrs
            && found.All(tap => (PrRules.IsRunKey(tap.Key) || PrRules.IsFolderKey(tap.Key))
                && tap.Value is not null
                && tap.Value.Action is not null
                && PrRules.Requests.Contains(tap.Value.Action, StringComparer.Ordinal)
                && PrRules.IsSha(tap.Value.HeadSha)));
        return MigrateKeys(taps ?? [], (tap, root) => tap with { Root = root })
            .ToImmutableSortedDictionary(tap => tap.Key, tap => tap.Value, StringComparer.Ordinal);
    }

    /// <summary>The entries keyed the new way: an old key <c>&lt;repo&gt;-&lt;n&gt;</c> becomes
    /// <c>claude/&lt;repo&gt;-&lt;n&gt;</c> unless that key is there too (the new one wins), any other invalid key is
    /// dropped, and every entry gets the root of its key.</summary>
    private static Dictionary<string, T> MigrateKeys<T>(IEnumerable<KeyValuePair<string, T>> entries,
        Func<T, string, T> withRoot)
    {
        List<KeyValuePair<string, T>> list = [.. entries];
        Dictionary<string, T> result = new(StringComparer.Ordinal);
        foreach ((string key, T value) in list.Where(entry => PrRules.IsRunKey(entry.Key)))
        {
            result[key] = withRoot(value, PrRules.RunKeyRoot(key));
        }

        foreach ((string key, T value) in list.Where(entry => PrRules.IsFolderKey(entry.Key)))
        {
            string migrated = RootKinds.Claude + "/" + key;
            if (!result.ContainsKey(migrated))
            {
                result[migrated] = withRoot(value, RootKinds.Claude);
            }
        }

        return result;
    }

    /// <summary>The root errors in <paramref name="node"/>: each keyed by a kind of <see cref="RootKinds"/> with a
    /// code from <see cref="StatusError.PollCodes"/>; anything else loads as none.</summary>
    private static ImmutableSortedDictionary<string, StatusError> LoadRootErrors(JsonNode? node)
    {
        Dictionary<string, StatusError>? errors = LoadPart<Dictionary<string, StatusError>>(node, found =>
            found.All(error => RootKinds.IsKind(error.Key)
                && error.Value is not null
                && error.Value.Code is not null
                && StatusError.PollCodes.Contains(error.Value.Code, StringComparer.Ordinal)));
        return (errors ?? []).ToImmutableSortedDictionary(
            error => error.Key, error => error.Value, StringComparer.Ordinal);
    }

    /// <summary>The root polls in <paramref name="node"/>: an object with each key a kind of <see cref="RootKinds"/>
    /// and each value a valid time; anything else loads as none.</summary>
    private static ImmutableSortedDictionary<string, DateTimeOffset> LoadRootPolls(JsonNode? node)
    {
        Dictionary<string, DateTimeOffset>? polls = LoadPart<Dictionary<string, DateTimeOffset>>(node, found =>
            found.Keys.All(RootKinds.IsKind));
        return (polls ?? []).ToImmutableSortedDictionary(
            poll => poll.Key, poll => poll.Value, StringComparer.Ordinal);
    }

    /// <summary>Takes every run's <c>reason</c> out of <paramref name="top"/> and returns the usable ones, sanitized,
    /// by run key.</summary>
    private static Dictionary<string, string> DetachReasons(JsonObject top)
    {
        Dictionary<string, string> reasons = new(StringComparer.Ordinal);
        if (top["runs"] is not JsonObject runs)
        {
            return reasons;
        }

        foreach ((string key, JsonNode? node) in runs)
        {
            if (node is not JsonObject run || !run.TryGetPropertyValue("reason", out JsonNode? value))
            {
                continue;
            }

            run.Remove("reason");
            try
            {
                if (value is JsonValue text
                    && text.TryGetValue(out string? raw)
                    && RunReason.Sanitize(raw) is { } reason)
                {
                    reasons[key] = reason;
                }
            }
            catch (InvalidOperationException)
            {
                // A string that is no valid text.
            }
        }

        return reasons;
    }

    /// <summary><paramref name="prs"/> with each PR object's <c>job</c>, <c>release</c>, <c>rework</c> and its
    /// round's <c>reuse</c>, <c>nits</c>, <c>nitsOnly</c> and <c>lowNitsOnly</c> replaced by what
    /// <see cref="PrRules.ReadJob"/>, <see cref="PrRules.ReadRelease"/>, <see cref="PrRules.ReadRework"/>,
    /// <see cref="PrRules.ReadReuse"/>, <see cref="PrRules.ReadNits"/>, <see cref="PrRules.ReadNitsOnly"/> and
    /// <see cref="PrRules.ReadLowNitsOnly"/> keep of them; anything that is not an
    /// array of objects is returned unchanged for the usual checks.</summary>
    private static JsonNode? CleanPrs(JsonNode? prs)
    {
        if (prs is not JsonArray list)
        {
            return prs;
        }

        foreach (JsonNode? node in list)
        {
            if (node is not JsonObject pr)
            {
                continue;
            }

            JsonElement element = JsonSerializer.SerializeToElement(pr, PrWatchJson.FileOptions);
            pr["job"] = PrRules.ReadJob(element);
            pr["release"] = PrRules.ReadRelease(element);
            pr["rework"] = JsonSerializer.SerializeToNode(PrRules.ReadRework(element), PrWatchJson.FileOptions);
            if (pr["round"] is JsonObject round && element.TryGetProperty("round", out JsonElement roundElement))
            {
                round["reuse"] = JsonSerializer.SerializeToNode(
                    PrRules.ReadReuse(roundElement), PrWatchJson.FileOptions);
                round["nits"] = PrRules.ReadNits(roundElement);
                round["nitsOnly"] = PrRules.ReadNitsOnly(roundElement);
                round["lowNitsOnly"] = PrRules.ReadLowNitsOnly(roundElement);
            }
        }

        return prs;
    }

    private static JsonNode? Detach(JsonObject top, string name)
    {
        if (!top.TryGetPropertyValue(name, out JsonNode? node))
        {
            return null;
        }

        top.Remove(name);
        return node;
    }

    /// <summary>The part read from <paramref name="node"/> when it parses and <paramref name="valid"/> accepts
    /// it, else <c>null</c>.</summary>
    private static T? LoadPart<T>(JsonNode? node, Func<T, bool> valid)
        where T : class
    {
        if (node is null)
        {
            return null;
        }

        try
        {
            T? part = node.Deserialize<T>(PrWatchJson.FileOptions);
            return part is not null && valid(part) ? part : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsValid(Status status)
    {
        return status.Runs is not null
            && status.Runs.Values.All(run => run is not null)
            && status.Brake is not null
            && status.Login is not null
            && LoginStatus.LoginStates.Contains(status.Login.State, StringComparer.Ordinal)
            && (status.UpdateLock is null || LockHolder.All.Contains(status.UpdateLock, StringComparer.Ordinal))
            && (status.LastError is null || status.LastError.Code is not null);
    }
}
