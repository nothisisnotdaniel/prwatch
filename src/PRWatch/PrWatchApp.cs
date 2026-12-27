using System.Reflection;
using PRWatch.Page;

namespace PRWatch;

/// <summary>PRWatch's values for RoomKit's core: names, port, release repository and version, and the
/// wiring of its two sides, the worker (<see cref="WorkerServices"/>) and the page (<see cref="PageRoutes"/>). PRWatch
/// has no factory module and no job format.</summary>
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

    /// <summary>The app's options. The version is this assembly's informational version (<c>dev</c> without
    /// <c>-p:Version</c>), never RoomKit's.</summary>
    public static RoomKitOptions Options { get; } = new()
    {
        AppName = "PRWatch",
        ShortName = "PRWatch",
        DataFolderName = "PRWatch",
        SolutionFileName = "PRWatch.slnx",
        DefaultPort = 8101,
        ReleaseRepository = "nothisisnotdaniel/prwatch",
        InformationalVersion = typeof(PrWatchApp).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
    };

    /// <summary>The data folder: the folder of RoomKit's token file (config <c>TokenFile</c>, else
    /// <c>~/Library/Application Support/PRWatch</c>).</summary>
    public static string DataFolder(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        string? tokenFile = configuration["TokenFile"];
        if (!string.IsNullOrWhiteSpace(tokenFile))
        {
            return Path.GetDirectoryName(Path.GetFullPath(tokenFile))!;
        }

        string data = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return Path.Combine(data, Options.DataFolderName);
    }

    /// <summary>Registers the worker side. The page side needs no service of its own: it gets
    /// <see cref="Link.IWorkerLink"/> from here and the clock from RoomKit.</summary>
    public static void AddServices(RoomServices services)
    {
        ArgumentNullException.ThrowIfNull(services);
        WorkerServices.Add(services, DataFolder(services.Configuration));
    }

    /// <summary>Maps the page side's routes.</summary>
    public static void Map(RoomRoutes routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        PageRoutes.Map(routes, DataFolder(routes.App.Configuration));
    }
}
