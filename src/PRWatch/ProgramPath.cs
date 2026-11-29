namespace PRWatch;

/// <summary>Finds the programs PRWatch starts or names.</summary>
internal static class ProgramPath
{
    /// <summary>The first executable <paramref name="program"/> in the absolute folders of <paramref name="path"/>, or
    /// <c>null</c>.</summary>
    public static string? Find(string program, string path)
    {
        ArgumentNullException.ThrowIfNull(program);
        ArgumentNullException.ThrowIfNull(path);
        foreach (string folder in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!Path.IsPathFullyQualified(folder))
            {
                continue;
            }

            string candidate = Path.Combine(folder, program);
            if (SettingsRules.IsExecutable(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
