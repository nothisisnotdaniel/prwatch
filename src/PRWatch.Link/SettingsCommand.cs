namespace PRWatch.Link;

/// <summary>A settings change on its way to the worker: the body's bytes as the client sent them, so the worker alone
/// judges them.</summary>
internal sealed record SettingsCommand
{
    /// <summary>The largest body; the page sends none above it and the worker refuses one.</summary>
    public const int MaxBodyBytes = 16 * 1024;

    public required byte[] Body { get; init; }

    /// <summary>True for the switch-off that "Turn all off" sends to every machine, which needs no Face ID until #157.
    /// It is only the page server's word, no protection: the worker can't check it, so it takes it from a page server
    /// elsewhere alone and only with <c>{"enabled":false}</c>.</summary>
    public bool AllOff { get; init; }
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

    /// <summary>The body names a folder path or the <c>claude</c> program; only the command <c>paths</c> on the worker's
    /// machine changes them.</summary>
    public const string PathsOnlyOnMachine = "paths_only_on_machine";

    /// <summary>A page server on another machine asked, without Face ID, for more than switching PRWatch off.</summary>
    public const string RemoteSettings = "remote_settings";

    // A change that Face ID must confirm is refused with a tap's codes.
    public const string DevicesUnreadable = RequestErrors.DevicesUnreadable;

    public const string NoAddress = RequestErrors.NoAddress;

    public const string NoDevice = RequestErrors.NoDevice;

    public const string MachineIdUnusable = RequestErrors.MachineIdUnusable;

    public const string FaceIdRequired = RequestErrors.FaceIdRequired;

    public const string FaceIdExpired = RequestErrors.FaceIdExpired;

    public const string FaceIdRefused = RequestErrors.FaceIdRefused;

    public static readonly string[] All =
    [
        Invalid, SaveFailed, PathsOnlyOnMachine, RemoteSettings, DevicesUnreadable, NoAddress, NoDevice,
        MachineIdUnusable, FaceIdRequired, FaceIdExpired, FaceIdRefused,
    ];
}
