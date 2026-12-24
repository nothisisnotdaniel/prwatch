using System.Net.Http.Headers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace PRWatch.Tests;

/// <summary>Hosts PRWatch in memory (no real port) with its own temp folder, deleted on dispose. The host gets
/// <c>--TokenFile=&lt;temp&gt;/PRWatch/access-token</c> and <c>--environment=Production</c>, so RoomKit's data
/// folder (token, push and update settings) is the temp one, never <c>~/Library/Application Support/PRWatch</c>.
/// Clients send <c>Host: 127.0.0.1:8101</c>. No host runs git: the repository check
/// is a <see cref="FakeRepositoryCheck"/>. The clock is <see cref="Clock"/> (a fixed fake) and
/// <see cref="FactoryRoot"/>, when set, is passed as <c>--FactoryRoot</c>.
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

    private readonly bool ownsFolder;

    private readonly ManualResetEventSlim stallRelease = new(initialState: false);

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

    /// <summary>Extra test services, added after the app's own (so they win), set before the host starts.</summary>
    public Action<IServiceCollection>? TestServices { get; set; }

    /// <summary>Extra host settings (for example <c>PollTimeoutSeconds</c>), set before the host starts.</summary>
    public Dictionary<string, string> Settings { get; } = new(StringComparer.Ordinal);

    /// <summary>How long the harness waits for the host to build and start before it fails the test with
    /// <see cref="HostBuildTimedOutText"/>; set before the host starts.</summary>
    public TimeSpan HostBuildTimeout { get; set; } = DefaultHostBuildTimeout;

    /// <summary>Test-only: when <c>true</c> (set before the host starts) the host build blocks inside
    /// <c>Build()</c>, before the host is built, until the factory is disposed.</summary>
    public bool StallHostBuild { get; set; }

    /// <summary>The app's clock.</summary>
    public FakeClock Clock { get; } = new(FakeClock.DefaultNow);

    /// <summary>Makes the data folder (<c>0700</c>) before the host starts, for files a test writes first.</summary>
    public string CreateDataFolder()
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(DataFolder);
        }
        else
        {
            Directory.CreateDirectory(
                DataFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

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
            services.AddSingleton<IRepositoryCheck>(new FakeRepositoryCheck());
            TestServices?.Invoke(services);
            if (StallHostBuild)
            {
                stallRelease.Wait(StallLimit);
            }
        });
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
            throw new TimeoutException(HostBuildTimedOutText);
        }

        return build.GetAwaiter().GetResult();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            stallRelease.Set();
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
