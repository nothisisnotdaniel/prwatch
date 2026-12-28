using System.Text.Json;

namespace PRWatch.Tests;

/// <summary>A whole machine on a <see cref="FakeGitHub"/>: a <see cref="WatcherRig"/> with the real <see cref="ReviewTag"/>
/// and, unless the test wants the fake one, the real <see cref="ClaudeReviewRunner"/> with a <see cref="FakeClaude"/>.</summary>
internal sealed class TagMachine : IDisposable
{
    private ClaudeReviewRunner? runner;

    public TagMachine(FakeGitHub gitHub, string name, bool realRunner = true)
    {
        Name = name;
        GitHub = gitHub;
        Calls = gitHub.Machine();
        Rig = new WatcherRig();
        MakePrivate(Rig.DataFolder);
        ClaudeCalls = Path.Combine(Rig.Folder, "claude-calls.jsonl");
        Claude = FakeClaude.Write(Path.Combine(Rig.Folder, "claude-bin"), ClaudeCalls);
        string tools = Path.Combine(Rig.Folder, "gh-bin");
        FakeGit.WriteGh(tools);
        Rig.Change("{\"claudePath\":" + JsonSerializer.Serialize(Claude) + "}");
        Rig.MakeTag = rig => new ReviewTag(rig.DataFolder, Calls, rig.Clock, Name);
        if (realRunner)
        {
            Rig.MakeRunner = rig => runner = new ClaudeReviewRunner(rig.Settings, rig.Status, rig.Ledger, rig.Clock,
                new UpdateLock(rig.DataFolder), TimeSpan.FromHours(2))
            {
                SearchPath = tools,
            };
        }

        Rig.Open();
    }

    public string Name { get; }

    public FakeGitHub GitHub { get; }

    public GitHubMachine Calls { get; }

    public WatcherRig Rig { get; }

    public string Claude { get; }

    public string ClaudeCalls { get; }

    public ClaudeReviewRunner Runner => runner ?? throw new InvalidOperationException("the fake runner is in use");

    /// <summary>This machine's label, once it has a <c>machine-id</c>.</summary>
    public string Label => TagLabel.For(
        Name, Guid.Parse(File.ReadAllText(Path.Combine(Rig.DataFolder, ReviewTag.IdFileName)).Trim()));

    public static void MakePrivate(string folder)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    /// <summary>The path of a file in the folder of Alpha's PR <paramref name="number"/>.</summary>
    public string PrFile(int number, string name)
    {
        return Path.Combine(Rig.Root, "factory", "prs", "Alpha-" + number, name);
    }

    /// <summary>Moves this machine's clock and GitHub's.</summary>
    public void Advance(TimeSpan by)
    {
        GitHub.Clock.Advance(by);
        Rig.Clock.Advance(by);
    }

    /// <summary>One poll, moving the clocks over the wait of each claim in it.</summary>
    public async Task Poll()
    {
        Task poll = Rig.Poll();
        while (!poll.IsCompleted)
        {
            await WatcherRig.WaitFor(() => Task.FromResult(poll.IsCompleted || IsSettling()), "the poll or its claim");
            if (!poll.IsCompleted)
            {
                Advance(ReviewTag.SettleTime);
            }
        }

        await poll;
    }

    /// <summary>True while a claim waits for its second read.</summary>
    public bool IsSettling()
    {
        return Rig.Clock.HasTimerIn(ReviewTag.SettleTime);
    }

    /// <summary>Waits until the <c>claude</c> of the run has recorded its call, and gives it.</summary>
    public async Task<JsonElement> WaitForClaude()
    {
        await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Calls(ClaudeCalls).Count > 0), "the run of claude");
        return Assert.Single(FakeJobPy.Calls(ClaudeCalls));
    }

    public Task WaitForEnd()
    {
        return WatcherRig.WaitFor(() => Task.FromResult(!Runner.IsBusy), "the end of the run");
    }

    public void Dispose()
    {
        if (runner is not null)
        {
            runner.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            runner.Dispose();
        }

        Rig.Dispose();
    }
}
