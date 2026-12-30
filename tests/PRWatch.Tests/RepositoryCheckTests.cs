using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary>The check before a <c>claude</c> start (job 497, AC-2, AC-4 and AC-5), with a <see cref="FakeGit"/> in the
/// test's own folder, a <see cref="FakeClock"/> and no network.</summary>
public sealed class RepositoryCheckTests : IDisposable
{
    /// <summary>The upper bound of a wait that includes program starts: up to three python programs, one after the
    /// other, each of which a loaded machine can hold up for seconds.</summary>
    private static readonly TimeSpan StartBound = TimeSpan.FromSeconds(60);

    /// <summary>The upper bound of each wait after a kill. Two in a row stay well below the 120 s after which a hanging
    /// <see cref="FakeGit"/> ends by itself, so only a kill can end it in time.</summary>
    private static readonly TimeSpan KillBound = TimeSpan.FromSeconds(30);

    private readonly string folder = Path.Combine(Path.GetTempPath(), "prwatch-check-" + Guid.NewGuid().ToString("N"));

    private readonly string root;

    private readonly string bin;

    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly Dictionary<string, string> variables = new(StringComparer.Ordinal)
    {
        ["HOME"] = "/h-test",
        ["USER"] = "u-test",
        ["TMPDIR"] = "/t-test",
        ["SSH_AUTH_SOCK"] = "do-not-pass",
        ["GH_TOKEN"] = "do-not-pass",
        ["GITHUB_TOKEN"] = "do-not-pass",
        ["GIT_SSH_COMMAND"] = "do-not-pass",
        ["CLAUDE_CODE_OAUTH_TOKEN"] = "do-not-pass",
    };

