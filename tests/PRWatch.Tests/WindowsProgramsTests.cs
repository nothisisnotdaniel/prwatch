using System.Text.Json;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Finding python, git and gh on Windows (<see cref="WindowsPrograms"/>) and setting them with the command
/// <c>paths</c>. Runs on both systems: the known folders are folders of the test's own temp folder.</summary>
public sealed class WindowsProgramsTests : IDisposable
{
    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-programs-").FullName;

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private string LocalAppData => Path.Combine(folder, "local");

    private string ProgramFiles => Path.Combine(folder, "programs");

    private string SystemFolder => Path.Combine(folder, "system");

    private string Data => Path.Combine(folder, "data");

    private WindowsFolders Folders => new()
    {
        ProgramFiles = ProgramFiles,
        LocalAppData = LocalAppData,
        System = SystemFolder,
    };

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    // --- the usual folders ---------------------------------------------------------------------------

    /// <summary>AC-2: each usual folder of python.org's installer and its install manager, with the newest version first
    /// (3.9 is older than 3.14).</summary>
    [Fact]
    public void Python_IsTheNewestOfTheUsualFolders()
    {
        string all = Program(ProgramFiles, "Python315", "python.exe");
        Assert.Equal(all, Look().Python);
        string managed = Program(LocalAppData, "Python/pythoncore-3.14-64", "python.exe");
        Assert.Equal(managed, Look().Python);
        Program(LocalAppData, "Programs/Python/Python39", "python.exe");
        string newest = Program(LocalAppData, "Programs/Python/Python314", "python.exe");
        Program(LocalAppData, "Programs/Python/Python313", "python.exe");
        Program(LocalAppData, "Programs/Python/Python399-32", "python.exe");
        Program(LocalAppData, "Programs/Python/Python27", "python.exe");

        Assert.Equal(newest, Look().Python);
    }

    [Fact]
    public void GitAndGh_AreInTheirInstallersFolders_WithTheToolPathFirst()
    {
        string userGit = Program(LocalAppData, "Programs/Git/cmd", "git.exe");
        string userGh = Program(LocalAppData, "Programs/GitHub CLI", "gh.exe");
        Assert.Equal((userGit, userGh), (Look().Git, Look().Gh));
        string git = Program(ProgramFiles, "Git/cmd", "git.exe");
        string gh = Program(ProgramFiles, "GitHub CLI", "gh.exe");
        Assert.Equal((git, gh), (Look().Git, Look().Gh));

        string tools = Path.Combine(folder, "tools");
        string toolGit = Program(tools, "", "git.exe");
        PollPrograms found = Look(toolPath: tools);

        Assert.Equal((toolGit, gh), (found.Git, found.Gh));
        Assert.Equal(string.Join(';', tools, Path.GetDirectoryName(gh), SystemFolder), found.SearchPath);
    }

    /// <summary>AC-2: a path that is set is the only one looked at, so a program that is gone is missing and no other one
    /// runs in its place.</summary>
    [Fact]
    public void ASetPath_IsTheOnlyOne()
    {
        Install();
        string own = Program(folder, "own", "python3.exe");

        Assert.Equal(own, Look(new() { PythonPath = own }).Python);
        PollPrograms gone = Look(new() { GitPath = Path.Combine(folder, "gone", "git.exe") });
        Assert.Null(gone.Git);
        Assert.Equal(StatusError.GitMissing, gone.Missing);
    }

    /// <summary>AC-6: a set program in a factory root is missing, also when the root was set after it, for a kind that
    /// isn't watched on Windows, and in another case; a folder whose name only begins like the root's is outside.</summary>
    [Theory]
    [InlineData(RootKinds.Claude, "root/tools", false)]
    [InlineData(RootKinds.Game, "root/tools", false)]
    [InlineData(RootKinds.Claude, "ROOT/tools", false)]
    [InlineData(RootKinds.Claude, "root", false)]
    [InlineData(RootKinds.Claude, "root-tools", true)]
    public void ASetProgram_InARoot_IsMissing(string kind, string below, bool expected)
    {
        Install();
        string git = Program(folder, below, "git.exe");
        Settings settings = new() { GitPath = git };
        Assert.Equal(git, Look(settings).Git);

        RootSettings root = new() { Path = Path.Combine(folder, "root") };
        PollPrograms found = Look(settings with { Roots = settings.Roots.With(kind, root) });

        Assert.Equal(expected ? git : null, found.Git);
        Assert.Equal(expected ? null : StatusError.GitMissing, found.Missing);
    }

    /// <summary>AC-6: nor is one of the usual folders taken when it lies in a root.</summary>
    [Fact]
    public void AUsualFolder_InARoot_IsSkipped()
    {
        Install();
        string user = Program(LocalAppData, "Programs/Git/cmd", "git.exe");

        Assert.Equal(user, Look(Settings.Defaults(ProgramFiles)).Git);
    }

