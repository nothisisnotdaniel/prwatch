using System.Text.Json;
using System.Text.Json.Nodes;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>The command <c>paths</c> (<see cref="PathsCommand"/>) with given input and output on a data folder of its own,
/// and the file it shares with a worker's <see cref="SettingsStore"/>. The clock is a fake.</summary>
public sealed class PathsCommandTests : IDisposable
{
    private readonly string folder = Path.Combine(Path.GetTempPath(), "prwatch-paths-" + Guid.NewGuid().ToString("N"));

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly List<SettingsStore> stores = [];

    private readonly string data;

    private readonly string root;

    private readonly string game;

    private readonly string claude;

    /// <summary>A second claude root, with the projects Alpha and Beta.</summary>
    private readonly string other;

    private string shown = "";

    public PathsCommandTests()
    {
        data = Directory.CreateDirectory(Path.Combine(folder, "data")).FullName;
        root = TestFactoryRoot.Create(folder);
        game = TestFactoryRoot.CreateGame(folder);
        claude = TestFactoryRoot.FakeClaude(folder);
        other = TestFactoryRoot.Create(Directory.CreateDirectory(Path.Combine(folder, "other place")).FullName);
    }

    private string SettingsPath => Path.Combine(data, SettingsFile.FileName);

    public void Dispose()
    {
        foreach (SettingsStore store in stores)
        {
            store.Dispose();
        }

        Directory.Delete(folder, recursive: true);
    }

    // --- asking and saving (AC-3, AC-8) --------------------------------------------------------------

