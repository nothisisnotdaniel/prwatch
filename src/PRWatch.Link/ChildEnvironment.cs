namespace PRWatch;

/// <summary>What the page server gives the worker, and the worker its own children, of the environment.</summary>
internal static class ChildEnvironment
{
    /// <summary>ControlRoom's <c>FIXED_PATH</c>: the <c>PATH</c> of every child.</summary>
    public const string FixedPath = "/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin";

    /// <summary>The variables passed on from the program's own environment.</summary>
    public static readonly string[] PassedVariables = ["HOME", "USER", "TMPDIR"];

    /// <summary>The variables passed on on Windows. The <c>PATH</c> there is the system folder, for the poll after the
    /// folders of git and gh.</summary>
    public static readonly string[] WindowsVariables =
        ["SystemRoot", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP"];
}
