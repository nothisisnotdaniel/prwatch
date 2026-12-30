using System.Globalization;
using System.Text;

namespace PRWatch;

/// <summary>The command <c>paths</c>, the only way to change the folders of the roots and the <c>claude</c> program: the
/// user runs it on the worker's machine. It shows each old and new value, asks, and saves into
/// <c>prwatch-settings.json</c> under the lock that the worker's saves hold too; a running worker takes the file up on its
/// next look (<see cref="SettingsStore.StartLooking"/>). It opens no connection and starts nothing. Every text is fixed but
/// for the paths it shows.</summary>
internal sealed class PathsCommand
{
    public const string Name = "paths";

    public const string None = "none";

    public const string Usage =
        "Usage: paths [--claude-root <folder>|none] [--game-root <folder>|none] [--claude-program <file>|none]\n"
        + "             [--TokenFile <file>]\n"
        + "Give at least one of the first three, each once. 'none' removes the path.";

    public const string WindowsUsage =
        "Usage: paths [--claude-root <folder>|none] [--claude-program <file>|none]\n"
        + "             [--python-program <file>|none] [--git-program <file>|none] [--gh-program <file>|none]\n"
        + "             [--TokenFile <file>]\n"
        + "Give at least one path, each once. 'none' removes the path; python, git and gh are then looked up in their "
        + "usual folders.";

    public const string BadCharacterText = " has a control or invisible character. Nothing was changed.";

    public const string BadRootText =
        " must be the absolute path of a real folder, not a link, with factory/tools/job.py and factory/modes.json. "
        + "Nothing was changed.";

    /// <summary><see cref="BadRootText"/> on Windows, where a network path is no root.</summary>
    public const string BadWindowsRootText =
        " must be the absolute path, with its drive, of a real folder, not a link, with factory/tools/job.py and "
        + "factory/modes.json. Nothing was changed.";

    public const string BadProgramText =
        " must be the absolute path of a program that you may run. Nothing was changed.";

    /// <summary>Follows the option and the allowed file names.</summary>
    public const string BadWindowsProgramText =
        ", with its drive, and a file of its own: neither it nor a folder on the way to it may be a link. Nothing was "
        + "changed.";

    /// <summary>Follows the option.</summary>
    public const string ProgramInRootText =
        " must be outside the factory roots, where a job can replace files. Nothing was changed.";

    /// <summary>Follows the option of a program that was set before and lies in the new root.</summary>
    public const string SetProgramInRootText =
        " is set to a program inside that root, where a job can replace files. Give this option too, with another "
        + "program or 'none'. Nothing was changed.";

    public const string LinkedText = "The settings file is a link, so it is neither read nor written. Nothing was changed.";

    public const string UnusableText =
        "The settings file has a fault that this command can't repair. Correct it (prwatch-settings.json in the data "
        + "folder, on a Mac usually ~/Library/Application Support/PRWatch), or save the settings on PRWatch's page to "
        + "replace it, then run the command again. Nothing was changed.";

    public const string UnusableWindowsText =
        "The settings file has a fault that this command can't repair, or another user owns it or may open it. Correct "
        + "or remove it (prwatch-settings.json in the data folder, usually %LOCALAPPDATA%\\PRWatch), then run the command "
        + "again. Nothing was changed.";

    public const string NoFileText =
        "There is no settings file yet, so give --claude-root too. Nothing was changed.";

    public const string AlsoStaleText =
        " is needed too, because its stored path is no longer valid. Nothing was changed.";

    public const string StillOnText =
        "Watching needs a factory root and the claude program. Switch watching off on PRWatch's page first. "
        + "Nothing was changed.";

    public const string StillOnWindowsText =
        "Watching needs the Claude factory root. Switch watching off on PRWatch's page first. Nothing was changed.";

    public const string SameText = "These paths are set already. Nothing was changed.";

    public const string MergeOffText = ": merging on its own is switched off, because the folder is new.";

    public const string ProjectsText = ": the chosen projects don't all exist there, so every project is watched.";

    public const string ProjectsGoneText = ": the choice of projects is removed with the folder.";

    public const string ModeText = ": the chosen reviewer mode doesn't exist there, so the default mode is used.";

    public const string ModeGoneText = ": the choice of a reviewer mode is removed with the folder.";

    public const string AskText = "Save this? [y/N] ";

    public const string DeclinedText = "Nothing was changed.";

    public const string ChangedText =
        "The settings changed while this command waited for your answer. Nothing was saved. Run it again.";

