using System.Text.Json.Serialization;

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

    /// <summary>The <c>python.exe</c> of the poll on Windows; <c>null</c>: looked up in its usual folders. It and the
    /// two below exist only there, so they are left out of the file while they are unset.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PythonPath { get; init; }

    /// <summary>The <c>git.exe</c> of the poll on Windows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GitPath { get; init; }

    /// <summary>The <c>gh.exe</c> of the poll on Windows.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? GhPath { get; init; }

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

/// <summary>What a valid factory root offers: the project names (RoomKit's <c>ProjectFinder</c> plus
/// <c>factory</c>), the mode names of <c>factory/modes.json</c>, its <c>default</c> mode and each mode's
/// <c>reviewer-code</c> model. <see cref="Empty"/> when the root is unset or invalid.</summary>
internal sealed record FactoryInfo(
    IReadOnlyList<string> Projects,
    IReadOnlyList<string> Modes,
    string? DefaultMode,
    IReadOnlyDictionary<string, string?> ReviewerModels)
{
    public const string FactoryProject = "factory";

    public static readonly FactoryInfo Empty = new([], [], null, new Dictionary<string, string?>());
}
