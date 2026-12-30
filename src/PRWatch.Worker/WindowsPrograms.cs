using System.Globalization;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>The folders below which Windows programs are looked up, from the system's known folders and never from a
/// variable. A test gives its own.</summary>
internal sealed record WindowsFolders
{
    public required string ProgramFiles { get; init; }

    public required string LocalAppData { get; init; }

    /// <summary><c>C:\Windows\System32</c>.</summary>
    public required string System { get; init; }

    public static WindowsFolders Known()
    {
        return new WindowsFolders
        {
            ProgramFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            LocalAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            System = Environment.SystemDirectory,
        };
    }
}

/// <summary>What one poll on Windows runs with; a program that isn't found is <c>null</c>.</summary>
internal sealed record PollPrograms
{
    public required string? Python { get; init; }

    public required string? Git { get; init; }

    public required string? Gh { get; init; }

    /// <summary>The system folder: the last one of the poll's <c>PATH</c>, and its working folder. It is outside every
    /// factory root and only administrators write there, so a <c>git.exe</c> planted in a root is never the one that
    /// Windows finds in the working folder.</summary>
    public required string SystemFolder { get; init; }

    /// <summary>The code of the first program that is missing, or <c>null</c>.</summary>
    public string? Missing => Python is null ? StatusError.PythonMissing
        : Git is null ? StatusError.GitMissing
        : Gh is null ? StatusError.GhMissing
        : null;

    /// <summary>The poll's <c>PATH</c>: the folders of git and gh and the system folder, nothing else.</summary>
    public string SearchPath => string.Join(
        ';', new[] { Path.GetDirectoryName(Git), Path.GetDirectoryName(Gh), SystemFolder }.Distinct());
}

/// <summary>Finds python, git and gh on Windows: the file set with the <c>paths</c> command and then only that one, else
/// the first in the usual folders of their installers. Those are below Program Files and the user's
/// <c>%LOCALAPPDATA%</c>; never directly below <c>C:\</c>, where other users can make folders, never in
/// <c>WindowsApps</c> (the Store's stand-ins), and never on the user's <c>PATH</c>.</summary>
internal sealed partial class WindowsPrograms
{
    private static readonly string[] PythonNames = ["python.exe", "python3.exe"];

    private static readonly string[] GitNames = ["git.exe"];

    private static readonly string[] GhNames = ["gh.exe"];

    private readonly WindowsFolders folders;

    private readonly Func<Settings> settings;

    private readonly string? toolPath;

    /// <param name="folders">The known folders.</param>
    /// <param name="settings">Gives the settings of now, asked at every poll.</param>
    /// <param name="toolPath">The checked <c>--ToolPath</c> of a <c>dev</c> build, looked into first for git and
    /// gh.</param>
    public WindowsPrograms(WindowsFolders folders, Func<Settings> settings, string? toolPath)
    {
        ArgumentNullException.ThrowIfNull(folders);
        ArgumentNullException.ThrowIfNull(settings);
        this.folders = folders;
        this.settings = settings;
        this.toolPath = toolPath;
    }

    public PollPrograms Look()
    {
        Settings now = settings();
        string?[] tools = [toolPath];
        return new PollPrograms
        {
            Python = Find(now.PythonPath, PythonNames, PythonFolders()),
            Git = Find(now.GitPath, GitNames,
            [
                .. tools, Path.Combine(folders.ProgramFiles, "Git", "cmd"),
                Path.Combine(folders.LocalAppData, "Programs", "Git", "cmd"),
            ]),
            Gh = Find(now.GhPath, GhNames,
            [
                .. tools, Path.Combine(folders.ProgramFiles, "GitHub CLI"),
                Path.Combine(folders.LocalAppData, "Programs", "GitHub CLI"),
            ]),
            SystemFolder = folders.System,
        };
    }

