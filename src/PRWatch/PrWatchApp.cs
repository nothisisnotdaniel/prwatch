using System.Reflection;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch;

/// <summary>PRWatch's values for RoomKit's core: names, port, release repository and version, and the
/// wiring of the page server: its routes (<see cref="PageRoutes"/>), the worker's connection
/// (<see cref="WorkerConnection"/>) and the worker's starter (<see cref="WorkerStarter"/>). With
/// <see cref="RemoteWorkersName"/> it starts no worker and serves those on other machines instead
/// (<see cref="RemoteWorkers"/>, <c>docs/remote-worker.md</c>). PRWatch has no factory module and no job
/// format.</summary>
internal static class PrWatchApp
{
    public const string SettingsRoute = "/api/settings";

    public const string StatusRoute = "/api/status";

    public const string PrsRoute = "/api/prs";

    public const string LimitsRoute = "/api/limits";

    public const string ReviewRoute = "/api/prs/review";

    public const string MergeRoute = "/api/prs/merge";

    public const string CancelRoute = "/api/prs/cancel";

    /// <summary>Gives the challenge that one tap signs with Face ID.</summary>
    public const string ChallengeRoute = "/api/prs/challenge";

    /// <summary>The taps that wait for a worker that is away (<see cref="WaitingTaps"/>), read-only.</summary>
    public const string WaitingTapsRoute = "/api/waiting-taps";

    public const string DevicesRoute = "/api/devices";

    public const string StartDeviceRoute = "/api/devices/start";

    public const string RegisterDeviceRoute = "/api/devices/register";

    /// <summary>The updater's last result and last check, read-only (<see cref="UpdateInfo"/>).</summary>
    public const string UpdateResultRoute = "/api/update-result";

    /// <summary>The paired workers on other machines, which are connected, and the pairing that runs
    /// (<see cref="RemoteRoute"/>).</summary>
    public const string ConnectionRoute = "/api/connection";

    /// <summary>Turns every connected worker on another machine off.</summary>
    public const string AllOffRoute = "/api/workers/off";

    /// <summary>Removes a paired worker.</summary>
    public const string RemoveWorkerRoute = "/api/workers/remove";

    /// <summary>The switch for workers on other machines, read from the command line only.</summary>
    public const string RemoteWorkersName = "RemoteWorkers";

    public const string BadRemoteWorkersText = "--RemoteWorkers must be true or false.";

    public const string RemoteWorkersNeedHostText =
        "--RemoteWorkers needs --TailnetHost, the name that the workers connect to.";

    public const string NoRemoteWorkersOnWindowsText =
        "--RemoteWorkers doesn't work on Windows yet: the page serves only this PC.";

    /// <summary>The page server's version: this assembly's informational version (<c>dev</c> without
    /// <c>-p:Version</c>), never RoomKit's.</summary>
    private static readonly string? Version = typeof(PrWatchApp).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    /// <summary>The development values on this process's own command line. A refused one ends the process here, before
    /// RoomKit starts anything (<see cref="DevOptions.ReadOrExit"/>).</summary>
    private static readonly DevOptions Dev = DevOptions.ReadOrExit(
        [.. Environment.GetCommandLineArgs().Skip(1)], Version);

    /// <summary>The app's options. The port is 8101 unless a <c>dev</c> build got a <c>--Port</c>.</summary>
    public static RoomKitOptions Options { get; } = new()
    {
        AppName = "PRWatch",
        ShortName = "PRWatch",
        DataFolderName = DataPaths.FolderName,
        SolutionFileName = "PRWatch.slnx",
        DefaultPort = Dev.Port ?? DevOptions.DefaultPort,
        ReleaseRepository = "nothisisnotdaniel/prwatch",
        InformationalVersion = Version,
    };

    /// <summary>The data folder: the folder of RoomKit's token file (config <c>TokenFile</c>, else
    /// <c>~/Library/Application Support/PRWatch</c>).</summary>
    public static string DataFolder(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return DataPaths.DataFolder(configuration["TokenFile"]);
    }

