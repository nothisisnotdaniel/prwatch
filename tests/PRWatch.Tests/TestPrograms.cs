namespace PRWatch.Tests;

/// <summary>Finds the programs that the tests themselves start (<c>node</c>, <c>python</c>, <c>dotnet</c>).</summary>
internal static class TestPrograms
{
    /// <summary>The first <paramref name="program"/> in the folders of <paramref name="path"/> (default: this process's
    /// <c>PATH</c>), or <c>null</c>. On Windows it is the <c>.exe</c>, and never the Store's stand-in.</summary>
    public static string? Find(string program, string? path = null)
    {
        path ??= Environment.GetEnvironmentVariable("PATH") ?? "";
        if (!OperatingSystem.IsWindows())
        {
            return ProgramPath.Find(program, path);
        }

        return path.Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Where(folder => Path.IsPathFullyQualified(folder)
                && !folder.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase))
            .Select(folder => Path.Combine(folder, program + ".exe"))
            .FirstOrDefault(File.Exists);
    }
}
