using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PRWatch.Link;

namespace PRWatch.Tests;

/// <summary>Hosts PRWatch in memory (no real port) with its own temp folder, deleted on dispose. The host gets
/// <c>--TokenFile=&lt;temp&gt;/PRWatch/access-token</c> and <c>--environment=Production</c>, so RoomKit's data
/// folder (token, push and update settings) is the temp one, never <c>~/Library/Application Support/PRWatch</c>.
/// Clients send <c>Host: 127.0.0.1:8101</c>. No host runs git: the repository check
/// is a <see cref="FakeRepositoryCheck"/>. The clock is <see cref="Clock"/> (a fixed fake) and
/// <see cref="FactoryRoot"/>, when set, is passed as <c>--FactoryRoot</c>.
/// The worker's services run in the page server's host, and no worker is ever started: the starter is taken out. With
/// <see cref="WithoutWorker"/> they are left out too, and the page has only its own end of the connection.
/// Every host gets <c>hostBuilder:reloadConfigOnChange=false</c>: no configuration file watcher, so no FSEvents
/// stream per host, which stalled host builds under load (docs/test-host.md). The host build and start is bounded by
/// <see cref="HostBuildTimeout"/> and fails with <see cref="HostBuildTimedOutText"/>.</summary>
internal sealed class PrWatchFactory : WebApplicationFactory<Program>
{
    public const string Environment = "Production";

    public const string LoopbackBase = "http://127.0.0.1:8101/";

    /// <summary>The host setting that turns off the reload watchers of the default configuration files.</summary>
    public const string ReloadConfigOnChangeKey = "hostBuilder:reloadConfigOnChange";

    /// <summary>The fixed failure text when the host build and start outlast <see cref="HostBuildTimeout"/>.</summary>
    public const string HostBuildTimedOutText =
        "PrWatchFactory: the in-memory PRWatch host build did not finish within HostBuildTimeout "
        + "(see docs/test-host.md).";

    /// <summary>The default bound on the host build and start, well under HostFactoryResolver's own 5 min.</summary>
    public static readonly TimeSpan DefaultHostBuildTimeout = TimeSpan.FromSeconds(60);

    /// <summary>The longest a forced stall (<see cref="StallHostBuild"/>) blocks when the factory is never
    /// disposed.</summary>
    private static readonly TimeSpan StallLimit = TimeSpan.FromMinutes(2);

    /// <summary>How long after <see cref="CreateHost"/> has thrown its timeout a forced stall of a factory that is
    /// never disposed ends on its own (docs/test-host.md).</summary>
    private static readonly TimeSpan StallGrace = TimeSpan.FromSeconds(5);

    private readonly bool ownsFolder;

    private readonly ManualResetEventSlim stallRelease = new(initialState: false);

    /// <summary>Guards <see cref="stallRelease"/> and the three stall flags below.</summary>
    private readonly object stallGate = new();

    private readonly TaskCompletionSource stallEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Set by Dispose: a build thread that has not yet entered the stall skips it.</summary>
    private bool stallClosed;

    /// <summary>The build thread is inside the stall wait.</summary>
    private bool inStall;
    private readonly TaskCompletionSource stallEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary><see cref="stallRelease"/> is disposed: nothing calls Set or Wait on it any more.</summary>
    private bool stallReleaseDisposed;

    private Task<IHost>? abandonedBuild;

    public PrWatchFactory()
        : this(Path.Combine(Path.GetTempPath(), "prwatch-test-" + Guid.NewGuid().ToString("N")), ownsFolder: true)
    {
    }

    /// <summary>A host on <paramref name="tempFolder"/>; the folder is deleted on dispose only when
    /// <paramref name="ownsFolder"/>.</summary>
    public PrWatchFactory(string tempFolder, bool ownsFolder)
    {
        TempFolder = tempFolder;
        this.ownsFolder = ownsFolder;
        Directory.CreateDirectory(TempFolder);
        TokenFile = Path.Combine(TempFolder, "PRWatch", "access-token");
        // The in-memory host's default Host is "localhost" with no port, which the Host check refuses.
        ClientOptions.BaseAddress = new Uri(LoopbackBase);
    }

    /// <summary>This factory's own temp folder.</summary>
    public string TempFolder { get; }

    /// <summary>The token file the hosted app uses (created by RoomKit on start).</summary>
    public string TokenFile { get; }

    /// <summary>The data folder: the token file's folder.</summary>
    public string DataFolder => Path.GetDirectoryName(TokenFile)!;

    /// <summary>The factory root passed as <c>--FactoryRoot</c> (set before the host starts); none when
    /// <c>null</c>.</summary>
    public string? FactoryRoot { get; set; }

