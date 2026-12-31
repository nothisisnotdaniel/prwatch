using System.Text.Json;

namespace PRWatch;

/// <summary>Reads a settings object onto current settings and checks the result. Every error is a field name
/// (an unknown top-level key is the fixed name <see cref="UnknownKey"/>, anything wrong in the shape of
/// <c>roots</c> the fixed name <see cref="RootsKey"/>), never a submitted value.</summary>
internal static class SettingsRules
{
    /// <summary>The field name that stands for every unknown key, so a submitted key is never echoed.</summary>
    public const string UnknownKey = "_unknown";

    /// <summary>The field name for an unknown kind, an unknown field in a root or a <c>roots</c> value of the wrong
    /// shape.</summary>
    public const string RootsKey = "roots";

    /// <summary>The field of the <c>claude</c> program's path.</summary>
    public const string ClaudePathKey = "claudePath";

    public const string PythonPathKey = "pythonPath";

    public const string GitPathKey = "gitPath";

    public const string GhPathKey = "ghPath";

    /// <summary>The top-level fields (on Windows also <see cref="WindowsProgramKeys"/>).</summary>
    public static readonly string[] FieldNames =
    [
        "enabled", RootsKey, "pollMinutes", "quietMinutes", "maxBudgetUsd", "brakeFiveHourPercent",
        "brakeSevenDayPercent", "brakeFiveHourUsd", "brakeSevenDayUsd", "brakeRunsPerHour", ClaudePathKey,
    ];

    /// <summary>The fields of the programs of the poll, known only on Windows. Whether such a file works is asked at
    /// every poll (<see cref="WindowsPrograms"/>), so one that is gone doesn't make the settings unusable.</summary>
    public static readonly string[] WindowsProgramKeys = [PythonPathKey, GitPathKey, GhPathKey];

    /// <summary>The fields of one root in <c>roots.&lt;kind&gt;</c>.</summary>
    public static readonly string[] RootFieldNames =
    [
        "path", "projects", "reviewerMode", "autoReviewTrusted", "autoMergeTrusted",
    ];

    /// <summary>The old file's root fields (before <c>roots</c>) and the root field each one moves to.</summary>
    public static readonly IReadOnlyDictionary<string, string> LegacyFields = new Dictionary<string, string>(
        StringComparer.Ordinal)
    {
        ["factoryRoot"] = "path",
        ["projects"] = "projects",
        ["reviewerMode"] = "reviewerMode",
        ["autoReviewTrusted"] = "autoReviewTrusted",
        ["autoMergeTrusted"] = "autoMergeTrusted",
    };

    /// <summary>The error name of a root's field: <c>roots.&lt;kind&gt;.&lt;field&gt;</c>.</summary>
    public static string RootField(string kind, string field)
    {
        return RootsKey + "." + kind + "." + field;
    }

    /// <summary>Merges a <c>POST /api/settings</c> object into <paramref name="current"/> and checks the merged
    /// settings. No page may name a path (<see cref="WorkerLink"/> refuses it before), so the rule for one is only a
    /// second guard: a root whose <c>path</c> the object sets to a new value is a newly added root, its
    /// <c>autoMergeTrusted</c> becomes false, and the object may not turn it on in the same change
    /// (<c>roots.&lt;kind&gt;.autoMergeTrusted</c>). Returns the merged settings, or <c>null</c> with the sorted
    /// field names in <paramref name="fields"/>.</summary>
    public static Settings? Merge(Settings current, JsonElement body, out IReadOnlyList<string> fields,
        HostSystem? system = null)
    {
        system ??= HostSystem.Current;
        SortedSet<string> errors = new(StringComparer.Ordinal);
        if (Apply(current, body, file: false, legacy: false, errors, system) is not { } merged)
        {
            fields = [];
            return null;
        }

        errors.UnionWith(Check(merged, system));
        fields = [.. errors];
        return errors.Count == 0 ? merged : null;
    }