    public const string BusyText =
        "The settings can't be locked: something else is saving them, or the data folder can't be used. Nothing was "
        + "changed. Run the command again.";

    public const string NotSavedText = "The settings can't be saved. Nothing was changed.";

    public const string SavedText =
        "Saved. A running worker uses it within a few seconds; a review that is running finishes with the program it "
        + "started with.";

    /// <summary>Stands for a path that isn't set.</summary>
    public const string NotSetText = "not set";

    /// <summary>Stands for the old Claude root while there is no file: the worker may use the installer's.</summary>
    public const string NoOldText = "not saved yet";

    public const string ClaudeRootOption = "--claude-root";

    public const string GameRootOption = "--game-root";

    public const string ProgramOption = "--claude-program";

    public const string PythonOption = "--python-program";

    public const string GitOption = "--git-program";

    public const string GhOption = "--gh-program";

    private const string TokenFileOption = "--TokenFile";

    private static readonly string[] Options = [ClaudeRootOption, GameRootOption, ProgramOption, TokenFileOption];

    private static readonly string[] WindowsOptions = [.. Options, PythonOption, GitOption, GhOption];

    private readonly TextReader input;

    private readonly TextWriter output;

    private readonly TimeProvider time;

    private readonly HostSystem system;

    private readonly string[] known;

    public PathsCommand(TextReader input, TextWriter output, TimeProvider time, HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(time);
        this.input = input;
        this.output = output;
        this.time = time;
        this.system = system ?? HostSystem.Current;
        known = this.system.IsWindows ? WindowsOptions : Options;
    }

    /// <summary>True when <paramref name="args"/> begin with the command.</summary>
    public static bool IsCommand(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Count > 0 && args[0] == Name;
    }

    /// <summary>Runs the command in <paramref name="args"/> and gives the exit code: 0 saved or nothing to do, 1 refused,
    /// declined or failed, 2 a wrong command line.</summary>
    public int Run(IReadOnlyList<string> args)
    {
        if (!IsCommand(args) || !TryRead(args, out Dictionary<string, string> given))
        {
            return Say(system.IsWindows ? WindowsUsage : Usage, DevOptions.RefusedExitCode);
        }

        string? refusal = known.Where(given.ContainsKey).Select(option => Refusal(option, given[option]))
            .FirstOrDefault(text => text is not null);
        if (refusal is not null)
        {
            return Say(refusal, 1);
        }

        string folder = DataPaths.DataFolder(given.GetValueOrDefault(TokenFileOption));
        SettingsFile file = new(folder, time, system);
        Plan shown = MakePlan(file.Read(), given);
        if (shown.Refusal is not null)
        {
            return Say(shown.Refusal, 1);
        }

        if (shown.Lines.Count == 0)
        {
            return Say(SameText, 0);
        }

        foreach (string line in shown.Lines)
        {
            output.WriteLine(line);
        }

        // The lock isn't held meanwhile: the answer may take as long as it likes.
        output.Write(AskText);
        output.Flush();
        return input.ReadLine()?.Trim() is "y" or "Y" or "yes"
            ? Save(file, folder, given, shown)
            : Say(DeclinedText, 1);
    }

    /// <summary>Saves the paths onto what the file holds now, if that still gives the lines the user said yes to.</summary>
    private int Save(SettingsFile file, string folder, Dictionary<string, string> given, Plan shown)
    {
        if (!MakeFolder(folder))
        {
            return Say(NotSavedText, 1);
        }

        using SettingsLock? held = file.Lock();
        if (held is null)
        {
            return Say(BusyText, 1);
        }

        Plan now = MakePlan(file.Read(), given);
        if (now.Refusal is not null)
        {
            return Say(now.Refusal, 1);
        }

        if (!now.Lines.SequenceEqual(shown.Lines, StringComparer.Ordinal)
            || !now.Old.SequenceEqual(shown.Old, StringComparer.Ordinal))
        {
            return Say(ChangedText, 1);
        }

        // The folders were checked before the question; they are checked once more with everything else.
        return SettingsRules.Check(now.Values, system).Count == 0 && file.Save(now.Values)
            ? Say(SavedText, 0)
            : Say(NotSavedText, 1);
    }

