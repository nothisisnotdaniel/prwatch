using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The Mac worker: a generic host with the services of <see cref="WorkerServices"/>, without Kestrel, that
/// listens on nothing. The user runs it with <c>version</c>, one of <see cref="RemoteCommands"/>,
/// <see cref="PathsCommand"/> or <see cref="DevicesCommand"/>. The page server starts it (<c>WorkerProcess</c>) with
/// stdin as a pipe that it holds open: when stdin ends, the page server is gone and the worker stops. It connects to
/// the page server first (<see cref="PageConnection"/>) and only then polls, so a worker the page server refuses does
/// nothing.</summary>
internal static class WorkerApp
{
    public const string ShortName = "PRWatch.Worker";

    /// <summary>This assembly's informational version (<c>dev</c> without <c>-p:Version</c>).</summary>
    public static string Version { get; } = typeof(WorkerApp).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";

    private static WindowsJob? job;

    /// <summary>The entry point. No top-level statements: they would make a second global <c>Program</c> beside the page
    /// server's.</summary>
    public static Task<int> Main(string[] args)
    {
        return RunAsync(args, Protect);
    }

    /// <summary>The whole program. <paramref name="protect"/> makes sure that every program the worker starts ends with
    /// it; when it can't, nothing is started. A test gives one that fails.</summary>
    internal static async Task<int> RunAsync(string[] args, Func<bool> protect)
    {
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(protect);
        DevOptions dev = DevOptions.ReadOrExit(args, Version);
        if (args is ["version"])
        {
            Console.WriteLine(ShortName + " " + Version);
            return 0;
        }

        if (RemoteCommands.IsCommand(args))
        {
            return await new RemoteCommands(Console.In, Console.Out, Version)
                .RunAsync(args, Environment.MachineName, CancellationToken.None);
        }

        if (PathsCommand.IsCommand(args))
        {
            return new PathsCommand(Console.In, Console.Out, TimeProvider.System).Run(args);
        }

        if (DevicesCommand.IsCommand(args))
        {
            return new DevicesCommand(Console.In, Console.Out, TimeProvider.System).Run(args);
        }

        if (!protect())
        {
            Console.Error.WriteLine(OperatingSystem.IsWindows()
                ? "The review worker can't make sure that its programs end with it."
                : "The review worker can't lead its own process group.");
            return 1;
        }

        using IHost host = Build(args, dev);
        try
        {
            await host.RunAsync();
        }
        catch (OperationCanceledException)
        {
            // Stopped before it was connected.
        }

        return 0;
    }

    /// <summary>The host. Its configuration is the command line alone: no environment and no file.</summary>
    private static IHost Build(string[] args, DevOptions dev)
    {
        HostApplicationBuilder builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration.AddCommandLine(args);
        builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        IServiceCollection services = builder.Services;
        services.TryAddSingleton(TimeProvider.System);
        string tokenFile = DataPaths.TokenFile(builder.Configuration["TokenFile"]);
        services.AddSingleton(provider => new PageConnection(
            provider.GetRequiredService<IWorkerLink>,
            tokenFile,
            dev.Port ?? DevOptions.DefaultPort,
            Version,
            provider.GetRequiredService<TimeProvider>(),
            provider.GetRequiredService<ILogger<PageConnection>>())
        {
            Files = PageFiles(Path.GetDirectoryName(tokenFile)!, HostSystem.Current),
        });
        // Started in this order, stopped in the reverse one: the link closes first, then the watcher and the run end.
        services.AddHostedService<StdinWatcher>();
        services.AddHostedService<PageConnector>();
        WorkerServices.Add(services, builder.Configuration, Path.GetDirectoryName(tokenFile)!, dev.ToolPath);
        services.AddHostedService<PageServing>();
        return builder.Build();
    }

    /// <summary>Where the worker looks for a page server on another machine. On Windows nowhere: files that were copied
    /// from a Mac must not lead it away from the page on this machine.</summary>
    internal static RemoteFiles? PageFiles(string folder, HostSystem system)
    {
        ArgumentNullException.ThrowIfNull(system);
        return system.IsWindows ? null : new RemoteFiles(folder);
    }

    private static bool Protect()
    {
        if (!OperatingSystem.IsWindows())
        {
            return LeadProcessGroup();
        }

        // Never disposed: the job must last as long as this process, whose end closes its handle and with it ends every
        // child.
        job = ProtectOnWindows();
        return job is not null;
    }

    /// <summary>Puts this process, and so every program it starts, into a job that ends with it; <c>null</c> when that
    /// fails.</summary>
    [SupportedOSPlatform("windows")]
    private static WindowsJob? ProtectOnWindows()
    {
        WindowsJob? made = WindowsJob.Create();
        if (made is not null && !made.AddCurrentProcess())
        {
            made.Dispose();
            return null;
        }

        return made;
    }

    /// <summary>Makes this process the leader of its own process group, so that the page server can end whatever a
    /// dead worker left behind (its children stay in the group).</summary>
    private static bool LeadProcessGroup()
    {
        return SetProcessGroup(0, 0) == 0 || GetProcessGroup() == Environment.ProcessId;
    }

    // DllImport, not LibraryImport: the generated code would need AllowUnsafeBlocks.
    [DllImport("libc", EntryPoint = "setpgid", SetLastError = true)]
    private static extern int SetProcessGroup(int pid, int group);

    [DllImport("libc", EntryPoint = "getpgrp")]
    private static extern int GetProcessGroup();

    /// <summary>Stops the host when stdin ends.</summary>
    private sealed class StdinWatcher : IHostedService
    {
        private readonly IHostApplicationLifetime lifetime;

        public StdinWatcher(IHostApplicationLifetime lifetime)
        {
            this.lifetime = lifetime;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            // A blocking read on its own thread: it may never end, and it holds nothing up at the exit.
            Thread reader = new(ReadToEnd) { IsBackground = true, Name = "stdin" };
            reader.Start();
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }

        private void ReadToEnd()
        {
            try
            {
                using Stream input = Console.OpenStandardInput();
                byte[] ignored = new byte[256];
                while (input.Read(ignored, 0, ignored.Length) > 0)
                {
                }
            }
            catch (IOException)
            {
                // No stdin is an ended one.
            }

            lifetime.StopApplication();
        }
    }

    /// <summary>Holds up the start of the services after it until the page server has accepted this worker.</summary>
    private sealed class PageConnector : IHostedService
    {
        private readonly PageConnection connection;

        public PageConnector(PageConnection connection)
        {
            this.connection = connection;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            return connection.ConnectAsync(cancellationToken);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            return Task.CompletedTask;
        }
    }

    /// <summary>Answers the page server's calls, once every service runs.</summary>
    private sealed class PageServing : BackgroundService
    {
        private readonly PageConnection connection;

        public PageServing(PageConnection connection)
        {
            this.connection = connection;
        }

        protected override Task ExecuteAsync(CancellationToken stoppingToken)
        {
            return connection.ServeAsync(stoppingToken);
        }
    }
}
