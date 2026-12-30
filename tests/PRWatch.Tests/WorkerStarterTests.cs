using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary><see cref="WorkerStarter"/> with a fake worker and a fake clock: the waits between two starts, when they
/// begin anew, and the stop.</summary>
public sealed class WorkerStarterTests : IDisposable
{
    private readonly FakeClock clock = new(FakeClock.DefaultNow);

    private readonly WorkerConnection connection;

    private readonly Lifetime lifetime = new();

    private readonly BlockingCollection<FakeRun> runs = [];

    /// <summary>The due times of the timers the starter armed, in order.</summary>
    private readonly BlockingCollection<TimeSpan> waits = [];

    private readonly WorkerStarter starter;

    private bool canStart = true;

    public WorkerStarterTests()
    {
        connection = new WorkerConnection(clock);
        starter = new WorkerStarter(Start, connection, clock, lifetime, NullLogger<WorkerStarter>.Instance);
    }

    public void Dispose()
    {
        lifetime.Dispose();
        runs.Dispose();
        waits.Dispose();
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task NoWorker_BeforeThePageServerListens()
    {
        await starter.StartAsync(CancellationToken.None);
        Assert.Empty(runs);

        lifetime.Started.Cancel();
        FakeRun run = NextRun();

        Assert.False(run.Killed);
        await StopAsync(run);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task EveryExit_DoublesTheWait_UpToAMinute()
    {
        await Begin();
        FakeRun run = NextRun();
        foreach (int seconds in new[] { 1, 2, 4, 8, 16, 32, 60, 60 })
        {
            run.Exit();
            Assert.Equal(TimeSpan.FromSeconds(seconds), NextWait());
            // What the dead worker left behind is killed before the next one starts.
            Assert.True(run.Killed);
            Assert.True(run.Disposed);
            Assert.Empty(runs);
            await FireAsync(seconds);
            run = NextRun();
        }

        await StopAsync(run);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task AWorkerThatCantBeStarted_IsTriedAgain()
    {
        canStart = false;
        await Begin();
        Assert.Equal(TimeSpan.FromSeconds(1), NextWait());
        await FireAsync(1);
        Assert.Equal(TimeSpan.FromSeconds(2), NextWait());
        canStart = true;
        await FireAsync(2);

        await StopAsync(NextRun());
    }

    [NotWindowsTheory(SkipReasons.MacPrograms)]
    [InlineData(59, 4)]
    [InlineData(60, 1)]
    public async Task AMinuteConnected_StartsTheWaitsAnew(int connectedSeconds, int nextWait)
    {
        await Begin();
        FakeRun run = NextRun();
        foreach (int seconds in new[] { 1, 2 })
        {
            run.Exit();
            Assert.Equal(TimeSpan.FromSeconds(seconds), NextWait());
            await FireAsync(seconds);
            run = NextRun();
        }

        FakeSocket socket = new();
        Task connected = connection.RunAsync(socket, CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(connectedSeconds));
        socket.End();
        await connected;
        run.Exit();

        Assert.Equal(TimeSpan.FromSeconds(nextWait), NextWait());
        await StopAsync(null);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Stop_AsksTheWorker_AndStartsNoOther()
    {
        await Begin();
        FakeRun run = NextRun();
        run.ExitWhenAsked = true;

        await StopAsync(run);

        Assert.True(run.Asked);
        Assert.True(run.Killed);
        Assert.Empty(runs);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Stop_KillsAWorkerThatDoesNotEnd_InUnderTenSeconds()
    {
        await Begin();
        FakeRun run = NextRun();
        run.ExitWhenAsked = false;
        lifetime.Stopping.Cancel();
        Task stopped = starter.StopAsync(CancellationToken.None);

        Assert.Equal(WorkerStarter.StopTimeout, NextWait());
        Assert.True(WorkerStarter.StopTimeout < TimeSpan.FromSeconds(10));
        Assert.True(run.Asked);
        Assert.False(run.Killed);
        await FireAsync(WorkerStarter.StopTimeout.TotalSeconds);
        await stopped.WaitAsync(WatcherRig.Bound);

        Assert.True(run.Killed);
        Assert.Empty(runs);
    }

    [NotWindowsFact(SkipReasons.MacPrograms)]
    public async Task Stop_DuringAWait_StartsNoOther()
    {
        await Begin();
        NextRun().Exit();
        NextWait();

        await StopAsync(null);

        Assert.Empty(runs);
    }

    private async Task Begin()
    {
        clock.TimerCreating = due => waits.Add(due);
        await starter.StartAsync(CancellationToken.None);
        lifetime.Started.Cancel();
    }

    private FakeRun? Start()
    {
        if (!canStart)
        {
            return null;
        }

        FakeRun run = new();
        runs.Add(run);
        return run;
    }

    private FakeRun NextRun()
    {
        Assert.True(runs.TryTake(out FakeRun? run, WatcherRig.Bound), "no worker was started");
        return run;
    }

    private TimeSpan NextWait()
    {
        Assert.True(waits.TryTake(out TimeSpan wait, WatcherRig.Bound), "no wait began");
        return wait;
    }

    /// <summary>Ends the wait just begun. <see cref="FakeClock.TimerCreating"/> tells of a timer just before it is
    /// armed, so this waits until it is.</summary>
    private async Task FireAsync(double seconds)
    {
        await WatcherRig.WaitFor(() => Task.FromResult(clock.HasTimer), "the armed timer");
        clock.Advance(TimeSpan.FromSeconds(seconds));
    }

    private async Task StopAsync(FakeRun? run)
    {
        lifetime.Stopping.Cancel();
        run?.Exit();
        await starter.StopAsync(CancellationToken.None).WaitAsync(WatcherRig.Bound);
    }

    private sealed class FakeRun : IWorkerRun
    {
        private readonly TaskCompletionSource exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool ExitWhenAsked { get; set; }

        public bool Asked { get; private set; }

        public bool Killed { get; private set; }

        public bool Disposed { get; private set; }

        public Task Exited => exited.Task;

        public void Exit()
        {
            exited.TrySetResult();
        }

        public void Ask()
        {
            Asked = true;
            if (ExitWhenAsked)
            {
                Exit();
            }
        }

        public void KillGroup()
        {
            Killed = true;
            Exit();
        }

        public void Dispose()
        {
            Disposed = true;
        }
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        public CancellationTokenSource Started { get; } = new();

        public CancellationTokenSource Stopping { get; } = new();

        public CancellationToken ApplicationStarted => Started.Token;

        public CancellationToken ApplicationStopping => Stopping.Token;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
            Stopping.Cancel();
        }

        public void Dispose()
        {
            Started.Dispose();
            Stopping.Dispose();
        }
    }
}