    /// <summary>Reads a settings file onto <paramref name="defaults"/>: the new shape (with <c>roots</c>), or the
    /// old one (no <c>roots</c>: <c>factoryRoot</c>, <c>projects</c>, <c>reviewerMode</c>,
    /// <c>autoReviewTrusted</c> and <c>autoMergeTrusted</c> become <c>roots.claude</c>; <paramref name="migrated"/>
    /// true). A file with <c>roots</c> and any of the old root fields is invalid (<c>null</c>). Stored paths that are no
    /// longer valid, for example while a volume isn't mounted, are named in <paramref name="stalePaths"/> and are no
    /// other fault: the projects and the mode of such a root can't be checked. Any other fault gives
    /// <c>null</c>.</summary>
    public static Settings? MergeFile(Settings defaults, JsonElement body, out IReadOnlyList<string> stalePaths,
        out bool migrated, HostSystem? system = null)
    {
        system ??= HostSystem.Current;
        stalePaths = [];
        migrated = body.ValueKind == JsonValueKind.Object && !body.TryGetProperty(RootsKey, out _);
        SortedSet<string> errors = new(StringComparer.Ordinal);
        if (Apply(defaults, body, file: true, legacy: migrated, errors, system) is not { } merged || errors.Count > 0)
        {
            return null;
        }

        errors.UnionWith(Check(merged, system));
        List<string> stale = [];
        foreach (string kind in RootKinds.Names)
        {
            if (errors.Remove(RootField(kind, "path")))
            {
                stale.Add(RootField(kind, "path"));
                errors.Remove(RootField(kind, "projects"));
                errors.Remove(RootField(kind, "reviewerMode"));
            }
        }

        if (errors.Remove(ClaudePathKey))
        {
            stale.Add(ClaudePathKey);
        }

        stalePaths = stale;
        return errors.Count == 0 ? merged : null;
    }