    /// <summary>AC-3: a saved path is in use after the running worker's next look, and the login is checked
    /// again.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ASavedPath_IsUsedByARunningWorker()
    {
        Write(Full());
        SettingsStore store = Store(out StatusStore status);
        store.StartLooking();
        status.Update(before => before with { Login = before.Login with { State = LoginStatus.NeedsLogin } });
        List<SettingsChangedEventArgs> changes = [];
        store.Changed += (_, change) => changes.Add(change);
        string program = TestFactoryRoot.FakeClaude(Path.Combine(folder, "other place"));

        Assert.Equal(0, Run("y", "--claude-root", other, "--claude-program", program));

        Assert.Contains("  old: " + root + "\n  new: " + other + "\n", shown, StringComparison.Ordinal);
        Assert.Contains("  old: " + claude + "\n  new: " + program + "\n", shown, StringComparison.Ordinal);
        Assert.EndsWith(PathsCommand.AskText + PathsCommand.SavedText + "\n", shown, StringComparison.Ordinal);
        Assert.Equal(root, store.Current.Roots.Claude.Path);
        clock.Advance(SettingsStore.LookInterval);
        Assert.Equal(other, store.Current.Roots.Claude.Path);
        Assert.Equal(program, store.Current.ClaudePath);
        SettingsChangedEventArgs change = Assert.Single(changes);
        Assert.Equal(root, change.Previous.Roots.Claude.Path);
        Assert.Same(store.Current, change.Current);
        Assert.Equal(LoginStatus.Unknown, status.Current.Login.State);

        clock.Advance(SettingsStore.LookInterval);
        Assert.Single(changes);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("y", true)]
    [InlineData(" Y ", true)]
    [InlineData("yes", true)]
    [InlineData("", false)]
    [InlineData("n", false)]
    [InlineData("YES!", false)]
    [InlineData("yy", false)]
    [InlineData(null, false)]
    public void OnlyAYes_Saves(string? answer, bool saved)
    {
        Write(Full());
        byte[] before = File.ReadAllBytes(SettingsPath);

        Assert.Equal(saved ? 0 : 1, Run(answer, "--claude-root=" + other));

        Assert.Contains(PathsCommand.AskText, shown, StringComparison.Ordinal);
        Assert.Equal(!saved, before.SequenceEqual(File.ReadAllBytes(SettingsPath)));
        Assert.Equal(!saved, shown.Contains(PathsCommand.DeclinedText, StringComparison.Ordinal));
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData]
    [InlineData("--TokenFile", "x")]
    [InlineData("--claude-root")]
    [InlineData("--claude-root", "")]
    [InlineData("--claude-root=")]
    [InlineData("--claude-root", "--game-root")]
    [InlineData("--claude-root", "none", "--claude-root", "none")]
    [InlineData("--claude-root", "none", "--port", "1")]
    [InlineData("--claude-roots", "none")]
    [InlineData("none")]
    public void AWrongCommandLine_Exits2(params string[] options)
    {
        StringWriter output = new() { NewLine = "\n" };

        int code = new PathsCommand(new Answer("y"), output, clock).Run([PathsCommand.Name, .. options]);

        Assert.Equal(2, code);
        Assert.Equal(PathsCommand.Usage + "\n", output.ToString());
        Assert.False(File.Exists(SettingsPath));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void NothingToChange_IsSaid_WithoutAQuestion()
    {
        Write(Full());
        byte[] before = File.ReadAllBytes(SettingsPath);

        Assert.Equal(0, Run("y", "--claude-root", root, "--game-root", "none", "--claude-program", claude));

        Assert.Equal(PathsCommand.SameText + "\n", shown);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));
    }

    // --- refusals (AC-9, AC-11, AC-12) ----------------------------------------------------------------

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("--claude-root", "relative", PathsCommand.BadRootText)]
    [InlineData("--claude-root", "{folder}/link", PathsCommand.BadRootText)]
    [InlineData("--claude-root", "{folder}/data", PathsCommand.BadRootText)]
    [InlineData("--claude-root", "{folder}/link/", PathsCommand.BadRootText)]
    [InlineData("--claude-root", "{folder}/link//", PathsCommand.BadRootText)]
    [InlineData("--claude-root", "{folder}/root/../root", PathsCommand.BadRootText)]
    [InlineData("--game-root", "{folder}/missing", PathsCommand.BadRootText)]
    [InlineData("--claude-program", "claude", PathsCommand.BadProgramText)]
    [InlineData("--claude-program", "{folder}/bin", PathsCommand.BadProgramText)]
    [InlineData("--claude-program", "{folder}/bin/../bin/claude", PathsCommand.BadProgramText)]
    [InlineData("--claude-program", "{folder}/plain.txt", PathsCommand.BadProgramText)]
    [InlineData("--claude-root", "{folder}/a\u001b[2J", PathsCommand.BadCharacterText)]
    [InlineData("--claude-program", "{folder}/a\nb", PathsCommand.BadCharacterText)]
    [InlineData("--claude-root", "{folder}/a\u202eb", PathsCommand.BadCharacterText)]
    [InlineData("--claude-root", "{folder}/a\u2028b", PathsCommand.BadCharacterText)]
    [InlineData("--claude-program", "{folder}/a\u2029b", PathsCommand.BadCharacterText)]
    [InlineData("--claude-program", "{folder}/a\U000E0041b", PathsCommand.BadCharacterText)]
    public void ARefusedPath_IsNamedByItsOption_BeforeAnyQuestion(string option, string value, string text)
    {
        File.CreateSymbolicLink(Path.Combine(folder, "link"), root);
        File.WriteAllText(Path.Combine(folder, "plain.txt"), "no program\n");
        Write(Full());
        byte[] before = File.ReadAllBytes(SettingsPath);

        Assert.Equal(1, Run("y", option, value.Replace("{folder}", folder, StringComparison.Ordinal)));

        Assert.Equal(option + text + "\n", shown);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("\u001b[2J", "?[2J")]
    [InlineData("\u202e", "?")]
    [InlineData("\u2028", "?")]
    [InlineData("\U000E0041", "?")]
    [InlineData("\U0001F600", "\U0001F600")]
    public void AMisleadingCharacterInAnOldPath_IsShownAsAQuestionMark(string characters, string expected)
    {
        JsonObject stored = Full();
        stored["claudePath"] = "/gone/" + characters + "claude";
        Write(stored);

        Assert.Equal(0, Run("y", "--claude-program", claude));

        Assert.Contains("  old: /gone/" + expected + "claude\n", shown, StringComparison.Ordinal);
    }

    /// <summary>A shell's completion ends a folder with a separator: that is the same folder, so nothing changes, and a
    /// new one is saved without it.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ASeparatorAtTheEndOfAFolder_IsLeftOut()
    {
        JsonObject stored = Full();
        Write(stored);
        byte[] before = File.ReadAllBytes(SettingsPath);

        Assert.Equal(0, Run("y", "--claude-root", root + "/"));
        Assert.Equal(PathsCommand.SameText + "\n", shown);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));

        stored["roots"]!["claude"]!["path"] = root + "/";
        Write(stored);
        Assert.Equal(0, Run("y", "--claude-root", root));
        Assert.Equal(PathsCommand.SameText + "\n", shown);

        Assert.Equal(0, Run("y", "--claude-root", other + "/"));
        Assert.Equal(other, Read(SettingsFileKind.Valid).Roots.Claude.Path);
    }

    /// <summary>AC-11.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void None_RemovesAPath_ButNotTheLastRootOrTheProgramWhileWatching()
    {
        JsonObject stored = Full();
        stored["enabled"] = true;
        stored["roots"]!["game"] = new JsonObject { ["path"] = game };
        Write(stored);
        byte[] before = File.ReadAllBytes(SettingsPath);

        Assert.Equal(1, Run("y", "--claude-program", "none"));
        Assert.Equal(PathsCommand.StillOnText + "\n", shown);
        Assert.Equal(1, Run("y", "--claude-root", "none", "--game-root", "none"));
        Assert.Equal(PathsCommand.StillOnText + "\n", shown);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));

        Assert.Equal(0, Run("y", "--claude-root", "none"));
        Assert.Contains("  new: " + PathsCommand.NotSetText + "\n", shown, StringComparison.Ordinal);
        Assert.Contains(PathsCommand.ProjectsGoneText, shown, StringComparison.Ordinal);
        Assert.Contains(PathsCommand.ModeGoneText, shown, StringComparison.Ordinal);
        Settings saved = Read(SettingsFileKind.Valid);
        Assert.Equal(new RootSettings() with { AutoReviewTrusted = false, AutoMergeTrusted = true }, saved.Roots.Claude);
        Assert.Equal(game, saved.Roots.Game.Path);
        Assert.True(saved.Enabled);
    }

    /// <summary>AC-10.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ANewFolder_StartsWithoutAutoMerge_AndDropsChoicesItDoesntOffer()
    {
        JsonObject stored = Full();
        stored["roots"]!["game"] = new JsonObject
        {
            ["path"] = game, ["projects"] = new JsonArray("Gamma"), ["autoMergeTrusted"] = true,
        };
        Write(stored);
        Settings before = Read(SettingsFileKind.Valid);
        Directory.Delete(Path.Combine(other, "Beta"), recursive: true);
        File.WriteAllText(Path.Combine(other, "factory", "modes.json"),
            File.ReadAllText(Path.Combine(other, "factory", "modes.json"))
                .Replace("\"cheap\"", "\"frugal\"", StringComparison.Ordinal));

        Assert.Equal(0, Run("y", "--claude-root", other));

        int asked = shown.IndexOf(PathsCommand.AskText, StringComparison.Ordinal);
        foreach (string note in new[] { PathsCommand.MergeOffText, PathsCommand.ProjectsText, PathsCommand.ModeText })
        {
            Assert.InRange(shown.IndexOf("Claude root" + note, StringComparison.Ordinal), 0, asked);
        }

        Settings expected = before with
        {
            Roots = before.Roots.With(RootKinds.Claude, before.Roots.Claude with
            {
                Path = other, AutoMergeTrusted = false, Projects = null, ReviewerMode = null,
            }),
        };
        Assert.True(SettingsRules.Same(expected, Read(SettingsFileKind.Valid)));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ANewFolder_KeepsChoicesItOffers()
    {
        Write(Full());

        Assert.Equal(0, Run("y", "--claude-root", other));

        RootSettings saved = Read(SettingsFileKind.Valid).Roots.Claude;
        Assert.Equal(["Beta"], saved.Projects);
        Assert.Equal("cheap", saved.ReviewerMode);
        Assert.False(saved.AutoMergeTrusted);
        Assert.False(saved.AutoReviewTrusted);
    }

    /// <summary>AC-12: every stale path has to be in the call.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void AStaleFile_IsRepaired_OnlyWithAllItsStalePaths()
    {
        JsonObject stored = Full();
        stored["roots"]!["claude"]!["path"] = Path.Combine(folder, "gone");
        stored["claudePath"] = Path.Combine(folder, "gone-claude");
        Write(stored);
        byte[] before = File.ReadAllBytes(SettingsPath);

        Assert.Equal(1, Run("y", "--claude-root", root));
        Assert.Equal("--claude-program" + PathsCommand.AlsoStaleText + "\n", shown);
        Assert.Equal(1, Run("y", "--claude-program", claude));
        Assert.Equal("--claude-root" + PathsCommand.AlsoStaleText + "\n", shown);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));

        Assert.Equal(0, Run("y", "--claude-root", root, "--claude-program", claude));
        Settings saved = Read(SettingsFileKind.Valid);
        Assert.Equal(root, saved.Roots.Claude.Path);
        Assert.Equal(["Beta"], saved.Roots.Claude.Projects);
        Assert.Equal(17, saved.PollMinutes);
    }

    [NotWindowsTheory(SkipReasons.MacPaths)]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"pollMinutes\":999}")]
    [InlineData("{\"pollMinutes\":999,\"claudePath\":\"/gone/claude\"}")]
    [InlineData("{\"surprise\":1}")]
    public void AnUnusableFile_IsLeft(string content)
    {
        File.WriteAllText(SettingsPath, content);

        Assert.Equal(1, Run("y", "--claude-root", root, "--claude-program", claude));

        Assert.Equal(PathsCommand.UnusableText + "\n", shown);
        Assert.Equal(content, File.ReadAllText(SettingsPath));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ALinkedFile_IsLeft()
    {
        string outside = Path.Combine(folder, "outside.json");
        File.WriteAllText(outside, "{}");
        File.CreateSymbolicLink(SettingsPath, outside);

        Assert.Equal(1, Run("y", "--claude-root", root));

        Assert.Equal(PathsCommand.LinkedText + "\n", shown);
        Assert.Equal("{}", File.ReadAllText(outside));
        Assert.NotNull(new FileInfo(SettingsPath).LinkTarget);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void WithoutAFile_TheClaudeRootIsNeeded()
    {
        Assert.Equal(1, Run("y", "--claude-program", claude));
        Assert.Equal(PathsCommand.NoFileText + "\n", shown);
        Assert.False(File.Exists(SettingsPath));

        Assert.Equal(0, Run("y", "--claude-root", root, "--claude-program", claude));

        Assert.Contains("  old: " + PathsCommand.NoOldText + "\n", shown, StringComparison.Ordinal);
        Settings saved = Read(SettingsFileKind.Valid);
        Assert.True(SettingsRules.Same(Settings.Defaults(root) with { ClaudePath = claude }, saved));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SettingsPath));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(data, SettingsLock.FileName)));
        }
    }

    // --- the file both sides write (AC-13) ------------------------------------------------------------

    /// <summary>AC-13: what the page saves during the question stays, and the paths stay in the worker's next save, which
    /// comes before its look.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ChangesOfBothSides_Survive()
    {
        JsonObject stored = Full();
        stored["enabled"] = true;
        Write(stored);
        SettingsStore store = Store(out _);

        int code = Run(new Answer("y", () =>
        {
            Assert.NotNull(store.Change(Json("{\"enabled\":false}")).Saved);
            Assert.NotNull(store.Change(Json("{\"pollMinutes\":21}")).Saved);
        }), "--claude-root", other);

        Assert.Equal(0, code);
        Settings saved = Read(SettingsFileKind.Valid);
        Assert.False(saved.Enabled);
        Assert.Equal(21, saved.PollMinutes);
        Assert.Equal(other, saved.Roots.Claude.Path);

        Assert.Equal(root, store.Current.Roots.Claude.Path);
        Assert.NotNull(store.Change(Json("{\"quietMinutes\":4}")).Saved);
        saved = Read(SettingsFileKind.Valid);
        Assert.Equal(other, saved.Roots.Claude.Path);
        Assert.Equal(4, saved.QuietMinutes);
        Assert.Equal(other, store.Current.Roots.Claude.Path);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void AnOldPathThatChangedMeanwhile_SavesNothing()
    {
        Write(Full());
        string third = TestFactoryRoot.Create(Directory.CreateDirectory(Path.Combine(folder, "third")).FullName);

        int code = Run(new Answer("y", () => Assert.Equal(0, Again("--claude-root", third))), "--claude-root", other);

        Assert.Equal(1, code);
        Assert.EndsWith(PathsCommand.ChangedText + "\n", shown, StringComparison.Ordinal);
        Assert.Equal(third, Read(SettingsFileKind.Valid).Roots.Claude.Path);
    }

    /// <summary>AC-13: neither side writes while another process holds the lock; both give up after 5 s.</summary>
    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AHeldLock_StopsBothSides()
    {
        Write(Full());
        SettingsStore store = Store(out _);
        byte[] before = File.ReadAllBytes(SettingsPath);
        using SettingsLock held = SettingsLock.Take(data, clock)!;
        Assert.NotNull(held);

        Task<SettingsChange> change = Task.Run(() => store.Change(Json("{\"pollMinutes\":21}")));
        await WaitForTheLock(change);
        SettingsChange failed = await change.WaitAsync(WatcherRig.Bound);
        Assert.True(failed.SaveFailed);
        Assert.Equal(17, store.Current.PollMinutes);

        Task<int> command = Task.Run(() => Run("y", "--claude-root", other));
        await WaitForTheLock(command);
        Assert.Equal(1, await command.WaitAsync(WatcherRig.Bound));
        Assert.EndsWith(PathsCommand.BusyText + "\n", shown, StringComparison.Ordinal);
        Assert.Equal(before, File.ReadAllBytes(SettingsPath));
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public async Task AFreedLock_LetsTheWaitingSaveThrough()
    {
        Write(Full());
        SettingsStore store = Store(out _);
        SettingsLock held = SettingsLock.Take(data, clock)!;
        Task<SettingsChange> change = Task.Run(() => store.Change(Json("{\"pollMinutes\":21}")));
        await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the wait for the lock");
        Assert.False(change.IsCompleted);

        held.Dispose();

        Assert.NotNull((await change.WaitAsync(WatcherRig.Bound)).Saved);
        Assert.Equal(21, Read(SettingsFileKind.Valid).PollMinutes);
    }

    [NotWindowsFact(SkipReasons.MacPaths)]
    public void ALinkedLockFile_IsNotFollowed()
    {
        Write(Full());
        string outside = Path.Combine(folder, "outside");
        File.CreateSymbolicLink(Path.Combine(data, SettingsLock.FileName), outside);

        Assert.Equal(1, Run("y", "--claude-root", other));

        Assert.EndsWith(PathsCommand.BusyText + "\n", shown, StringComparison.Ordinal);
        Assert.True(Store(out _).Change(Json("{\"pollMinutes\":21}")).SaveFailed);
        Assert.False(File.Exists(outside));
        Assert.Equal(17, Read(SettingsFileKind.Valid).PollMinutes);
    }

    // --- helpers ---------------------------------------------------------------------------------------

    /// <summary>Waits until the save waits for the lock, then lets its 5 s pass.</summary>
    private async Task WaitForTheLock(Task saving)
    {
        await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the wait for the lock");
        Assert.False(saving.IsCompleted);
        clock.Advance(SettingsLock.Wait);
    }

    /// <summary>Settings with a value of their own in many fields, watching off.</summary>
    private JsonObject Full()
    {
        return new JsonObject
        {
            ["enabled"] = false,
            ["pollMinutes"] = 17,
            ["claudePath"] = claude,
            ["roots"] = new JsonObject
            {
                ["claude"] = new JsonObject
                {
                    ["path"] = root, ["projects"] = new JsonArray("Beta"), ["reviewerMode"] = "cheap",
                    ["autoReviewTrusted"] = false, ["autoMergeTrusted"] = true,
                },
            },
        };
    }

    private void Write(JsonObject settings)
    {
        File.WriteAllText(SettingsPath, settings.ToJsonString());
    }

    private Settings Read(SettingsFileKind kind)
    {
        SettingsRead read = new SettingsFile(data, clock).Read();
        Assert.Equal(kind, read.Kind);
        return read.Values!;
    }

    private SettingsStore Store(out StatusStore status)
    {
        status = new StatusStore(data, clock);
        SettingsStore store = new(data, null, status, clock);
        stores.Add(store);
        return store;
    }

    private static JsonElement Json(string text)
    {
        using JsonDocument document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private int Run(string? answer, params string[] options)
    {
        return Run(new Answer(answer), options);
    }

    private int Run(Answer answer, params string[] options)
    {
        StringWriter output = new() { NewLine = "\n" };
        int code = new PathsCommand(answer, output, clock).Run(Args(options));
        shown = output.ToString();
        return code;
    }

    /// <summary>A second command, while the first one asks.</summary>
    private int Again(params string[] options)
    {
        return new PathsCommand(new Answer("y"), new StringWriter(), clock).Run(Args(options));
    }

    private string[] Args(string[] options)
    {
        return [PathsCommand.Name, .. options, "--TokenFile", Path.Combine(data, DataPaths.TokenFileName)];
    }

    /// <summary>The user's one line (<c>null</c> for the end of the input), after what happens while the command
    /// waits for it.</summary>
    private sealed class Answer : TextReader
    {
        private readonly string? line;

        private readonly Action? meanwhile;

        public Answer(string? line, Action? meanwhile = null)
        {
            this.line = line;
            this.meanwhile = meanwhile;
        }

        public override string? ReadLine()
        {
            meanwhile?.Invoke();
            return line;
        }
    }
}
