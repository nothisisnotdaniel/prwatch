using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace PRWatch.Tests;

/// <summary>The check before a <c>claude</c> start (job 497, AC-2, AC-4 and AC-5), with a <see cref="FakeGit"/> in the
/// test's own folder, a <see cref="FakeClock"/> and no network.</summary>
public sealed class RepositoryCheckTests : IDisposable
{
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
        FakeGit.WriteGh(bin);
    }

    public void Dispose()
    {
        Directory.Delete(folder, recursive: true);
    }

    [Theory]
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

    [Theory]
    [InlineData(0, null)]
    [InlineData(2, "unreachable")]
    [InlineData(128, "unreachable")]
    public async Task Check_OnlyExitZeroPasses(int exit, string? expected)
    {
        Set("exit-code", exit.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.Equal(expected, await Check("Alpha", 7));

        Assert.Single(FakeGit.Calls(bin));
    }

    [Theory]
    [InlineData("git")]
    [InlineData("gh")]
    public async Task Check_WithoutGitOrGh_IsUnreachable_AndRunsNothing(string program)
    {
        File.Delete(Path.Combine(bin, program));

        Assert.Equal(PrWaiting.Unreachable, await Check("Alpha", 7));

        Assert.Empty(FakeGit.Calls(bin));
    }

    [Fact]
    public async Task Check_WhenTheStartFails_IsUnreachable()
    {
        FakeGit.WriteScript(bin, "git", "#!/no/such/interpreter\n");

        Assert.Equal(PrWaiting.Unreachable, await Check("Alpha", 7));
    }

    [Theory]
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

    [Fact]
    public async Task Check_WithTooMuchOutput_IsKilled_AndUnreachable()
    {
        Set("flood", "");

        Assert.Equal(PrWaiting.Unreachable, await Check("Alpha", 7).WaitAsync(WatcherRig.Bound));
    }

    [Fact]
    public async Task Check_StillRunningAfter15Seconds_IsKilledWithItsTree_AndTimeout()
    {
        Set("hang", "");
        Task<string?> check = Check("Alpha", 7);
        int[] pids = await WaitForStart();

        clock.Advance(TimeSpan.FromSeconds(15) - TimeSpan.FromMilliseconds(1));
        Assert.All(pids, pid => Assert.True(WatcherRig.IsRunning(pid)));
        Assert.False(check.IsCompleted);
        clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(PrWaiting.Timeout, await check.WaitAsync(WatcherRig.Bound));
        await WaitUntilGone(pids);
    }

    [Fact]
    public async Task Check_Cancelled_IsKilledWithItsTree_AndThrows()
    {
        Set("hang", "");
        using CancellationTokenSource stop = new();
        Task<string?> check = Check("Alpha", 7, stop.Token);
        int[] pids = await WaitForStart();

        await stop.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check.WaitAsync(WatcherRig.Bound));
        await WaitUntilGone(pids);
    }

    [Fact]
    public async Task Host_StoppedDuringACheck_KillsIt_StartsNothing_AndKeepsNoOutput()
    {
        Set("hang", "");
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
            pids = await WaitForStart();
        }

        await WaitUntilGone(pids);
        Assert.Empty(runner.Calls);
        Assert.Single(FakeGit.Calls(bin));
        foreach (string file in Directory.EnumerateFiles(data, "*", SearchOption.AllDirectories))
        {
            Assert.DoesNotContain("MARKER-STD", File.ReadAllText(file), StringComparison.Ordinal);
        }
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

    private async Task<int[]> WaitForStart()
    {
        await WatcherRig.WaitFor(() => Task.FromResult(FakeGit.Started(bin) is not null), "the fake git to start");
        return FakeGit.Started(bin)!;
    }

    private static Task WaitUntilGone(int[] pids)
    {
        return WatcherRig.WaitFor(() => Task.FromResult(!pids.Any(WatcherRig.IsRunning)), "the processes to be gone");
    }
}