    /// <summary>The file names the <c>paths</c> option takes, or <c>null</c> for an option of another path.</summary>
    public static string[]? NamesOf(string option)
    {
        return option switch
        {
            PathsCommand.PythonOption => PythonNames,
            PathsCommand.GitOption => GitNames,
            PathsCommand.GhOption => GhNames,
            _ => null,
        };
    }

    /// <summary>The path that <paramref name="settings"/> hold for the <c>paths</c> option.</summary>
    public static string? SetPath(Settings settings, string option)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return option switch
        {
            PathsCommand.PythonOption => settings.PythonPath,
            PathsCommand.GitOption => settings.GitPath,
            PathsCommand.GhOption => settings.GhPath,
            _ => throw new ArgumentException("no program option", nameof(option)),
        };
    }

    /// <summary>These settings with <paramref name="path"/> for the <c>paths</c> option.</summary>
    public static Settings WithPath(Settings settings, string option, string? path)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return option switch
        {
            PathsCommand.PythonOption => settings with { PythonPath = path },
            PathsCommand.GitOption => settings with { GitPath = path },
            PathsCommand.GhOption => settings with { GhPath = path },
            _ => throw new ArgumentException("no program option", nameof(option)),
        };
    }

    /// <summary>True for the full drive path of a regular file with one of these names. A link is refused, and so are
    /// the Store's stand-ins and a folder name that would split the poll's <c>PATH</c>.</summary>
    public static bool IsProgram(string path, string[] names)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(names);
        // Off Windows only a test asks, with paths of its own system.
        bool isFull = OperatingSystem.IsWindows() ? IsDrivePath(path) : Path.IsPathFullyQualified(path);
        string[] parts = path.Split(['/', '\\']);
        if (!isFull
            || path.Length > 1024
            || path.IndexOfAny(['\0', ';', '"']) >= 0
            || parts.Contains("..", StringComparer.Ordinal)
            || parts.Contains("WindowsApps", StringComparer.OrdinalIgnoreCase)
            || !names.Contains(parts[^1], StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            FileAttributes attributes = File.GetAttributes(path);
            return (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>True for <c>X:\…</c>: no network path, no device path and no path of the drive's current
    /// folder.</summary>
    internal static bool IsDrivePath(string path)
    {
        return path.Length > 3
            && char.IsAsciiLetter(path[0])
            && path[1] == ':'
            && path[2] is '\\' or '/'
            && path.IndexOf(':', 2) < 0;
    }

    private static string? Find(string? set, string[] names, IEnumerable<string?> usual)
    {
        if (set is not null)
        {
            return IsProgram(set, names) ? set : null;
        }

        return usual.OfType<string>()
            .Select(folder => Path.Combine(folder, names[0]))
            .FirstOrDefault(file => IsProgram(file, names));
    }

    /// <summary>The folders of python.org's installer and of its install manager, the newest version first.</summary>
    private IEnumerable<string> PythonFolders()
    {
        return
        [
            .. Versions(Path.Combine(folders.LocalAppData, "Programs", "Python")),
            .. Versions(Path.Combine(folders.LocalAppData, "Python")),
            .. Versions(folders.ProgramFiles),
        ];
    }

    private static IEnumerable<string> Versions(string parent)
    {
        try
        {
            return
            [
                .. new DirectoryInfo(parent).EnumerateDirectories()
                    .Select(folder => (folder.FullName, Match: PythonFolder().Match(folder.Name)))
                    .Where(entry => entry.Match.Success)
                    .OrderByDescending(entry => int.Parse(entry.Match.Groups[1].Value, CultureInfo.InvariantCulture))
                    .ThenBy(entry => entry.FullName, StringComparer.Ordinal)
                    .Select(entry => entry.FullName),
            ];
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException)
        {
            return [];
        }
    }

    /// <summary><c>Python313</c> or <c>pythoncore-3.14-64</c>; not the 32-bit and Arm folders beside them.</summary>
    [GeneratedRegex("^(?:Python3|pythoncore-3\\.)([0-9]{1,3})(?:-64)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PythonFolder();
}
