using PRWatch.Page;

namespace PRWatch;

/// <summary>One started worker (<see cref="WorkerProcess"/>; a fake in the tests).</summary>
internal interface IWorkerRun : IDisposable
{
    /// <summary>Completes when the worker has exited.</summary>
    public Task Exited { get; }

    /// <summary>Asks the worker to stop: ends its stdin.</summary>
    public void Ask();

    /// <summary>Kills the worker and whatever is left of its process group.</summary>
    public void KillGroup();
}

/// <summary>Keeps one worker running while the page server runs. After every exit it kills what is left of the worker's
/// process group and only then starts the next one, after <see cref="FirstDelay"/>, doubled each time up to
/// <see cref="MaxDelay"/>; a worker that was connected for <see cref="SteadyAfter"/> starts the delays anew. When the
/// page server stops, it asks the worker to stop and kills its group after <see cref="StopTimeout"/>.</summary>
internal sealed class WorkerStarter : IHostedService
{
    public static readonly TimeSpan FirstDelay = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxDelay = TimeSpan.FromSeconds(60);

    public static readonly TimeSpan SteadyAfter = TimeSpan.FromSeconds(60);

    /// <summary>Under the 10 s in which the worker must be gone, and launchd's 20 s.</summary>
    public static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(8);

    private readonly Func<IWorkerRun?> start;

    private readonly WorkerConnection connection;

    private readonly TimeProvider time;

    private readonly IHostApplicationLifetime lifetime;

    private readonly ILogger<WorkerStarter> log;

    private Task loop = Task.CompletedTask;

    /// <summary><paramref name="start"/> starts a worker, or gives <c>null</c> when it can't.</summary>
    public WorkerStarter(Func<IWorkerRun?> start, WorkerConnection connection, TimeProvider time,
        IHostApplicationLifetime lifetime, ILogger<WorkerStarter> log)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(lifetime);
        ArgumentNullException.ThrowIfNull(log);
        this.start = start;
        this.connection = connection;
        this.time = time;
        this.lifetime = lifetime;
        this.log = log;
    }

    /// <summary>The first worker starts once the page server listens.</summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lifetime.ApplicationStarted.Register(() => loop = Task.Run(RunAsync));
        return Task.CompletedTask;
    }

    /// <summary>Waits until the worker is gone; <see cref="RunAsync"/> began to stop it when the app did.</summary>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        return loop;
    }

    private async Task RunAsync()
    {
        CancellationToken stopping = lifetime.ApplicationStopping;
        TimeSpan delay = FirstDelay;
        while (!stopping.IsCancellationRequested)
        {
            DateTimeOffset startedAt = time.GetUtcNow();
            using (IWorkerRun? run = start())
            {
                if (run is not null)
                {
                    await WatchAsync(run, stopping);
                }
            }

            if (stopping.IsCancellationRequested)
            {
                return;
            }

            if (connection.ConnectedFor(startedAt) >= SteadyAfter)
            {
                delay = FirstDelay;
            }

            log.LogWarning("The review worker isn't running. Starting it again in {Seconds} s.", delay.TotalSeconds);
            try
            {
                await Task.Delay(delay, time, stopping);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = delay * 2 > MaxDelay ? MaxDelay : delay * 2;
        }
    }

    /// <summary>Returns when the worker has exited and its group is killed.</summary>
    private async Task WatchAsync(IWorkerRun run, CancellationToken stopping)
    {
        try
        {
            await run.Exited.WaitAsync(stopping);
        }
        catch (OperationCanceledException)
        {
            run.Ask();
            try
            {
                await run.Exited.WaitAsync(StopTimeout, time);
            }
            catch (TimeoutException)
            {
                log.LogWarning("The review worker didn't stop in time and is killed.");
            }
        }
        finally
        {
            run.KillGroup();
        }

        await run.Exited;
    }
}
