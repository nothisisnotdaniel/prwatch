namespace PRWatch.Link;

/// <summary>A settings change on its way to the worker: the body's bytes as the client sent them, so the worker alone
/// judges them.</summary>
internal sealed record SettingsCommand
{
    /// <summary>The largest body; the page sends none above it and the worker refuses one.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    public required byte[] Body { get; init; }
}

/// <summary>The worker's answer to a <see cref="SettingsCommand"/>: the saved settings with what their roots offer, or
/// a fixed error code (with the invalid fields for <see cref="SettingsErrors.Invalid"/>).</summary>
internal sealed record SettingsAnswer
{
    public Settings? Saved { get; init; }

    /// <summary>What the roots of <see cref="Saved"/> offer; <c>null</c> when nothing was saved.</summary>
    public RootInfos? Roots { get; init; }

    /// <summary>One of <see cref="SettingsErrors.All"/>, or <c>null</c> for a saved change.</summary>
    public string? Error { get; init; }

    /// <summary>The names of the invalid fields (<see cref="SettingsRules"/>), never a submitted value.</summary>
    public IReadOnlyList<string> Fields { get; init; } = [];
}

/// <summary>The fixed codes of a refused <see cref="SettingsCommand"/>.</summary>
internal static class SettingsErrors
{
    public const string Invalid = "invalid_settings";

    public const string SaveFailed = "save_failed";

    public static readonly string[] All = [Invalid, SaveFailed];
}