    /// <summary>True with <c>--RemoteWorkers true</c> on the command line; a value from the environment or a config file
    /// doesn't count. <c>null</c> for another value than <c>true</c> or <c>false</c>.</summary>
    public static bool? ServesRemoteWorkers(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        IEnumerable<IConfigurationProvider> providers = (configuration as IConfigurationRoot)?.Providers ?? [];
        string? given = null;
        foreach (CommandLineConfigurationProvider provider in providers.OfType<CommandLineConfigurationProvider>())
        {
            given = provider.TryGet(RemoteWorkersName, out string? value) ? value ?? "" : given;
        }

        return given is null ? false : bool.TryParse(given, out bool remote) ? remote : null;
    }

    /// <summary>Registers the worker's connection as the page's <see cref="IWorkerLink"/> and the starter that keeps the
    /// worker running, or, with <see cref="RemoteWorkersName"/>, what serves the workers on other machines. The clock
    /// comes from RoomKit.</summary>
    public static void AddServices(RoomServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        IConfiguration configuration = services.Configuration;
        if (ServesRemoteWorkers(configuration) is not { } remote)
        {
            Refuse(BadRemoteWorkersText);
            return;
        }

        services.Services.TryAddSingleton(HostSystem.Current);
        services.Services.AddSingleton(provider =>
            new LinkGate(LinkProtocol.Number, provider.GetRequiredService<TimeProvider>()));
        services.Services.AddSingleton<IWaitingTaps>(new WaitingTapsFile(DataFolder(configuration)));
        services.Services.AddSingleton<WaitingTaps>();
        if (remote && OperatingSystem.IsWindows())
        {
            Refuse(NoRemoteWorkersOnWindowsText);
            return;
        }

        if (remote)
        {
            AddRemoteWorkers(services.Services, configuration);
            return;
        }

        services.Services.AddSingleton<WorkerConnection>();
        services.Services.AddSingleton<IWorkerLink>(provider => provider.GetRequiredService<WorkerConnection>());
        services.Services.AddSingleton<Func<IWorkerRun?>>(() => WorkerProcess.Start(WorkerProcess.StartInfo(
            Environment.ProcessPath, AppContext.BaseDirectory, configuration, Dev,
            Environment.GetEnvironmentVariable)));
        services.Services.AddHostedService<WorkerStarter>();
    }

    /// <summary>Maps the page's routes and the one the worker connects to.</summary>
    public static void Map(RoomRoutes routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        PageRoutes.Map(routes, DataFolder(routes.App.Configuration));
        if (routes.App.Services.GetService<RemoteHost>() is { } host)
        {
            RemoteRoute.Map(routes, host);
            return;
        }

        RemoteRoute.MapWithout(routes, routes.App.Services.GetRequiredService<HostSystem>());
        WorkerRoute.Map(routes, Options.DefaultPort);
    }

    private static void AddRemoteWorkers(IServiceCollection services, IConfiguration configuration)
    {
        // RoomKit has checked both values already.
        string? host = configuration["TailnetHost"];
        if (string.IsNullOrWhiteSpace(host))
        {
            Refuse(RemoteWorkersNeedHostText);
            return;
        }

        services.AddSingleton(new RemoteHost(host, configuration.GetValue<int?>("TailnetPort")));
        services.AddSingleton<IKnownWorkers>(new KnownWorkersFile(DataFolder(configuration)));
        services.AddSingleton(RemoteRandom.Secure);
        services.AddSingleton<Pairings>();
        services.AddSingleton<RemoteWorkers>();
    }

    /// <summary>Ends the process with a fixed text, as <see cref="DevOptions.ReadOrExit"/> does.</summary>
    private static void Refuse(string text)
    {
        Console.Error.WriteLine(text);
        Environment.Exit(DevOptions.RefusedExitCode);
    }
}