    /// <summary>Leaves the worker's services out, so the page asks whoever connects to <c>/api/worker</c>; set before
    /// the host starts.</summary>
    public bool WithoutWorker { get; set; }

    /// <summary>The system the page and the worker's services take themselves to be on: the Mac's, on whichever system
    /// the test runs; set before the host starts.</summary>
    public HostSystem System { get; set; } = HostSystem.Mac;

    /// <summary>Extra test services, added after the app's own (so they win), set before the host starts.</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    /// <summary>Extra host settings (for example <c>PollTimeoutSeconds</c>), set before the host starts.</summary>
    public Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal);

    /// <summary>How long the harness waits for the host to build and start before it fails the test with
    /// <see cref="HostBuildTimedOutText"/>; set before the host starts.</summary>
    public TimeSpan HostBuildTimeout { get; set; } = DefaultHostBuildTimeout;

    /// <summary>Test-only: when <c>true</c> (set before the host starts) the host build blocks inside
    /// <c>Build()</c>, before the host is built, until the factory is disposed or, never disposed, a short grace after
    /// <see cref="CreateHost"/> has thrown its timeout.</summary>
    public bool StallHostBuild { get; set; }

    /// <summary>Test-only: run on the build thread just before the guarded stall section (only with
    /// <see cref="StallHostBuild"/>); set before the host starts.</summary>
    public Action? BeforeStall { get; set; }

    /// <summary>Test-only: completes when the build thread has left the stall section or has skipped it, faulted
    /// with any exception thrown there.</summary>
    public Task StallEnded => stallEnded.Task;

    /// <summary>Test-only: completes when the build thread is inside the stall section (set under the stall lock
    /// right after the stall is entered); never completes when the stall is skipped.</summary>
    public Task StallEntered => stallEntered.Task;

    /// <summary>The app's clock.</summary>
    public FakeClock Clock { get; } = new(FakeClock.DefaultNow);

    /// <summary>Makes the private data folder before the host starts, for files a test writes first.</summary>
    public string CreateDataFolder()
    {
        Assert.True(PrivateFolder.MakeOrCheck(DataFolder));
        return DataFolder;
    }

    /// <summary>The stored token; call after the host has started (the first client does that).</summary>
    public string ReadToken()
    {
        return File.ReadAllText(TokenFile).Trim();
    }

    /// <summary>A client that sends <c>Authorization: Bearer &lt;token&gt;</c> on every request.</summary>
    public HttpClient CreateTokenClient()
    {
        HttpClient client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ReadToken());
        return client;
    }

    /// <summary>WebApplicationFactory hands every host setting to <c>Program</c> as <c>--key=value</c>.</summary>
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting(ReloadConfigOnChangeKey, "false");
        builder.UseSetting("TokenFile", TokenFile);
        if (FactoryRoot is not null)
        {
            builder.UseSetting("FactoryRoot", FactoryRoot);
        }

        foreach (KeyValuePair<string, string> setting in Settings)
        {
            builder.UseSetting(setting.Key, setting.Value);
        }

        builder.UseEnvironment(Environment);
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(System);
            // With --RemoteWorkers there is none to take out.
            if (services.SingleOrDefault(service => service.ImplementationType == typeof(WorkerStarter)) is { } starter)
            {
                services.Remove(starter);
            }

            if (!WithoutWorker)
            {
                AddWorker(services);
            }

            TestServices?.Invoke(services);
            if (StallHostBuild)
            {
                BeforeStall?.Invoke();
                Stall();
            }
        });
    }

    /// <summary>The worker's services in this host instead of the connection to a worker program, with the config
    /// values that the page server would hand to it.</summary>
    private void AddWorker(IServiceCollection services)
    {
        services.Remove(services.Single(service => service.ServiceType == typeof(IWorkerLink)));
        Dictionary<string, string?> values = Settings.ToDictionary(
            setting => setting.Key, string? (setting) => setting.Value, StringComparer.OrdinalIgnoreCase);
        values["TokenFile"] = TokenFile;
        values["FactoryRoot"] = FactoryRoot;
        IConfiguration configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        WorkerServices.Add(services, configuration, DataFolder, toolPath: null);
        services.AddSingleton<IRepositoryCheck>(new FakeRepositoryCheck());
        services.AddSingleton<IReviewTag>(new FakeReviewTag());
        services.Remove(services.Single(service => service.ServiceType == typeof(IWorkerLink)));
        services.AddSingleton<IWorkerLink>(
            provider => new LocalTaps(ActivatorUtilities.CreateInstance<WorkerLink>(provider)));
    }

    /// <summary>Stands for the connection from the page server on the worker's machine: here the page calls the worker
    /// directly, and a tap or change without a connection would count as remote.</summary>
    private sealed class LocalTaps : IWorkerLink
    {
        private readonly ITapLink worker;

        public LocalTaps(ITapLink worker)
        {
            this.worker = worker;
        }

        public Task<WorkerState> GetStateAsync()
        {
            return worker.GetStateAsync();
        }

        public Task<RequestAnswer> SubmitRequestAsync(RequestCommand command)
        {
            return worker.SubmitRequestAsync(command, TapOrigin.Local);
        }

        public Task<DeviceAnswer> RegisterDeviceAsync(DeviceCommand command)
        {
            return worker.RegisterDeviceAsync(command);
        }

        public Task<SettingsAnswer> ChangeSettingsAsync(SettingsCommand command)
        {
            return worker.ChangeSettingsAsync(command, TapOrigin.Local);
        }
    }

    /// <summary>The forced stall on the build thread: waits until Dispose or the grace after the timeout releases
    /// it (at most <see cref="StallLimit"/>), and skips the wait once Dispose has run. A build whose stall was
    /// skipped stops there, because its factory is gone and nothing would dispose the host.</summary>
    private void Stall()
    {
        lock (stallGate)
        {
            if (stallClosed)
            {
                stallEnded.TrySetResult();
                throw new OperationCanceledException("PrWatchFactory: disposed before the forced stall.");
            }

            inStall = true;
            stallEntered.TrySetResult();
        }

        try
        {
            stallRelease.Wait(StallLimit);
        }
        catch (Exception error)
        {
            lock (stallGate)
            {
                inStall = false;
            }

            stallEnded.TrySetException(error);
            throw;
        }

        lock (stallGate)
        {
            inStall = false;
        }

        stallEnded.TrySetResult();
    }

    /// <summary>Releases the stall unless its event is already disposed.</summary>
    private void ReleaseStall()
    {
        lock (stallGate)
        {
            if (!stallReleaseDisposed)
            {
                stallRelease.Set();
            }
        }
    }

    /// <summary>Dispose's end of the stall: release it, wait at most <see cref="HostBuildTimeout"/> for the build
    /// thread to leave it, then dispose the event, but never while a thread may still be in it.</summary>
    private void EndStall()
    {
        bool waitForThread;
        lock (stallGate)
        {
            stallClosed = true;
            waitForThread = inStall;
        }

        ReleaseStall();
        if (waitForThread)
        {
            ((IAsyncResult)stallEnded.Task).AsyncWaitHandle.WaitOne(HostBuildTimeout);
        }

        lock (stallGate)
        {
            if (!inStall && !stallReleaseDisposed)
            {
                stallReleaseDisposed = true;
                stallRelease.Dispose();
            }
        }
    }

    /// <summary>Builds and starts the host on its own thread and waits at most <see cref="HostBuildTimeout"/>; past
    /// that the test fails with <see cref="HostBuildTimedOutText"/> instead of hanging for HostFactoryResolver's
    /// 5 min. An exception of the build itself is rethrown as it is.</summary>
    protected override IHost CreateHost(IHostBuilder builder)
    {
        Task<IHost> build = Task.Factory.StartNew(
            () => base.CreateHost(builder),
            CancellationToken.None,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
        if (!((IAsyncResult)build).AsyncWaitHandle.WaitOne(HostBuildTimeout))
        {
            abandonedBuild = build;
            // The test learns of the failure now; a factory it never disposes ends its stall a short grace later.
            _ = Task.Delay(StallGrace).ContinueWith(
                _ => ReleaseStall(), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
            throw new TimeoutException(HostBuildTimedOutText);
        }

        return build.GetAwaiter().GetResult();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            EndStall();
            DisposeAbandonedBuild();
        }

        base.Dispose(disposing);
        if (disposing && ownsFolder && Directory.Exists(TempFolder))
        {
            Directory.Delete(TempFolder, recursive: true);
        }
    }

    /// <summary>Disposes a host whose build outlasted the bound but finished after the release, waiting at most
    /// <see cref="HostBuildTimeout"/>; a build still running then is left behind.</summary>
    private void DisposeAbandonedBuild()
    {
        Task<IHost>? build = Interlocked.Exchange(ref abandonedBuild, null);
        if (build is null || !((IAsyncResult)build).AsyncWaitHandle.WaitOne(HostBuildTimeout))
        {
            return;
        }

        if (build.IsCompletedSuccessfully)
        {
            build.Result.Dispose();
        }
    }
}
