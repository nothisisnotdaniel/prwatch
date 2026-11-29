using System.Diagnostics;
using System.Globalization;

namespace PRWatch;

/// <summary>The environment that lets git reach GitHub over HTTPS with the login <c>gh</c> already uses, shared by the
/// <c>claude</c> run (<see cref="ClaudeReviewRunner"/>) and the check before it (<see cref="RepositoryCheck"/>). It
/// needs no SSH agent, key, passphrase or stored token, so it works while the keychain is locked. The variables route
/// git, they don't confine it: any process of the run can override them.</summary>
internal static class GitAccess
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

    /// <summary>The git variables: no terminal prompt, GitHub's SSH URLs rewritten to HTTPS, every configured
    /// credential helper cleared (so git stores no token) and <c>gh auth git-credential</c> as the only helper, for
    /// <c>https://github.com</c> only. <c>null</c> without an executable <c>gh</c> on <paramref name="path"/> or when
    /// its path holds a <c>'</c> (it is quoted for the shell git runs the helper with).</summary>
    public static IReadOnlyDictionary<string, string>? Variables(string path)
    {
        string? gh = Find("gh", path);
        if (gh is null || gh.Contains('\'', StringComparison.Ordinal))
        {
            return null;
        }

        (string Key, string Value)[] config =
        [
            ("url.https://github.com/.insteadOf", "git@github.com:"),
            ("url.https://github.com/.insteadOf", "ssh://git@github.com/"),
            ("credential.helper", ""),
            ("credential.https://github.com.helper", "!'" + gh + "' auth git-credential"),
        ];
        Dictionary<string, string> variables = new(StringComparer.Ordinal)
        {
            ["GIT_TERMINAL_PROMPT"] = "0",
            ["GIT_CONFIG_COUNT"] = config.Length.ToString(CultureInfo.InvariantCulture),
        };
        for (int index = 0; index < config.Length; index++)
        {
            string suffix = index.ToString(CultureInfo.InvariantCulture);
            variables["GIT_CONFIG_KEY_" + suffix] = config[index].Key;
            variables["GIT_CONFIG_VALUE_" + suffix] = config[index].Value;
        }

        return variables;
    }

    /// <summary>Replaces the whole environment of <paramref name="start"/> with <c>HOME</c> and <c>USER</c> (when
    /// set), <c>TMPDIR</c> (the temp path when unset), <c>PATH</c> (= <see cref="PollRunner.FixedPath"/>) and
    /// <paramref name="variables"/>.</summary>
    public static void SetEnvironment(ProcessStartInfo start, Func<string, string?> readVariable,
        IReadOnlyDictionary<string, string> variables)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(readVariable);
        ArgumentNullException.ThrowIfNull(variables);
        start.Environment.Clear();
        foreach (string name in PollRunner.PassedVariables)
        {
            string? value = readVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                start.Environment[name] = value;
            }
        }

        if (!start.Environment.ContainsKey("TMPDIR"))
        {
            start.Environment["TMPDIR"] = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        }

        start.Environment["PATH"] = PollRunner.FixedPath;
        foreach ((string name, string value) in variables)
        {
            start.Environment[name] = value;
        }
    }
}
