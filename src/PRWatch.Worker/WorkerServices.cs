using System.Collections.Immutable;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The worker side's services: all that needs the factory roots, starts a process or writes PRWatch's files.
/// The page side reaches them only through <see cref="IWorkerLink"/>.</summary>
internal static class WorkerServices
{
    /// <summary>Registers the status and settings stores, the usage ledger and the update lock (all in the data
    /// folder <paramref name="folder"/>, clock from the container), loads the settings at start, so an unreadable
    /// file shows in the status at once, removes an update lock that PRWatch left behind, and adds the watcher with
    /// its poll runner, the repository check and the review runner (<see cref="ClaudeReviewRunner"/> with the config
    /// value <c>RunTimeoutSeconds</c>, unless one is already registered), which is stopped with the app, the
    /// registering of devices (<see cref="DeviceRequests"/>), the list of used waiting taps (<see cref="UsedTaps"/>)
    /// and the real <see cref="IWorkerLink"/> (<see cref="WorkerLink"/>). <paramref name="toolPath"/> is the checked
    /// <c>--ToolPath</c> of a <c>dev</c> build (<see cref="DevOptions"/>): the folder where <c>git</c> and <c>gh</c>
    /// are looked up first; <c>null</c> in every release.</summary>
    public static void Add(IServiceCollection services, IConfiguration configuration, string folder, string? toolPath)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(folder);
        string? factoryRoot = configuration["FactoryRoot"];
        string searchPath = SearchPath(toolPath);
        services.AddSingleton(provider => new StatusStore(
            folder, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new SettingsStore(
            folder, factoryRoot, provider.GetRequiredService<StatusStore>(),
            provider.GetRequiredService<TimeProvider>(), provider.GetRequiredService<HostSystem>()));
        services.AddHostedService<SettingsLoader>();
        services.AddSingleton(_ => new UpdateLock(folder));
        services.AddHostedService<UpdateLockCleaner>();
        services.AddSingleton(provider => new UsageLedger(
            folder, provider.GetRequiredService<StatusStore>(), provider.GetRequiredService<TimeProvider>()));
        services.TryAddSingleton(HostSystem.Current);
        services.AddSingleton(provider => PollRunner.FromConfiguration(
            configuration,
            provider.GetRequiredService<HostSystem>().IsWindows
                ? new WindowsPrograms(
                    WindowsFolders.Known(), () => provider.GetRequiredService<SettingsStore>().Current, toolPath)
                : null));
        services.TryAddSingleton<IRepositoryCheck>(provider =>
            new RepositoryCheck(provider.GetRequiredService<TimeProvider>(), searchPath));
        services.TryAddSingleton<IGitHubCalls>(provider =>
            new GitHubCalls(provider.GetRequiredService<TimeProvider>(), searchPath));
        services.TryAddSingleton<IReviewTag>(provider => new ReviewTag(
            folder,
            provider.GetRequiredService<IGitHubCalls>(),
            provider.GetRequiredService<TimeProvider>(),
            Environment.MachineName));
        services.TryAddSingleton<IReviewRunner>(provider => new ClaudeReviewRunner(
            provider.GetRequiredService<SettingsStore>(),
            provider.GetRequiredService<StatusStore>(),
            provider.GetRequiredService<UsageLedger>(),
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<UpdateLock>(),
            ClaudeReviewRunner.TimeoutFrom(configuration))
        {
            SearchPath = searchPath,
        });
        // Hosted services stop in reverse order: the watcher first, then the running claude run.
        services.AddHostedService<RunnerStopper>();
        services.AddSingleton<Watcher>();
        services.AddHostedService(provider => provider.GetRequiredService<Watcher>());
        services.TryAddSingleton(DeviceRandom.Secure);
        services.AddSingleton(provider => new DeviceRequests(
            folder,
            Environment.MachineName,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<DeviceRandom>()));
        services.AddHostedService(provider => new FaceIdKeeper(
            new DeviceFiles(folder, provider.GetRequiredService<TimeProvider>())));
        services.AddSingleton(provider => new UsedTaps(folder, provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IWorkerLink, WorkerLink>();
    }

    /// <summary>Where <c>git</c> and <c>gh</c> are looked up: <see cref="PollRunner.FixedPath"/>, after
    /// <paramref name="toolPath"/> when there is one. Children never get it as their <c>PATH</c>.</summary>
    internal static string SearchPath(string? toolPath)
    {
        return toolPath is null ? PollRunner.FixedPath : toolPath + ":" + PollRunner.FixedPath;
    }

    /// <summary>Builds the settings store when the host starts, and has it look at its file from then on.</summary>
    private sealed class SettingsLoader : IHostedService
    {
        private readonly IServiceProvider services;

        public SettingsLoader(IServiceProvider services)
        {
            this.services = services;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            services.GetRequiredService<SettingsStore>().StartLooking();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>At start, before the watcher, ends the runs no instance is going to end (recorded as <c>stopped</c>,
    /// unless a run of another instance holds the lock) after it removes a <c>.update.lock</c> that holds PRWatch's
    /// marker when the marker's owner is no longer running (a run that never reached its end; a second instance never
    /// removes a live run's lock) and writes the lock's holder to the status when it changed. Any other
    /// <c>.update.lock</c> is the updater's and stays.</summary>
    private sealed class UpdateLockCleaner : IHostedService
    {
        private readonly UpdateLock updateLock;

        private readonly StatusStore status;

        private readonly TimeProvider time;

        public UpdateLockCleaner(UpdateLock updateLock, StatusStore status, TimeProvider time)
        {
            this.time = time;
            this.updateLock = updateLock;
            this.status = status;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            updateLock.ReleaseLeftBehind();
            string? holder = updateLock.Holder();
            bool leftOver = holder != LockHolder.Run
                && status.Current.Runs.Values.Any(run => run.EndedAt is null);
            if (status.Current.UpdateLock != holder || leftOver)
            {
                DateTimeOffset now = time.GetUtcNow();
                status.Update(previous => previous with
                {
                    UpdateLock = holder,
                    Runs = leftOver
                        ? previous.Runs.ToImmutableSortedDictionary(
                            run => run.Key,
                            run => run.Value.EndedAt is null
                                ? run.Value with { EndedAt = now, Result = RunStatus.Stopped }
                                : run.Value,
                            StringComparer.Ordinal)
                        : previous.Runs,
                });
            }

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>At start, makes the marker for devices that were registered before there was one
    /// (<see cref="DeviceFiles.KeepFaceId"/>).</summary>
    private sealed class FaceIdKeeper : IHostedService
    {
        private readonly DeviceFiles files;

        public FaceIdKeeper(DeviceFiles files)
        {
            this.files = files;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            files.KeepFaceId();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>Stops the <see cref="ClaudeReviewRunner"/> (kills a running run, recorded as <c>stopped</c>)
    /// when the host stops.</summary>
    private sealed class RunnerStopper : IHostedService
    {
        private readonly IReviewRunner runner;

        public RunnerStopper(IReviewRunner runner)
        {
            this.runner = runner;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return runner is ClaudeReviewRunner claude ? claude.StopAsync(cancellationToken) : Task.CompletedTask;
        }
    }
}