    [Fact]
    public void Missing_NamesTheFirstProgramThatIsNotFound()
    {
        Assert.Equal(StatusError.PythonMissing, Look().Missing);
        Program(LocalAppData, "Programs/Python/Python314", "python.exe");
        Assert.Equal(StatusError.GitMissing, Look().Missing);
        Program(ProgramFiles, "Git/cmd", "git.exe");
        Assert.Equal(StatusError.GhMissing, Look().Missing);
        Program(ProgramFiles, "GitHub CLI", "gh.exe");
        Assert.Null(Look().Missing);
    }

    /// <summary>The Store's stand-ins, a script and a folder that would split the <c>PATH</c> are no programs.</summary>
    [Fact]
    public void WhatIsNoProgram_IsRefused()
    {
        string[] names = ["git.exe"];
        Assert.True(WindowsPrograms.IsProgram(Program(folder, "good", "git.exe"), names));
        Assert.False(WindowsPrograms.IsProgram(Program(folder, "Microsoft/WindowsApps", "git.exe"), names));
        Assert.False(WindowsPrograms.IsProgram(Program(folder, "a;b", "git.exe"), names));
        Assert.False(WindowsPrograms.IsProgram(Program(folder, "good", "git.cmd"), names));
        Assert.False(WindowsPrograms.IsProgram(Path.Combine(folder, "good", "..", "good", "git.exe"), names));
        Assert.False(WindowsPrograms.IsProgram("git.exe", names));
        Directory.CreateDirectory(Path.Combine(folder, "folder", "git.exe"));
        Assert.False(WindowsPrograms.IsProgram(Path.Combine(folder, "folder", "git.exe"), names));
    }

    [Theory]
    [InlineData(@"C:\Git\cmd\git.exe", true)]
    [InlineData("C:/Git/cmd/git.exe", true)]
    [InlineData(@"\\server\share\git.exe", false)]
    [InlineData(@"\\?\C:\Git\git.exe", false)]
    [InlineData(@"C:git.exe", false)]
    [InlineData(@"\Git\git.exe", false)]
    [InlineData(@"C:\Git\git.exe:stream", false)]
    public void OnlyAPathOnADrive_IsOne(string path, bool expected)
    {
        Assert.Equal(expected, WindowsPrograms.IsDrivePath(path));
    }

    // --- paths ---------------------------------------------------------------------------------------

    /// <summary>AC-7: <c>paths</c> sets each program, shows it before it asks, and <c>none</c> removes it.</summary>
    [Theory]
    [InlineData("--python-program", "python.exe", "Python program")]
    [InlineData("--git-program", "git.exe", "git program")]
    [InlineData("--gh-program", "gh.exe", "gh program")]
    public void Paths_SetsAProgram_AndNoneRemovesIt(string option, string name, string label)
    {
        string root = TestFactoryRoot.Create(folder);
        string program = Program(folder, "own", name);

        (int code, string shown) = Paths(HostSystem.Windows, "--claude-root", root, option, program);

        Assert.Equal(0, code);
        Assert.Contains(label, shown, StringComparison.Ordinal);
        Assert.Contains("  new: " + program + "\n", shown, StringComparison.Ordinal);
        Assert.Equal(program, WindowsPrograms.SetPath(Stored(), option));
        Assert.Equal(0, Paths(HostSystem.Windows, option, "none").Code);
        Assert.Null(WindowsPrograms.SetPath(Stored(), option));
        Assert.Equal(root, Stored().Roots.Claude.Path);
    }

    [Fact]
    public void Paths_RefusesAnotherProgram_AndSaysWhichItNeeds()
    {
        string root = TestFactoryRoot.Create(folder);

        (int code, string shown) = Paths(
            HostSystem.Windows, "--claude-root", root, "--git-program", Program(folder, "own", "bash.exe"));

        Assert.Equal(1, code);
        Assert.Equal("--git-program must be the full path of git.exe" + PathsCommand.BadWindowsProgramText,
            shown.TrimEnd());
        Assert.False(Directory.Exists(Data));
    }

    /// <summary>AC-6: a program in the root is refused, whether the root is stored, given with it or given later.</summary>
    [Theory]
    [InlineData("--python-program", "python.exe")]
    [InlineData("--git-program", "git.exe")]
    [InlineData("--gh-program", "gh.exe")]
    public void Paths_RefusesAProgramInTheRoot(string option, string name)
    {
        string root = TestFactoryRoot.Create(folder);
        string program = Program(root, "tools", name);
        string refusal = option + PathsCommand.ProgramInRootText;

        Assert.Equal((1, refusal), Trimmed(Paths(HostSystem.Windows, "--claude-root", root, option, program)));
        Assert.False(Directory.Exists(Data));

        Assert.Equal(0, Paths(HostSystem.Windows, "--claude-root", root).Code);
        Assert.Equal((1, refusal), Trimmed(Paths(HostSystem.Windows, option, program)));
        Assert.Null(WindowsPrograms.SetPath(Stored(), option));

        Assert.Equal(0, Paths(HostSystem.Windows, "--claude-root", "none", option, program).Code);
        Assert.Equal((1, option + PathsCommand.SetProgramInRootText),
            Trimmed(Paths(HostSystem.Windows, "--claude-root", root)));
        Assert.Null(Stored().Roots.Claude.Path);
    }