    /// <summary>True for a body that is exactly <c>{"enabled":false}</c>: one property, once. It is the one change a
    /// page server on another machine may make without Face ID, and the one that is saved whatever the stored paths
    /// are.</summary>
    public static bool IsSwitchOff(JsonElement body)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        List<JsonProperty> properties = [.. body.EnumerateObject()];
        return properties.Count == 1
            && properties[0].Name == "enabled"
            && properties[0].Value.ValueKind == JsonValueKind.False;
    }

    /// <summary>True when the body has <c>claudePath</c>, or a <c>path</c> in any entry of <c>roots</c>, whatever its
    /// value: also one that is repeated, unchanged or <c>null</c>. A page may never name one.</summary>
    public static bool NamesPath(JsonElement body, HostSystem? system = null)
    {
        system ??= HostSystem.Current;
        return body.ValueKind == JsonValueKind.Object
            && body.EnumerateObject().Any(property => property.Name == ClaudePathKey
                || (system.IsWindows && WindowsProgramKeys.Contains(property.Name, StringComparer.Ordinal))
                || (property.Name == RootsKey
                    && property.Value.ValueKind == JsonValueKind.Object
                    && property.Value.EnumerateObject().Any(root => root.Value.ValueKind == JsonValueKind.Object
                        && root.Value.EnumerateObject().Any(field => field.Name == "path"))));
    }

    /// <summary>True when both hold the same values, lists included.</summary>
    public static bool Same(Settings one, Settings other)
    {
        return JsonSerializer.SerializeToUtf8Bytes(one, PrWatchJson.FileOptions).AsSpan()
            .SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(other, PrWatchJson.FileOptions));
    }

    /// <summary>The settings with the object's fields applied, not yet checked; <c>null</c> when
    /// <paramref name="body"/> is no object. Wrong fields go into <paramref name="errors"/>.</summary>
    private static Settings? Apply(Settings current, JsonElement body, bool file, bool legacy, SortedSet<string> errors,
        HostSystem system)
    {
        if (body.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        Settings merged = current;
        HashSet<string> seen = new(StringComparer.Ordinal);
        HashSet<string> added = new(StringComparer.Ordinal);
        HashSet<string> mergeOn = new(StringComparer.Ordinal);
        foreach (JsonProperty property in body.EnumerateObject())
        {
            bool isLegacy = legacy && LegacyFields.ContainsKey(property.Name);
            bool isRoots = !legacy && property.Name == RootsKey;
            bool isKnown = FieldNames.Contains(property.Name, StringComparer.Ordinal)
                || (system.IsWindows && WindowsProgramKeys.Contains(property.Name, StringComparer.Ordinal));
            if (!isLegacy && (!isKnown
                || (legacy && property.Name == RootsKey)))
            {
                errors.Add(UnknownKey);
                continue;
            }

            if (!seen.Add(property.Name))
            {
                errors.Add(isRoots ? RootsKey : property.Name);
                continue;
            }

            if (isLegacy)
            {
                string field = LegacyFields[property.Name];
                RootSettings? root = ApplyRoot(merged.Roots.Claude, field, property.Value);
                if (root is null)
                {
                    errors.Add(RootField(RootKinds.Claude, field));
                }
                else
                {
                    merged = merged with { Roots = merged.Roots.With(RootKinds.Claude, root) };
                }

                continue;
            }

            if (isRoots)
            {
                merged = ApplyRoots(merged, property.Value, errors, added, mergeOn);
                continue;
            }

            Settings? next = Apply(merged, property.Name, property.Value);
            if (next is null)
            {
                errors.Add(property.Name);
            }
            else
            {
                merged = next;
            }
        }

        if (!file)
        {
            // A newly added root never starts with auto-merge on: the user turns it on in a later change.
            foreach (string kind in added)
            {
                if (mergeOn.Contains(kind))
                {
                    errors.Add(RootField(kind, "autoMergeTrusted"));
                }

                merged = merged with
                {
                    Roots = merged.Roots.With(kind, merged.Root(kind) with { AutoMergeTrusted = false }),
                };
            }
        }

        return merged;
    }

    /// <summary>Applies a <c>roots</c> object: each key a kind of the table (once), each value an object of
    /// <see cref="RootFieldNames"/> (each once). Collects the kinds whose path changes to a new value in
    /// <paramref name="added"/> and the kinds the object turns auto-merge on for in
    /// <paramref name="mergeOn"/>.</summary>
    private static Settings ApplyRoots(Settings settings, JsonElement value, SortedSet<string> errors,
        HashSet<string> added, HashSet<string> mergeOn)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add(RootsKey);
            return settings;
        }

        HashSet<string> kinds = new(StringComparer.Ordinal);
        foreach (JsonProperty entry in value.EnumerateObject())
        {
            if (!RootKinds.IsKind(entry.Name) || !kinds.Add(entry.Name) || entry.Value.ValueKind != JsonValueKind.Object)
            {
                errors.Add(RootsKey);
                continue;
            }

            string kind = entry.Name;
            RootSettings before = settings.Root(kind);
            RootSettings root = before;
            HashSet<string> seen = new(StringComparer.Ordinal);
            foreach (JsonProperty field in entry.Value.EnumerateObject())
            {
                if (!RootFieldNames.Contains(field.Name, StringComparer.Ordinal) || !seen.Add(field.Name))
                {
                    errors.Add(RootsKey);
                    continue;
                }

                RootSettings? next = ApplyRoot(root, field.Name, field.Value);
                if (next is null)
                {
                    errors.Add(RootField(kind, field.Name));
                    continue;
                }

                root = next;
                if (field.Name == "autoMergeTrusted" && root.AutoMergeTrusted)
                {
                    mergeOn.Add(kind);
                }
            }

            if (root.Path is not null && !string.Equals(root.Path, before.Path, StringComparison.Ordinal))
            {
                added.Add(kind);
            }

            settings = settings with { Roots = settings.Roots.With(kind, root) };
        }

        return settings;
    }

    /// <summary>The fields of <paramref name="settings"/> that break a rule: per root its path, its known projects
    /// and modes (read from that root only), the ranges, the <c>claude</c> path, and <c>enabled</c> only with a
    /// <c>claude</c> path and at least one root.</summary>
    public static IReadOnlyList<string> Check(Settings settings, HostSystem? system = null)
    {
        system ??= HostSystem.Current;
        List<string> errors = [];
        bool anyRoot = false;
        // A root that this system doesn't watch is neither read nor a reason to refuse the rest.
        foreach (string kind in RootKinds.Names.Where(system.Watches))
        {
            RootSettings root = settings.Root(kind);
            bool rootValid = root.Path is null || IsFactoryRoot(root.Path);
            if (!rootValid)
            {
                errors.Add(RootField(kind, "path"));
            }

            anyRoot |= root.Path is not null;
            FactoryInfo info = rootValid ? FactoryInfoReader.Read(root.Path) : FactoryInfo.Empty;
            if (root.Projects is not null
                && (root.Projects.Count == 0
                    || root.Projects.Distinct(StringComparer.Ordinal).Count() != root.Projects.Count
                    || root.Projects.Any(name => !info.Projects.Contains(name, StringComparer.Ordinal))))
            {
                errors.Add(RootField(kind, "projects"));
            }

            if (root.ReviewerMode is not null && !info.Modes.Contains(root.ReviewerMode, StringComparer.Ordinal))
            {
                errors.Add(RootField(kind, "reviewerMode"));
            }
        }

        AddIfOutside(errors, "pollMinutes", settings.PollMinutes, 1, 60);
        AddIfOutside(errors, "quietMinutes", settings.QuietMinutes, 0, 120);
        AddIfOutside(errors, "maxBudgetUsd", settings.MaxBudgetUsd, 0.1, 20);
        AddIfOutside(errors, "brakeFiveHourPercent", settings.BrakeFiveHourPercent, 1, 100);
        AddIfOutside(errors, "brakeSevenDayPercent", settings.BrakeSevenDayPercent, 1, 100);
        AddIfOutside(errors, "brakeFiveHourUsd", settings.BrakeFiveHourUsd, 0.5, 500);
        AddIfOutside(errors, "brakeSevenDayUsd", settings.BrakeSevenDayUsd, 0.5, 500);
        AddIfOutside(errors, "brakeRunsPerHour", settings.BrakeRunsPerHour, 1, 60);
        if (settings.ClaudePath is not null && !IsExecutable(settings.ClaudePath))
        {
            errors.Add(ClaudePathKey);
        }

        if (settings.Enabled && (!anyRoot || (system.HasReviews && settings.ClaudePath is null)))
        {
            errors.Add("enabled");
        }

        return errors;
    }

    /// <summary>True for an absolute path without a <c>..</c> part that is a real folder (not a symlink) holding
    /// the regular files <c>factory/tools/job.py</c> and <c>factory/modes.json</c>. On Windows it needs a drive letter:
    /// what a network path holds is up to another machine.</summary>
    public static bool IsFactoryRoot(string path)
    {
        if (!IsPlainAbsolute(path))
        {
            return false;
        }

        try
        {
            if (OperatingSystem.IsWindows()
                && (!WindowsPrograms.IsDrivePath(path)
                    || FolderHandleWriter.ReadNoFollow(path, ["factory", "tools"], "job.py", 0) is null
                    || FolderHandleWriter.ReadNoFollow(path, ["factory"], "modes.json", 0) is null))
            {
                // A symbolic link or junction at a folder in between counts there too.
                return false;
            }

            DirectoryInfo root = new(path);
            return root.Exists
                && root.LinkTarget is null
                && IsRegularFile(Path.Combine(path, "factory", "tools", "job.py"))
                && IsRegularFile(Path.Combine(path, "factory", "modes.json"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>True for an absolute path without a <c>..</c> part whose final target is a regular file the
    /// user may execute. A symlink is followed (the installer links <c>~/.local/bin/claude</c> to a
    /// version).</summary>
    public static bool IsExecutable(string path)
    {
        return ResolveExecutable(path) is not null;
    }

    /// <summary>The full path of the final target of <paramref name="path"/> when <see cref="IsExecutable"/>
    /// accepts it (the path itself when it is no symlink), else <c>null</c>.</summary>
    public static string? ResolveExecutable(string path)
    {
        if (!IsPlainAbsolute(path))
        {
            return null;
        }

        try
        {
            FileInfo file = new(path);
            FileSystemInfo? target = file.LinkTarget is null ? file : file.ResolveLinkTarget(returnFinalTarget: true);
            if (target is not FileInfo regular || !regular.Exists || regular.LinkTarget is not null)
            {
                return null;
            }

            if (!OperatingSystem.IsWindows()
                && (File.GetUnixFileMode(regular.FullName) & UnixFileMode.UserExecute) == 0)
            {
                return null;
            }

            return regular.FullName;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsPlainAbsolute(string path)
    {
        return path.Length > 0
            && path.Length <= 1024
            && !path.Contains('\0', StringComparison.Ordinal)
            && Path.IsPathFullyQualified(path)
            && !path.Split(['/', '\\']).Contains("..", StringComparer.Ordinal);
    }

    private static bool IsRegularFile(string path)
    {
        FileInfo file = new(path);
        return file.Exists && file.LinkTarget is null;
    }

    private static void AddIfOutside(List<string> errors, string field, double value, double min, double max)
    {
        if (double.IsNaN(value) || value < min || value > max)
        {
            errors.Add(field);
        }
    }

    /// <summary>The settings with one shared field set from JSON, or <c>null</c> for a wrong JSON type.</summary>
    private static Settings? Apply(Settings settings, string name, JsonElement value)
    {
        return name switch
        {
            "enabled" => ReadBool(value) is bool on ? settings with { Enabled = on } : null,
            "pollMinutes" => ReadInt(value) is int poll ? settings with { PollMinutes = poll } : null,
            "quietMinutes" => ReadInt(value) is int quiet ? settings with { QuietMinutes = quiet } : null,
            "maxBudgetUsd" => ReadDouble(value) is double budget ? settings with { MaxBudgetUsd = budget } : null,
            "brakeFiveHourPercent" => ReadInt(value) is int five
                ? settings with { BrakeFiveHourPercent = five } : null,
            "brakeSevenDayPercent" => ReadInt(value) is int seven
                ? settings with { BrakeSevenDayPercent = seven } : null,
            "brakeFiveHourUsd" => ReadDouble(value) is double fiveUsd
                ? settings with { BrakeFiveHourUsd = fiveUsd } : null,
            "brakeSevenDayUsd" => ReadDouble(value) is double sevenUsd
                ? settings with { BrakeSevenDayUsd = sevenUsd } : null,
            "brakeRunsPerHour" => ReadInt(value) is int runs ? settings with { BrakeRunsPerHour = runs } : null,
            ClaudePathKey => ReadText(value, out string? claude) ? settings with { ClaudePath = claude } : null,
            PythonPathKey => ReadText(value, out string? python) ? settings with { PythonPath = python } : null,
            GitPathKey => ReadText(value, out string? git) ? settings with { GitPath = git } : null,
            GhPathKey => ReadText(value, out string? gh) ? settings with { GhPath = gh } : null,
            _ => null,
        };
    }

    /// <summary>The root with one field set from JSON, or <c>null</c> for a wrong JSON type.</summary>
    private static RootSettings? ApplyRoot(RootSettings root, string name, JsonElement value)
    {
        return name switch
        {
            "path" => ReadText(value, out string? path) ? root with { Path = path } : null,
            "projects" => ReadNames(value, out IReadOnlyList<string>? names) ? root with { Projects = names } : null,
            "reviewerMode" => ReadText(value, out string? mode) ? root with { ReviewerMode = mode } : null,
            "autoReviewTrusted" => ReadBool(value) is bool review ? root with { AutoReviewTrusted = review } : null,
            "autoMergeTrusted" => ReadBool(value) is bool merge ? root with { AutoMergeTrusted = merge } : null,
            _ => null,
        };
    }

    private static bool? ReadBool(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static int? ReadInt(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) ? number : null;
    }

    private static double? ReadDouble(JsonElement value)
    {
        return value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out double number)
            && double.IsFinite(number)
                ? number
                : null;
    }

    /// <summary>A string or <c>null</c>; an empty string is a wrong value too.</summary>
    private static bool ReadText(JsonElement value, out string? text)
    {
        text = null;
        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } read)
        {
            return false;
        }

        text = read;
        return true;
    }

    /// <summary>An array of strings or <c>null</c>.</summary>
    private static bool ReadNames(JsonElement value, out IReadOnlyList<string>? names)
    {
        names = null;
        if (value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        if (value.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        List<string> list = [];
        foreach (JsonElement item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            list.Add(item.GetString()!);
        }

        names = list;
        return true;
    }
}