    public RepositoryCheckTests()
    {
        Directory.CreateDirectory(folder);
        root = TestFactoryRoot.Create(folder);
        bin = Path.Combine(folder, "git-bin");
        FakeGit.Write(bin);
        FakeGit.Write(bin, "gh");
        foreach (string project in new[] { "Alpha", "Beta" })
        {
            WriteGitFolder(Path.Combine(root, project, ".git"));
        }
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("Alpha", 7, "Alpha")]
    [InlineData("factory", 999_999_999, "")]
    public async Task Check_RunsGitLsRemote_WithTheFixedArgvCwdStdinAndEnvironment(string project, int number,
        string subfolder)
    {
        Assert.Null(await Check(project, number));

        JsonElement call = Assert.Single(FakeGit.Calls(bin));
        Assert.Equal(["ls-remote", "--exit-code", "origin", "refs/pull/" + number + "/head"],
            call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!));
        string cwd = call.GetProperty("cwd").GetString()!;
        Assert.EndsWith(Path.TrimEndingDirectorySeparator(Path.Combine(Path.GetFileName(folder), "root", subfolder)),
            cwd, StringComparison.Ordinal);
        Assert.Equal("", call.GetProperty("stdin").GetString());
        FakeGit.AssertEnvironment(call.GetProperty("env"),
            new Dictionary<string, string>(FakeGit.ExpectedVariables(Path.Combine(bin, "gh")))
            {
                ["HOME"] = "/h-test",
                ["USER"] = "u-test",
                ["TMPDIR"] = "/t-test",
                ["PATH"] = PollRunner.FixedPath,
            });
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData(0, null)]
    [InlineData(2, "unreachable")]
    [InlineData(128, "unreachable")]
    public async Task Check_OnlyExitZeroPasses(int exit, string? expected)
    {
        Set("git-exit-code", exit.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(expected, await Check("Alpha", 7));

        Assert.Single(FakeGit.Calls(bin));
        Assert.Equal(exit == 0 ? 1 : 0, FakeGit.Calls(bin, "gh").Count);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("1")]
    [InlineData("4")]
    public async Task Check_WhenTheLoginCheckExitsNonZero_IsLoginCheckFailed(string exit)
    {
        Set("gh-exit-code", exit);

        Assert.Equal("login_check_failed", await Check("Alpha", 7));

        Assert.Single(FakeGit.Calls(bin));
        Assert.Single(FakeGit.Calls(bin, "gh"));
        Assert.Contains(PrWaiting.LoginCheckFailed, PrWaiting.All);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("Alpha")]
    [InlineData("factory")]
    public async Task Check_ExercisesTheLogin_WithTheFixedArgvCwdStdinAndEnvironment(string project)
    {
        Assert.Null(await Check(project, 7));

        JsonElement call = Assert.Single(FakeGit.Calls(bin, "gh"));
        Assert.Equal(["api", "--hostname", "github.com", "--method", "GET", "--silent", "user"],
            call.GetProperty("argv").EnumerateArray().Select(item => item.GetString()!));
        Assert.EndsWith(Path.Combine(Path.GetFileName(folder), "root"), call.GetProperty("cwd").GetString()!,
            StringComparison.Ordinal);
        Assert.Equal("", call.GetProperty("stdin").GetString());
        FakeGit.AssertEnvironment(call.GetProperty("env"),
            new Dictionary<string, string>(FakeGit.ExpectedVariables(Path.Combine(bin, "gh")))
            {
                ["HOME"] = "/h-test",
                ["USER"] = "u-test",
                ["TMPDIR"] = "/t-test",
                ["PATH"] = PollRunner.FixedPath,
            });
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("1")]
    [InlineData("4")]
    public async Task PublicRepo_WhoseLsRemotePassesWhileTheLoginFails_StartsNothing(string exit)
    {
        Set("gh-exit-code", exit);
        using WatcherRig rig = new();
        WriteGitFolder(Path.Combine(rig.Root, "Alpha", ".git"));
        rig.Output([WatcherRig.Pr("Alpha", 1, request: "review")]);
        using Watcher watcher = new(
            rig.Settings, rig.Status, rig.Poller(), NewCheck(), rig.Tag, rig.Runner, rig.Ledger, clock);

        await watcher.PollOnceAsync(CancellationToken.None);

        Assert.Single(FakeGit.Calls(bin));
        Assert.Single(FakeGit.Calls(bin, "gh"));
        Assert.Empty(rig.Runner.Calls);
        Assert.Empty(rig.Status.Current.Runs);
        Assert.Empty(rig.Ledger.Entries);
        Assert.Equal(PrWaiting.LoginCheckFailed, Assert.Single(rig.Status.Current.Prs).Waiting);
        foreach (string file in Directory.EnumerateFiles(rig.DataFolder, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("MARKER-STD", File.ReadAllText(file), StringComparison.Ordinal);
        }

        File.Delete(Path.Combine(bin, "gh-exit-code"));
        await watcher.PollOnceAsync(CancellationToken.None);

        Assert.Equal("review", Assert.Single(rig.Runner.Calls).Request);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("none", false)]
    [InlineData("empty-folder", false)]
    [InlineData("no-head", false)]
    [InlineData("bad-head", false)]
    [InlineData("no-objects", false)]
    [InlineData("no-refs", false)]
    [InlineData("commondir", false)]
    [InlineData("folder", true)]
    [InlineData("detached", true)]
    [InlineData("file", true)]
    public async Task Check_OfAProjectWithoutItsOwnGit_NeverAsksTheRootsOrigin(string kind, bool passes)
    {
        WriteGitFolder(Path.Combine(root, ".git"));
        string git = Path.Combine(root, "Alpha", ".git");
        if (kind is "none" or "empty-folder" or "file")
        {
            Directory.Delete(git, recursive: true);
        }

        switch (kind)
        {
            case "empty-folder":
                Directory.CreateDirectory(git);
                break;
            case "no-head":
                File.Delete(Path.Combine(git, "HEAD"));
                break;
            case "bad-head":
                File.WriteAllText(Path.Combine(git, "HEAD"), "junk\n");
                break;
            case "no-objects":
                Directory.Delete(Path.Combine(git, "objects"));
                break;
            case "no-refs":
                Directory.Delete(Path.Combine(git, "refs"));
                break;
            case "commondir":
                File.WriteAllText(Path.Combine(git, "commondir"), "../../.git\n");
                break;
            case "detached":
                File.WriteAllText(Path.Combine(git, "HEAD"), WatcherRig.ShaA + "\n");
                break;
            case "file":
                File.WriteAllText(git, "gitdir: /elsewhere\n");
                break;
            default:
                break;
        }

        Assert.Equal(passes ? null : PrWaiting.Unreachable, await Check("Alpha", 7));

        Assert.Equal(passes ? 1 : 0, FakeGit.Calls(bin).Count);
        Assert.Equal(passes ? 1 : 0, FakeGit.Calls(bin, "gh").Count);
    }

    [NotWindowsFact(SkipReasons.Reviews)]
    public async Task Check_GitAndLogin_ShareOneLimitOf15Seconds()
    {
        Set("gh-hang", "");
        FakeGit.WriteScript(bin, "git", "#!/bin/sh\n: > '" + bin + "/git-in'\nuntil [ -e '" + bin
            + "/git-go' ]; do sleep 0.02; done\n");
        Task<string?> check = Check("Alpha", 7);
        await WatcherRig.WaitFor(() => Task.FromResult(File.Exists(Path.Combine(bin, "git-in"))), "git to start",
            StartBound);
        clock.Advance(TimeSpan.FromSeconds(14));
        Set("git-go", "");
        int[] pids = await WaitForStart("gh");

        clock.Advance(TimeSpan.FromSeconds(1));

        Assert.Equal(PrWaiting.Timeout, await check.WaitAsync(KillBound));
        await WaitUntilGone(pids);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Check_WithoutGitOrGh_IsUnreachable_AndRunsNothing(string program)
    {
        File.Delete(Path.Combine(bin, program));

        Assert.Equal(PrWaiting.Unreachable, await Check("Alpha", 7));

        Assert.Empty(FakeGit.Calls(bin));
        Assert.Empty(FakeGit.Calls(bin, "gh"));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Check_WhenTheStartFails_IsUnreachable(string program)
    {
        FakeGit.WriteScript(bin, program, "#!/no/such/interpreter\n");

        Assert.Equal(PrWaiting.Unreachable, await Check("Alpha", 7));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("Gamma", 7)]
    [InlineData("NotAProject", 7)]
    [InlineData("../root/Alpha", 7)]
    [InlineData("Alpha", 0)]
    [InlineData("Alpha", -1)]
    [InlineData("Alpha", 1_000_000_000)]
    public async Task Check_OfAnUnknownProjectOrABadNumber_RunsNothing(string project, int number)
    {
        Assert.Equal(PrWaiting.Unreachable, await Check(project, number));

        Assert.Empty(FakeGit.Calls(bin));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Check_WithTooMuchOutput_IsKilled_AndUnreachable(string program)
    {
        Set(program + "-flood", "");

        Assert.Equal(PrWaiting.Unreachable, await Check("Alpha", 7).WaitAsync(StartBound));
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Check_StillRunningAfter15Seconds_IsKilledWithItsTree_AndTimeout(string program)
    {
        Set(program + "-hang", "");
        Task<string?> check = Check("Alpha", 7);
        int[] pids = await WaitForStart(program);

        clock.Advance(TimeSpan.FromSeconds(15) - TimeSpan.FromMilliseconds(1));
        Assert.All(pids, pid => Assert.True(WatcherRig.IsRunning(pid)));
        Assert.False(check.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(PrWaiting.Timeout, await check.WaitAsync(KillBound));
        await WaitUntilGone(pids);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Check_Cancelled_IsKilledWithItsTree_AndThrows(string program)
    {
        Set(program + "-hang", "");
        using CancellationTokenSource stop = new();
        Task<string?> check = Check("Alpha", 7, stop.Token);
        int[] pids = await WaitForStart(program);

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(KillBound));
        await WaitUntilGone(pids);
    }

    [NotWindowsTheory(SkipReasons.Reviews)]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Host_StoppedDuringACheck_KillsIt_StartsNothing_AndKeepsNoOutput(string program)
    {
        Set(program + "-hang", "");
        string data;
        int[] pids;
        FakeReviewRunner runner = new();
        string host = Path.Combine(folder, "host");
        using (PrWatchFactory factory = new(host, ownsFolder: false))
        {
            FakeJobPy.Write(root, Path.Combine(folder, "poll-calls.jsonl"));
            FakeJobPy.SetOutput(root, "{\"prs\":[" + WatcherRig.Pr("Alpha", 1).ToJsonString() + "],\"skipped\":[]}");
            factory.FactoryRoot = root;
            JsonObject settings = new()
            {
                ["enabled"] = true,
                ["factoryRoot"] = root,
                ["claudePath"] = TestFactoryRoot.FakeClaude(folder),
                ["quietMinutes"] = 0,
            };
            data = factory.CreateDataFolder();
            File.WriteAllText(Path.Combine(data, SettingsStore.FileName), settings.ToJsonString());
            factory.TestServices = services =>
            {
                services.AddSingleton<IReviewRunner>(runner);
                services.AddSingleton<IRepositoryCheck>(NewCheck());
            };
            using HttpClient client = factory.CreateTokenClient();
            pids = await WaitForStart(program);
        }

        await WaitUntilGone(pids);
        Assert.Empty(runner.Calls);
        Assert.Single(FakeGit.Calls(bin));
        foreach (string file in Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("MARKER-STD", File.ReadAllText(file), StringComparison.Ordinal);
        }
    }

    private static void WriteGitFolder(string git)
    {
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        Directory.CreateDirectory(Path.Combine(git, "refs"));
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/develop\n");
    }

    private RepositoryCheck NewCheck()
    {
        return new RepositoryCheck(clock, bin)
        {
            ReadVariable = name => variables.TryGetValue(name, out string? value) ? value : null,
        };
    }

    private Task<string?> Check(string project, int number, CancellationToken cancellationToken = default)
    {
        return NewCheck().CheckAsync(root, project, number, cancellationToken);
    }

    private void Set(string name, string content)
    {
        File.WriteAllText(Path.Combine(bin, name), content);
    }

    private async Task<int[]> WaitForStart(string program)
    {
        await WatcherRig.WaitFor(() => Task.FromResult(FakeGit.Started(bin, program) is not null),
            "the fake " + program + " to start", StartBound);
        return FakeGit.Started(bin, program)!;
    }

    private static Task WaitUntilGone(int[] pids)
    {
        return WatcherRig.WaitFor(() => Task.FromResult(!pids.Any(WatcherRig.IsRunning)), "the processes to be gone",
            KillBound);
    }
}