    [Fact]
    public void Paths_RefusesARoot_AndSaysThatItNeedsADrive()
    {
        Assert.Equal((1, "--claude-root" + PathsCommand.BadWindowsRootText),
            Trimmed(Paths(HostSystem.Windows, "--claude-root", "relative")));
        Assert.False(Directory.Exists(Data));
    }

    /// <summary>AC-18: the Mac doesn't know the three options.</summary>
    [Theory]
    [InlineData("--python-program")]
    [InlineData("--git-program")]
    [InlineData("--gh-program")]
    public void OnTheMac_TheOptionsAreUnknown(string option)
    {
        (int code, string shown) = Paths(HostSystem.Mac, option, "none");

        Assert.Equal(DevOptions.RefusedExitCode, code);
        Assert.Equal(PathsCommand.Usage, shown.TrimEnd().ReplaceLineEndings("\n"));
        Assert.DoesNotContain(option, PathsCommand.Usage, StringComparison.Ordinal);
    }

    /// <summary>AC-18: nor does the Mac's settings file or page change know the three fields.</summary>
    [Fact]
    public void OnTheMac_TheFieldsAreUnknown()
    {
        using JsonDocument body = JsonDocument.Parse("{\"gitPath\":null}");

        Assert.Null(SettingsRules.Merge(
            Settings.Defaults(null), body.RootElement, out IReadOnlyList<string> fields, HostSystem.Mac));
        Assert.Equal([SettingsRules.UnknownKey], fields);
        Assert.False(SettingsRules.NamesPath(body.RootElement, HostSystem.Mac));
        Assert.True(SettingsRules.NamesPath(body.RootElement, HostSystem.Windows));
    }

    /// <summary>AC-14: a Game Factory root is refused with the fixed text, and nothing is written.</summary>
    [Fact]
    public void Paths_WithAGameRoot_IsRefused()
    {
        (int code, string shown) = Paths(HostSystem.Windows,
            "--claude-root", TestFactoryRoot.Create(folder), "--game-root", TestFactoryRoot.CreateGame(folder));

        Assert.Equal((1, "The Game Factory doesn't work on Windows yet."), (code, shown.TrimEnd()));
        Assert.False(Directory.Exists(Data));
    }

    /// <summary>AC-15: on Windows watching needs only the Claude root; the Mac needs the program too.</summary>
    [Fact]
    public void Watching_NeedsNoClaudeProgram_OnWindowsOnly()
    {
        Settings on = Settings.Defaults(TestFactoryRoot.Create(folder)) with { Enabled = true };

        Assert.Empty(SettingsRules.Check(on, HostSystem.Windows));
        Assert.Equal(["enabled"], SettingsRules.Check(on, HostSystem.Mac));
        Assert.Equal(["enabled"], SettingsRules.Check(
            Settings.Defaults(null) with { Enabled = true }, HostSystem.Windows));
    }

    /// <summary>AC-15: a game root alone doesn't count on Windows.</summary>
    [Fact]
    public void Watching_WithAGameRootAlone_IsRefusedOnWindows()
    {
        Settings settings = Settings.Defaults(null) with { Enabled = true };
        RootSettings game = settings.Root(RootKinds.Game) with { Path = TestFactoryRoot.CreateGame(folder) };

        Assert.Equal(["enabled"], SettingsRules.Check(
            settings with { Roots = settings.Roots.With(RootKinds.Game, game) }, HostSystem.Windows));
    }

    // --- helpers -------------------------------------------------------------------------------------

    private void Install()
    {
        Program(LocalAppData, "Programs/Python/Python314", "python.exe");
        Program(ProgramFiles, "Git/cmd", "git.exe");
        Program(ProgramFiles, "GitHub CLI", "gh.exe");
    }

    private PollPrograms Look(Settings? settings = null, string? toolPath = null)
    {
        Settings now = settings ?? new Settings();
        return new WindowsPrograms(Folders, () => now, toolPath).Look();
    }

    private static string Program(string parent, string below, string name)
    {
        string place = Path.Combine([parent, .. below.Split('/', StringSplitOptions.RemoveEmptyEntries)]);
        Directory.CreateDirectory(place);
        string file = Path.Combine(place, name);
        File.WriteAllText(file, "never run");
        return file;
    }

    private (int Code, string Shown) Paths(HostSystem system, params string[] options)
    {
        using StringReader input = new("y\n");
        using StringWriter output = new() { NewLine = "\n" };
        int code = new PathsCommand(input, output, clock, system)
            .Run(["paths", .. options, "--TokenFile", Path.Combine(Data, "access-token")]);
        return (code, output.ToString());
    }

    private static (int Code, string Shown) Trimmed((int Code, string Shown) result)
    {
        return (result.Code, result.Shown.TrimEnd());
    }

    private Settings Stored()
    {
        SettingsRead read = new SettingsFile(Data, clock, HostSystem.Windows).Read();
        Assert.NotNull(read.Values);
        return read.Values;
    }
}
