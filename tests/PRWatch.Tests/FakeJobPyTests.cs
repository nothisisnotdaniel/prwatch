using System.Diagnostics;

namespace PRWatch.Tests;

/// <summary>The fake <c>job.py</c>'s held poll, run directly with <c>python3</c> in the test's own temp folder: it
/// blocks until <c>poll-release</c>, but never past its deadline, so a test that forgets to release it cannot hang
/// the run.</summary>
public sealed class FakeJobPyTests : IDisposable
{
    private const string Output = "{\"prs\":[],\"skipped\":[\"held\"]}";

    private readonly string folder = Directory.CreateTempSubdirectory("prwatch-fakejobpy-").FullName;
    private readonly string root;

    public FakeJobPyTests()
    {
        root = TestFactoryRoot.Create(folder);
        FakeJobPy.Write(root, Path.Combine(folder, "poll-calls.jsonl"));
        FakeJobPy.SetOutput(root, Output);
    }

    public void Dispose()
    {
        FakeJobPy.Release(root);
        Directory.Delete(folder, recursive: true);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public void HoldDeadline_IsAtMostAMinute()
    {
        Assert.InRange(FakeJobPy.HoldSeconds, 1, 60);
        Assert.NotEqual(0, FakeJobPy.HoldExpiredExit);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task HeldPoll_NeverReleased_EndsAtItsDeadline_WithAFailureAndNoOutput()
    {
        FakeJobPy.Hold(root);
        FakeJobPy.SetHoldSeconds(root, 1);

        using Process poll = StartPoll();
        Task<string> stdout = poll.StandardOutput.ReadToEndAsync();
        Task<string> stderr = poll.StandardError.ReadToEndAsync();
        await poll.WaitForExitAsync().WaitAsync(WatcherRig.Bound);

        Assert.True(FakeJobPy.Started(root));
        Assert.Equal(FakeJobPy.HoldExpiredExit, poll.ExitCode);
        Assert.Equal("", await stdout.WaitAsync(WatcherRig.Bound));
        await stderr.WaitAsync(WatcherRig.Bound);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task HeldPoll_ReleasedBeforeItsDeadline_PrintsTheOutput()
    {
        FakeJobPy.Hold(root);

        using Process poll = StartPoll();
        Task<string> stdout = poll.StandardOutput.ReadToEndAsync();
        Task<string> stderr = poll.StandardError.ReadToEndAsync();
        try
        {
            await WatcherRig.WaitFor(() => Task.FromResult(FakeJobPy.Started(root) || poll.HasExited), "the held poll");
            Assert.False(poll.HasExited, "the poll ended before it was released");
        }
        finally
        {
            FakeJobPy.Release(root);
        }

        await poll.WaitForExitAsync().WaitAsync(WatcherRig.Bound);

        Assert.Equal(0, poll.ExitCode);
        Assert.Equal(Output, await stdout.WaitAsync(WatcherRig.Bound));
        await stderr.WaitAsync(WatcherRig.Bound);
    }

    private Process StartPoll()
    {
        ProcessStartInfo start = new("python3")
        {
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (string argument in new[] { Path.Combine(root, "factory", "tools", "job.py"), "pr", "poll" })
        {
            start.ArgumentList.Add(argument);
        }

        Process process = Process.Start(start)!;
        process.StandardInput.Close();
        return process;
    }
}
