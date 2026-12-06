using System.Text.Json;

namespace PRWatch;

/// <summary>PRWatch's settings (<c>prwatch-settings.json</c> in the data folder): the shared fields and one
/// <see cref="RootSettings"/> per kind of <see cref="RootKinds"/> (<see cref="Roots"/>).</summary>
internal sealed record Settings
{
    public bool Enabled { get; init; }

    public RootsSettings Roots { get; init; } = new();

    public int PollMinutes { get; init; } = 5;

    public int QuietMinutes { get; init; } = 10;

    public double MaxBudgetUsd { get; init; } = 2.0;

    public int BrakeFiveHourPercent { get; init; } = 60;

    public int BrakeSevenDayPercent { get; init; } = 80;

    public double BrakeFiveHourUsd { get; init; } = 5.0;

    public double BrakeSevenDayUsd { get; init; } = 25.0;

    public int BrakeRunsPerHour { get; init; } = 3;

    public string? ClaudePath { get; init; }

    /// <summary>The defaults, with <c>roots.claude.path</c> from the config value <c>FactoryRoot</c> (or
    /// none).</summary>
    public static Settings Defaults(string? configuredFactoryRoot)
    {
        return new Settings
        {
            Roots = new RootsSettings
            {
                Claude = new RootSettings
                {
                    Path = string.IsNullOrEmpty(configuredFactoryRoot) ? null : configuredFactoryRoot,
                },
            },
        };
    }

    /// <summary>The settings of the root of <paramref name="kind"/> (<see cref="RootsSettings.Get"/>).</summary>
    public RootSettings Root(string kind)
    {
        return Roots.Get(kind);
    }
}

/// <summary>The settings of one root: its path (<c>null</c> while unset), the chosen projects (<c>null</c>: every
/// discovered project), the reviewer mode (<c>null</c>: the root's <c>default</c> mode), auto-review and auto-merge
/// of trusted authors.</summary>
internal sealed record RootSettings
{
    public string? Path { get; init; }

    public IReadOnlyList<string>? Projects { get; init; }

    public string? ReviewerMode { get; init; }

    public bool AutoReviewTrusted { get; init; } = true;

    public bool AutoMergeTrusted { get; init; }
}

/// <summary>One <see cref="RootSettings"/> per kind of <see cref="RootKinds"/>; serialized as
/// <c>{"claude":{…},"game":{…}}</c>.</summary>
internal sealed record RootsSettings
{
    public RootSettings Claude { get; init; } = new();

    public RootSettings Game { get; init; } = new();

    /// <summary>The settings of <paramref name="kind"/>; throws for a kind outside the table.</summary>
    public RootSettings Get(string kind)
    {
        return kind switch
        {
            RootKinds.Claude => Claude,
            RootKinds.Game => Game,
            _ => throw new ArgumentException("unknown root kind", nameof(kind)),
        };
    }

    /// <summary>These settings with <paramref name="kind"/>'s replaced; throws for a kind outside the table.</summary>
    public RootsSettings With(string kind, RootSettings value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return kind switch
        {
            RootKinds.Claude => this with { Claude = value },
            RootKinds.Game => this with { Game = value },
            _ => throw new ArgumentException("unknown root kind", nameof(kind)),
        };
    }
}

