using System.Reflection;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch;

/// <summary>PRWatch's values for RoomKit's core: names, port, release repository and version, and the
/// wiring of the page server: its routes (<see cref="PageRoutes"/>), the worker's connection
/// (<see cref="WorkerConnection"/>) and the worker's starter (<see cref="WorkerStarter"/>). PRWatch has no factory module
/// and no job format.</summary>
internal static class PrWatchApp
{
    public const string SettingsRoute = "/api/settings";

    public const string StatusRoute = "/api/status";

    public const string PrsRoute = "/api/prs";

    public const string LimitsRoute = "/api/limits";

    public const string ReviewRoute = "/api/prs/review";

    public const string MergeRoute = "/api/prs/merge";

    public const string CancelRoute = "/api/prs/cancel";

    /// <summary>The updater's last result and last check, read-only (<see cref="UpdateInfo"/>).</summary>
    public const string UpdateResultRoute = "/api/update-result";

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

    /// <summary>Registers the worker's connection as the page's <see cref="IWorkerLink"/> and the starter that keeps the
    /// worker running. The clock comes from RoomKit.</summary>
    public static void AddServices(RoomServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        IConfiguration configuration = services.Configuration;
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
        WorkerRoute.Map(routes, Options.DefaultPort, Version ?? "");
    }
}
