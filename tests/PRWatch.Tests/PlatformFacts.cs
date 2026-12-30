namespace PRWatch.Tests;

/// <summary>Why a test doesn't run on a system: every skipped test names one of these, so the run's summary shows it
/// (a test that returned early would count as passed). <see cref="PlatformSkipTests"/> refuses both a silent return and
/// a skip without a reason.</summary>
internal static class SkipReasons
{
    public const string MacPrograms = "Runs the Mac's programs (python, git or shell scripts in the Mac's folders).";

    public const string MacPaths = "Uses paths that only the Mac has.";

    public const string Reviews = "Reviews don't work on Windows yet (#149).";

    public const string Taps = "Actions from the page don't work on Windows yet (#150).";

    public const string Updates = "PRWatch can't be installed or updated on Windows yet (#151).";

    public const string Remote = "Pairing with another machine doesn't work on Windows.";

    public const string UnixFiles = "Checks Unix file modes, links or pipes; WindowsFilesTests has the Windows checks.";

    public const string MacScripts = "Runs a script that is only for the Mac.";

    public const string WindowsOnly = "Needs Windows.";

    public const string NoLinks = "This Windows account can't make links.";
}

/// <summary>A test that is skipped on Windows, with its reason.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NotWindowsFactAttribute : FactAttribute
{
    public NotWindowsFactAttribute(string reason)
    {
        Skip = OperatingSystem.IsWindows() ? reason : null;
    }
}

/// <summary>A theory that is skipped on Windows, with its reason.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class NotWindowsTheoryAttribute : TheoryAttribute
{
    public NotWindowsTheoryAttribute(string reason)
    {
        Skip = OperatingSystem.IsWindows() ? reason : null;
    }
}

/// <summary>A test that runs only on macOS, with the reason.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MacFactAttribute : FactAttribute
{
    public MacFactAttribute(string reason)
    {
        Skip = OperatingSystem.IsMacOS() ? null : reason;
    }
}

/// <summary>A theory that runs only on macOS, with the reason.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class MacTheoryAttribute : TheoryAttribute
{
    public MacTheoryAttribute(string reason)
    {
        Skip = OperatingSystem.IsMacOS() ? null : reason;
    }
}

/// <summary>A test that needs Windows itself.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        Skip = OperatingSystem.IsWindows() ? null : SkipReasons.WindowsOnly;
    }
}

/// <summary>A theory that needs Windows itself.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsTheoryAttribute : TheoryAttribute
{
    public WindowsTheoryAttribute()
    {
        Skip = OperatingSystem.IsWindows() ? null : SkipReasons.WindowsOnly;
    }
}

/// <summary>A theory that needs Windows and a symbolic link. A normal account may not make one; on GitHub's machine it
/// can, so there the test runs and fails instead of being skipped.</summary>
[AttributeUsage(AttributeTargets.Method)]
internal sealed class WindowsLinkTheoryAttribute : TheoryAttribute
{
    public WindowsLinkTheoryAttribute()
    {
        Skip = !OperatingSystem.IsWindows() ? SkipReasons.WindowsOnly
            : OnGitHub || CanLink.Value ? null
            : SkipReasons.NoLinks;
    }

    private static readonly Lazy<bool> CanLink = new(TryLink);

    private static bool OnGitHub => Environment.GetEnvironmentVariable("GITHUB_ACTIONS") == "true";

    private static bool TryLink()
    {
        string folder = Directory.CreateTempSubdirectory("prwatch-link-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "target"), "x");
            File.CreateSymbolicLink(Path.Combine(folder, "link"), Path.Combine(folder, "target"));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