    /// <summary>The options with their values; false for an option that isn't known, is repeated or has no value, and when
    /// no path is given.</summary>
    private bool TryRead(IReadOnlyList<string> args, out Dictionary<string, string> given)
    {
        given = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int index = 1; index < args.Count; index++)
        {
            string arg = args[index];
            string? option = known.FirstOrDefault(name =>
                arg == name || arg.StartsWith(name + "=", StringComparison.Ordinal));
            if (option is null)
            {
                return false;
            }

            string? value = arg.Length > option.Length ? arg[(option.Length + 1)..]
                : ++index < args.Count ? args[index] : null;
            // A value that looks like an option means that the option before it has none; no path begins like that.
            if (string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal)
                || !given.TryAdd(option, option is ClaudeRootOption or GameRootOption ? Folder(value) : value))
            {
                return false;
            }
        }

        return given.Keys.Any(option => option != TokenFileOption);
    }

    /// <summary>An absolute folder path without any separator at its end, such as a shell's completion puts there; any
    /// other text as it is.</summary>
    private static string Folder(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return path;
        }

        // One call takes one separator, and a link written with a second one left would be followed.
        string trimmed;
        while ((trimmed = Path.TrimEndingDirectorySeparator(path)) != path)
        {
            path = trimmed;
        }

        return path;
    }

    /// <summary>True for a character that could make a path look different in the terminal from what it is: a control
    /// or format character (such as one that turns the writing direction round) or a line or paragraph
    /// separator.</summary>
    private static bool Misleads(Rune character)
    {
        return Rune.GetUnicodeCategory(character) is UnicodeCategory.Control or UnicodeCategory.Format
            or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator;
    }

    /// <summary>The fixed text for a path the worker wouldn't accept, or <c>null</c>.</summary>
    private string? Refusal(string option, string value)
    {
        if (option == TokenFileOption || value == None)
        {
            return null;
        }

        if (value.EnumerateRunes().Any(Misleads))
        {
            return option + BadCharacterText;
        }

        if (option == GameRootOption && !system.Watches(RootKinds.Game))
        {
            return HostSystem.NoGameText;
        }

        if (WindowsPrograms.NamesOf(option) is { } names)
        {
            return WindowsPrograms.IsProgram(value, names)
                ? null
                : option + " must be the full path of " + string.Join(" or ", names) + BadWindowsProgramText;
        }

        return option == ProgramOption
            ? SettingsRules.IsExecutable(value) ? null : option + BadProgramText
            : SettingsRules.IsFactoryRoot(value) ? null
            : option + (system.IsWindows ? BadWindowsRootText : BadRootText);
    }

    /// <summary>What the given paths make of the file: the new values with the lines that say what changes, or the text of
    /// a refusal.</summary>
    private Plan MakePlan(SettingsRead read, Dictionary<string, string> given)
    {
        switch (read.Kind)
        {
            case SettingsFileKind.Linked:
                return Plan.Refused(LinkedText);
            case SettingsFileKind.Unusable:
                return Plan.Refused(system.IsWindows ? UnusableWindowsText : UnusableText);
            case SettingsFileKind.Missing when !given.ContainsKey(ClaudeRootOption):
                return Plan.Refused(NoFileText);
        }

        foreach (string option in known)
        {
            if (read.StalePaths.Contains(FieldOf(option), StringComparer.Ordinal) && !given.ContainsKey(option))
            {
                return Plan.Refused(option + AlsoStaleText);
            }
        }

        bool missing = read.Kind == SettingsFileKind.Missing;
        Settings values = read.Values ?? Settings.Defaults(null);
        List<string> lines = [];
        List<string> notes = [];
        List<string?> old = [];
        foreach ((string option, string kind, string label) in new[]
        {
            (ClaudeRootOption, RootKinds.Claude, "Claude root"),
            (GameRootOption, RootKinds.Game, "Game root"),
        })
        {
            if (!given.TryGetValue(option, out string? value))
            {
                continue;
            }

            RootSettings before = values.Root(kind);
            string? path = value == None ? null : value;
            bool first = missing && kind == RootKinds.Claude;
            // The same folder, written with or without the separator at its end, is no new one.
            if (path == (before.Path is null ? null : Folder(before.Path)) && !first)
            {
                continue;
            }

            old.Add(before.Path);
            lines.Add(Line(label, first ? NoOldText : Shown(before.Path), path));
            values = values with { Roots = values.Roots.With(kind, Move(before, path, label, notes)) };
        }

        if (given.TryGetValue(ProgramOption, out string? program))
        {
            string? path = program == None ? null : program;
            if (path != values.ClaudePath)
            {
                old.Add(values.ClaudePath);
                lines.Add(Line("Claude program", Shown(values.ClaudePath), path));
                values = values with { ClaudePath = path };
            }
        }

        foreach ((string option, string label) in new[]
        {
            (PythonOption, "Python program"), (GitOption, "git program"), (GhOption, "gh program"),
        })
        {
            if (!given.TryGetValue(option, out string? value))
            {
                continue;
            }

            string? path = value == None ? null : value;
            string? before = WindowsPrograms.SetPath(values, option);
            if (path != before)
            {
                old.Add(before);
                lines.Add(Line(label, Shown(before), path));
                values = WindowsPrograms.WithPath(values, option, path);
            }
        }

        // A program that is set already counts too when a root moves.
        foreach (string option in new[] { PythonOption, GitOption, GhOption })
        {
            if ((given.ContainsKey(option) || given.ContainsKey(ClaudeRootOption))
                && WindowsPrograms.SetPath(values, option) is { } set
                && WindowsPrograms.IsInRoot(set, values))
            {
                return Plan.Refused(option + (given.ContainsKey(option) ? ProgramInRootText : SetProgramInRootText));
            }
        }

        if (values.Enabled
            && ((system.HasReviews && values.ClaudePath is null)
                || RootKinds.Names.Where(system.Watches).All(kind => values.Root(kind).Path is null)))
        {
            return Plan.Refused(system.IsWindows ? StillOnWindowsText : StillOnText);
        }

        return new Plan(values, [.. lines, .. notes], old, null);
    }

    /// <summary>The root at its new path. A new folder starts without automatic merging, and a choice it doesn't offer goes
    /// back to the default; each is said in <paramref name="notes"/>.</summary>
    private static RootSettings Move(RootSettings before, string? path, string label, List<string> notes)
    {
        FactoryInfo info = FactoryInfoReader.Read(path);
        RootSettings after = before with { Path = path };
        if (path is not null && before.AutoMergeTrusted)
        {
            notes.Add(label + MergeOffText);
            after = after with { AutoMergeTrusted = false };
        }

        if (before.Projects is { } projects
            && (projects.Count == 0
                || projects.Distinct(StringComparer.Ordinal).Count() != projects.Count
                || projects.Any(name => !info.Projects.Contains(name, StringComparer.Ordinal))))
        {
            notes.Add(label + (path is null ? ProjectsGoneText : ProjectsText));
            after = after with { Projects = null };
        }

        if (before.ReviewerMode is { } mode && !info.Modes.Contains(mode, StringComparer.Ordinal))
        {
            notes.Add(label + (path is null ? ModeGoneText : ModeText));
            after = after with { ReviewerMode = null };
        }

        return after;
    }

    /// <summary>The name of the option's field in <see cref="SettingsRead.StalePaths"/>.</summary>
    private static string FieldOf(string option)
    {
        return option switch
        {
            ClaudeRootOption => SettingsRules.RootField(RootKinds.Claude, "path"),
            GameRootOption => SettingsRules.RootField(RootKinds.Game, "path"),
            ProgramOption => SettingsRules.ClaudePathKey,
            _ => "",
        };
    }

    private static string Line(string label, string old, string? path)
    {
        return label + ":\n  old: " + old + "\n  new: " + Shown(path);
    }

    /// <summary>A path as the terminal gets it: a character of a stored one that <see cref="Misleads"/> can't act
    /// there.</summary>
    private static string Shown(string? path)
    {
        return path is null
            ? NotSetText
            : string.Concat(path.EnumerateRunes()
                .Select(character => Misleads(character) ? "?" : character.ToString()));
    }

    /// <summary>Makes a missing data folder (<c>0700</c>); one that is there stays as it is. On Windows one that isn't
    /// private is refused.</summary>
    private static bool MakeFolder(string folder)
    {
        if (OperatingSystem.IsWindows())
        {
            return PrivateFolder.MakeOrCheck(folder);
        }

        try
        {
            if (!Directory.Exists(folder))
            {
                Directory.CreateDirectory(folder,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private int Say(string text, int exitCode)
    {
        output.WriteLine(text);
        return exitCode;
    }

    /// <summary>The settings to save with what the user is told about them and the exact old paths, or a
    /// <paramref name="Refusal"/>.</summary>
    private sealed record Plan(Settings Values, IReadOnlyList<string> Lines, IReadOnlyList<string?> Old,
        string? Refusal)
    {
        public static Plan Refused(string text)
        {
            return new Plan(new Settings(), [], [], text);
        }
    }
}