/// <summary>What a valid factory root offers: the project names (<see cref="ProjectFinder"/> plus
/// <c>factory</c>), the mode names of <c>factory/modes.json</c>, its <c>default</c> mode and each mode's
/// <c>reviewer-code</c> model. <see cref="Empty"/> when the root is unset or invalid.</summary>
internal sealed record FactoryInfo(
    IReadOnlyList<string> Projects,
    IReadOnlyList<string> Modes,
    string? DefaultMode,
    IReadOnlyDictionary<string, string?> ReviewerModels)
{
    public const string FactoryProject = "factory";

    public const long MaxModesBytes = 256 * 1024;

    public static readonly FactoryInfo Empty = new([], [], null, new Dictionary<string, string?>());

    /// <summary>Reads the root when <see cref="SettingsRules.IsFactoryRoot"/> accepts it, else
    /// <see cref="Empty"/>. A <c>modes.json</c> that can't be read gives the projects and no modes.</summary>
    public static FactoryInfo Read(string? root)
    {
        if (root is null || !SettingsRules.IsFactoryRoot(root))
        {
            return Empty;
        }

        List<string> projects = [.. ProjectFinder.Find(root).Select(project => project.Name), FactoryProject];
        projects.Sort(StringComparer.OrdinalIgnoreCase);
        List<string> modes = [];
        Dictionary<string, string?> models = new(StringComparer.Ordinal);
        string? defaultMode = null;
        string? text = SafeFileReader.ReadText(Path.Combine(root, "factory", "modes.json"), MaxModesBytes);
        if (text is not null)
        {
            try
            {
                using JsonDocument document = JsonDocument.Parse(text);
                JsonElement top = document.RootElement;
                if (top.ValueKind == JsonValueKind.Object
                    && top.TryGetProperty("modes", out JsonElement all)
                    && all.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty mode in EnumerateModes(all))
                    {
                        modes.Add(mode.Name);
                        models[mode.Name] = ReviewerModel(mode.Value);
                    }

                    if (top.TryGetProperty("default", out JsonElement value)
                        && value.ValueKind == JsonValueKind.String
                        && models.ContainsKey(value.GetString()!))
                    {
                        defaultMode = value.GetString();
                    }
                }
            }
            catch (JsonException)
            {
                modes.Clear();
                models.Clear();
            }
        }

        modes.Sort(StringComparer.Ordinal);
        return new FactoryInfo(projects, modes, defaultMode, models);
    }

    private static IEnumerable<JsonProperty> EnumerateModes(JsonElement all)
    {
        return all.EnumerateObject().Where(mode => mode.Value.ValueKind == JsonValueKind.Object);
    }

    private static string? ReviewerModel(JsonElement mode)
    {
        return mode.TryGetProperty("models", out JsonElement models)
            && models.ValueKind == JsonValueKind.Object
            && models.TryGetProperty("reviewer-code", out JsonElement model)
            && model.ValueKind == JsonValueKind.String
                ? model.GetString()
                : null;
    }
}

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

    /// <summary>The top-level fields.</summary>
    public static readonly string[] FieldNames =
    [
        "enabled", RootsKey, "pollMinutes", "quietMinutes", "maxBudgetUsd", "brakeFiveHourPercent",
        "brakeSevenDayPercent", "brakeFiveHourUsd", "brakeSevenDayUsd", "brakeRunsPerHour", "claudePath",
    ];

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
    /// settings. A root whose <c>path</c> the object sets to a new value is a newly added root: its
    /// <c>autoMergeTrusted</c> becomes false, and the object may not turn it on in the same change
    /// (<c>roots.&lt;kind&gt;.autoMergeTrusted</c>). Returns the merged settings, or <c>null</c> with the sorted
    /// field names in <paramref name="fields"/>.</summary>
    public static Settings? Merge(Settings current, JsonElement body, out IReadOnlyList<string> fields)
    {
        return Merge(current, body, file: false, legacy: false, out fields);
    }

    /// <summary>Reads a settings file onto <paramref name="defaults"/>: the new shape (with <c>roots</c>), or the
    /// old one (no <c>roots</c>: <c>factoryRoot</c>, <c>projects</c>, <c>reviewerMode</c>,
    /// <c>autoReviewTrusted</c> and <c>autoMergeTrusted</c> become <c>roots.claude</c>; <paramref name="migrated"/>
    /// true). A file with <c>roots</c> and any of the old root fields is invalid (<c>null</c>).</summary>
    public static Settings? MergeFile(Settings defaults, JsonElement body, out bool migrated)
    {
        migrated = body.ValueKind == JsonValueKind.Object && !body.TryGetProperty(RootsKey, out _);
        return Merge(defaults, body, file: true, legacy: migrated, out _);
    }

    private static Settings? Merge(Settings current, JsonElement body, bool file, bool legacy,
        out IReadOnlyList<string> fields)
    {
        SortedSet<string> errors = new(StringComparer.Ordinal);
        if (body.ValueKind != JsonValueKind.Object)
        {
            fields = [];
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
            if (!isLegacy && (!FieldNames.Contains(property.Name, StringComparer.Ordinal)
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

        foreach (string field in Check(merged))
        {
            errors.Add(field);
        }

        fields = [.. errors];
        return errors.Count == 0 ? merged : null;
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
    public static IReadOnlyList<string> Check(Settings settings)
    {
        List<string> errors = [];
        bool anyRoot = false;
        foreach (string kind in RootKinds.Names)
        {
            RootSettings root = settings.Root(kind);
            bool rootValid = root.Path is null || IsFactoryRoot(root.Path);
            if (!rootValid)
            {
                errors.Add(RootField(kind, "path"));
            }

            anyRoot |= root.Path is not null;
            FactoryInfo info = rootValid ? FactoryInfo.Read(root.Path) : FactoryInfo.Empty;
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
        AddIfOutside(errors, "brakeRunsPerHour", settings.BrakeRunsPerHour, 1, 10);
        if (settings.ClaudePath is not null && !IsExecutable(settings.ClaudePath))
        {
            errors.Add("claudePath");
        }

        if (settings.Enabled && (!anyRoot || settings.ClaudePath is null))
        {
            errors.Add("enabled");
        }

        return errors;
    }

    /// <summary>True for an absolute path without a <c>..</c> part that is a real folder (not a symlink) holding
    /// the regular files <c>factory/tools/job.py</c> and <c>factory/modes.json</c>.</summary>
    public static bool IsFactoryRoot(string path)
    {
        if (!IsPlainAbsolute(path))
        {
            return false;
        }

        try
        {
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
            "claudePath" => ReadText(value, out string? claude) ? settings with { ClaudePath = claude } : null,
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
