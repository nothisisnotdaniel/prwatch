using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch.Tests;

/// <summary>A watcher built straight on its stores (no host), in its own temp folder: a test factory root with
/// the fake <c>job.py</c>, a data folder, the calls file outside the root, a <see cref="FakeClock"/>, a
/// <see cref="FakeReviewRunner"/> and a <see cref="UsageLedger"/> on the data folder. The settings start
/// with the root, <c>enabled</c> on, a fake <c>claude</c> that is never run and <c>quietMinutes</c> 0; the
/// repository check is a <see cref="FakeRepositoryCheck"/>.</summary>
internal sealed class WatcherRig : IDisposable
{
    public const string ShaA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    public const string ShaB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    public const string ShaC = "cccccccccccccccccccccccccccccccccccccccc";

    public static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    /// <param name="pollOnClock">Runs the poll timeout on <see cref="Clock"/> instead of the system clock.</param>
    /// <param name="afterExit">The poll runner's test hook (<see cref="PollRunner.AfterExit"/>), given this rig and the
    /// timeout token.</param>
    /// <param name="readVariable">The poll runner's environment reader (<see cref="PollRunner.ReadVariable"/>);
    /// <c>null</c> keeps the real process environment.</param>
    /// <param name="beforeKill">The poll runner's kill hook (<see cref="PollRunner.BeforeKill"/>).</param>
    /// <param name="listJobs">The watcher's job-folder lister; <c>null</c> keeps
    /// <see cref="DirectoryInfo.EnumerateDirectories()"/>.</param>
    /// <param name="windows">Finds the poll's programs as on Windows, and makes the settings and the watcher take the
    /// system for Windows; <c>null</c> for the Mac.</param>
    public WatcherRig(TimeSpan? timeout = null, string? searchPath = null, bool open = true, bool pollOnClock = false,
        Func<WatcherRig, CancellationToken, Task>? afterExit = null, Func<string, string?>? readVariable = null,
        Action? beforeKill = null, Func<DirectoryInfo, IEnumerable<DirectoryInfo>>? listJobs = null,
        Func<WatcherRig, WindowsPrograms>? windows = null)
    {
        Windows = windows;
        ListJobs = listJobs;
        BeforeKill = beforeKill;
        PollOnClock = pollOnClock;
        ReadVariable = readVariable;
        AfterExit = afterExit is null ? null : token => afterExit(this, token);
        Folder = Path.Combine(Path.GetTempPath(), "prwatch-watcher-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Folder);
        Root = TestFactoryRoot.Create(Folder);
        CallsFile = Path.Combine(Folder, "poll-calls.jsonl");
        FakeJobPy.Write(Root, CallsFile);
        GameRoot = TestFactoryRoot.CreateGame(Folder);
        GameCallsFile = Path.Combine(Folder, "game-poll-calls.jsonl");
        FakeJobPy.Write(GameRoot, GameCallsFile);
        DataFolder = Path.Combine(Folder, "data");
        Assert.True(PrivateFolder.MakeOrCheck(DataFolder));
        Timeout = timeout ?? TimeSpan.FromSeconds(60);
        SearchPath = searchPath ?? PollRunner.FixedPath;
        if (open)
        {
            Open();
            Change("{\"enabled\":true,\"claudePath\":"
                + JsonSerializer.Serialize(TestFactoryRoot.FakeClaude(Folder)) + ",\"quietMinutes\":0}");
        }
    }

    public string Folder { get; }

    public string Root { get; }

    public string CallsFile { get; }

    /// <summary>A second (game) root with its own fake <c>job.py</c>; the settings name it only after
    /// <see cref="AddGame"/>.</summary>
    public string GameRoot { get; }

    /// <summary>The call log of <see cref="GameRoot"/>'s fake <c>job.py</c>.</summary>
    public string GameCallsFile { get; }

    public string DataFolder { get; }

    public TimeSpan Timeout { get; }

    public string SearchPath { get; }

    /// <summary>True when the poll timeout runs on <see cref="Clock"/>.</summary>
    public bool PollOnClock { get; }

    public Func<CancellationToken, Task>? AfterExit { get; }

    /// <summary>The poll runner's kill hook, or <c>null</c>.</summary>
    public Action? BeforeKill { get; }

    /// <summary>The poll runner's environment reader, or <c>null</c> for the real process environment.</summary>
    public Func<string, string?>? ReadVariable { get; }

    /// <summary>The watcher's job-folder lister, or <c>null</c> for the default one.</summary>
    public Func<DirectoryInfo, IEnumerable<DirectoryInfo>>? ListJobs { get; }

    /// <summary>Makes the poll's program lookup on Windows, or <c>null</c> for the Mac.</summary>
    public Func<WatcherRig, WindowsPrograms>? Windows { get; }

    /// <summary>The system that the settings and the watcher take themselves to be on.</summary>
    public HostSystem System => Windows is null ? HostSystem.Mac : HostSystem.Windows;

    public FakeClock Clock { get; } = new(FakeClock.DefaultNow);

    /// <summary>The repository check; passes unless a test sets <see cref="FakeRepositoryCheck.Answer"/>.</summary>
    public FakeRepositoryCheck Check { get; } = new();

    /// <summary>The claims; each is given at once unless a test sets <see cref="FakeReviewTag.Answer"/>.</summary>
    public FakeReviewTag Tag { get; } = new();

    /// <summary>Makes the watcher's tag in <see cref="Open"/> in the place of <see cref="Tag"/>.</summary>
    public Func<WatcherRig, IReviewTag>? MakeTag { get; set; }

    public FakeReviewRunner Runner { get; } = new();

    /// <summary>Makes the watcher's runner in <see cref="Open"/> in the place of <see cref="Runner"/>.</summary>
    public Func<WatcherRig, IReviewRunner>? MakeRunner { get; set; }

    public StatusStore Status { get; private set; } = null!;

    /// <summary>The usage ledger on <see cref="DataFolder"/>, rebuilt by <see cref="Open"/>.</summary>
    public UsageLedger Ledger { get; private set; } = null!;

    public SettingsStore Settings { get; private set; } = null!;

    public Watcher Watcher { get; private set; } = null!;

    /// <summary>(Re)builds the stores and the watcher on the same data folder, as a restart does.</summary>
    public void Open()
    {
        Watcher?.Dispose();
        Status = new StatusStore(DataFolder, Clock);
        Settings = new SettingsStore(DataFolder, Root, Status, Clock, System);
        Runner.Status = Status;
        Runner.Clock = Clock;
        Ledger = new UsageLedger(DataFolder, Status, Clock);
        Watcher = new Watcher(Settings, Status, Poller(), Check, MakeTag?.Invoke(this) ?? Tag,
            MakeRunner?.Invoke(this) ?? Runner, Ledger, Clock, ListJobs, System);
    }

    /// <summary>A poll runner with the rig's timeout, search path, clock choice, hooks and environment reader.</summary>
    public PollRunner Poller()
    {
        return new PollRunner(Timeout, SearchPath, PollOnClock ? Clock : null)
        {
            AfterExit = AfterExit,
            BeforeKill = BeforeKill,
            ReadVariable = ReadVariable ?? Environment.GetEnvironmentVariable,
            Windows = Windows?.Invoke(this),
        };
    }

    public void Change(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        SettingsChange change = Settings.Change(document.RootElement);
        Assert.NotNull(change.Saved);
    }

    /// <summary>Sets <c>roots.game.path</c> to <see cref="GameRoot"/>.</summary>
    public void AddGame()
    {
        Change("{\"roots\":{\"game\":{\"path\":" + JsonSerializer.Serialize(GameRoot) + "}}}");
    }

    /// <summary>Sets the game fake's output to these PRs and skipped entries.</summary>
    public void GameOutput(IEnumerable<JsonObject> prs, IEnumerable<JsonObject>? skipped = null)
    {
        JsonObject output = new()
        {
            ["prs"] = new JsonArray([.. prs]),
            ["skipped"] = new JsonArray([.. skipped ?? []]),
        };
        FakeJobPy.SetOutput(GameRoot, output.ToJsonString());
    }

    public IReadOnlyList<JsonElement> GameCalls()
    {
        return FakeJobPy.Calls(GameCallsFile);
    }

    public Task Poll()
    {
        return Watcher.PollOnceAsync(CancellationToken.None);
    }

    /// <summary>Sets the fake's output to these PRs and skipped entries.</summary>
    public void Output(IEnumerable<JsonObject> prs, IEnumerable<JsonObject>? skipped = null)
    {
        JsonObject output = new()
        {
            ["prs"] = new JsonArray([.. prs]),
            ["skipped"] = new JsonArray([.. skipped ?? []]),
        };
        FakeJobPy.SetOutput(Root, output.ToJsonString());
    }

    /// <summary>Writes <c>factory/jobs/&lt;id&gt;/state.json</c>.</summary>
    public void Job(string id, string content)
    {
        string folder = Path.Combine(Root, "factory", "jobs", id);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "state.json"), content);
    }

    /// <summary>Writes <c>factory/projects.json</c> of <see cref="Root"/>.</summary>
    public void Projects(string content)
    {
        File.WriteAllText(Path.Combine(Root, "factory", "projects.json"), content);
    }

    public IReadOnlyList<JsonElement> Calls()
    {
        return FakeJobPy.Calls(CallsFile);
    }

    /// <summary>The address of PR <paramref name="number"/> as <see cref="Pr"/> gives it.</summary>
    public static string Url(int number)
    {
        return "https://github.com/owner/repo/pull/" + number;
    }

    /// <summary>A PR as <c>job.py pr poll</c> prints it.</summary>
    public static JsonObject Pr(string project, int number, string head = ShaA, bool trusted = true,
        string? request = null, JsonObject? round = null)
    {
        return new JsonObject
        {
            ["project"] = project,
            ["number"] = number,
            ["title"] = "PR " + number,
            ["author"] = "someone",
            ["url"] = Url(number),
            ["base"] = project == "factory" ? "main" : "develop",
            ["headSha"] = head,
            ["trusted"] = trusted,
            ["stage"] = null,
            ["request"] = request,
            ["round"] = round,
        };
    }

    /// <summary>A round as <c>job.py pr poll</c> prints it; <c>nits</c>, <c>nitsOnly</c> and <c>lowNitsOnly</c> only
    /// when given, as an older <c>job.py</c> leaves them out.</summary>
    public static JsonObject Round(int k, string head, bool current, bool clean = false, bool commented = false,
        int? nits = null, bool? nitsOnly = null, bool? lowNitsOnly = null)
    {
        JsonObject round = new()
        {
            ["k"] = k,
            ["headSha"] = head,
            ["current"] = current,
            ["tests"] = "pass",
            ["mergeable"] = true,
            ["commented"] = commented,
            ["clean"] = clean,
            ["problems"] = new JsonArray(),
        };
        if (nits is { } count)
        {
            round["nits"] = count;
        }

        if (nitsOnly is { } only)
        {
            round["nitsOnly"] = only;
        }

        if (lowNitsOnly is { } low)
        {
            round["lowNitsOnly"] = low;
        }

        return round;
    }

    /// <summary>True while a process with this id runs.</summary>
    public static bool IsRunning(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Waits until <paramref name="condition"/> holds, checking every 50 ms within <paramref name="bound"/>
    /// (<see cref="Bound"/> without one); fails with <paramref name="what"/> after that.</summary>
    public static async Task WaitFor(Func<Task<bool>> condition, string what, TimeSpan? bound = null)
    {
        TimeSpan limit = bound ?? Bound;
        Stopwatch watch = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(watch.Elapsed < limit, "timed out waiting for " + what);
            await Task.Delay(50);
        }
    }

    public void Dispose()
    {
        Watcher?.Dispose();
        if (Directory.Exists(Folder))
        {
            Directory.Delete(Folder, recursive: true);
        }
    }
}
