namespace PRWatch;

/// <summary>What the page server gives the worker, and the worker its own children, of the environment.</summary>
internal static class ChildEnvironment
{
    /// <summary>ControlRoom's <c>FIXED_PATH</c>: the <c>PATH</c> of every child.</summary>
    public const string FixedPath = "/usr/local/share/dotnet:/opt/homebrew/bin:/usr/local/bin:/usr/bin:/bin:/usr/sbin:/sbin";

    /// <summary>The variables passed on from the program's own environment.</summary>
    public static readonly string[] PassedVariables = ["HOME", "USER", "TMPDIR"];
}
