using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using PRWatch.Link;
using PRWatch.Page;

namespace PRWatch.Tests;

/// <summary>The page side's boundary, checked in the compiled code (<c>docs/worker-link.md</c>): nothing reachable
/// from <c>PRWatch.Page</c> or <c>PRWatch.Link</c> uses the worker's types, a process, a file or folder or native
/// code. <see cref="IWorkerLink"/> is where the page ends. The three exceptions are <see cref="UpdateInfo"/>, which
/// reads the updater's two files through <see cref="PrivateFileReader"/>, and <see cref="KnownWorkersFile"/> and
/// <see cref="WaitingTapsFile"/>, which keep the paired workers and the waiting taps through
/// <see cref="PrivateFolder"/>.</summary>
public sealed class PageBoundaryTests
{
    /// <summary>The worker side: all that knows a factory root, starts a process or keeps PRWatch's files.</summary>
    internal static readonly Type[] WorkerTypes =
    [
        typeof(WorkerServices), typeof(WorkerLink), typeof(StatusStore), typeof(SettingsStore), typeof(UsageLedger),
        typeof(UpdateLock), typeof(Watcher), typeof(PollRunner), typeof(IReviewRunner), typeof(ClaudeReviewRunner),
        typeof(ClaudeArgs), typeof(GameArgs), typeof(IRepositoryCheck), typeof(RepositoryCheck), typeof(GitAccess),
        typeof(ProgramPath), typeof(RequestWriter), typeof(FolderHandleWriter), typeof(PrivateFileWriter),
        typeof(PageConnection), typeof(RemoteFiles), typeof(RemoteDial), typeof(RemoteCommands),
        typeof(IReviewTag), typeof(ReviewTag), typeof(TagLabel), typeof(EarlierRounds), typeof(IGitHubCalls),
        typeof(GitHubCalls),
        typeof(RequestSigner), typeof(ITapLink), typeof(TapOrigin),
        typeof(WindowsPrograms), typeof(StoredFile),
        typeof(DeviceFiles), typeof(DeviceAddress), typeof(DeviceRequests), typeof(DevicesCommand),
        typeof(TapChecks), typeof(MachineId), typeof(UsedTaps),
    ];

    /// <summary>The types of <c>System.IO</c> that hold no file: everything else there is refused.</summary>
    private static readonly Type[] MemoryIo =
        [typeof(Stream), typeof(MemoryStream), typeof(IOException), typeof(TextReader), typeof(TextWriter),
            typeof(StringReader), typeof(StringWriter)];

    [Fact]
    public void PageAndLink_ReachNoWorkerType_Process_File_OrNativeCode()
    {
        CodeWalk walk = Walk(PageAssemblies.SelectMany(assembly => assembly.GetTypes()).Where(type =>
            type.Namespace is "PRWatch.Page" or "PRWatch.Link"));

        Assert.Empty(walk.Findings);
        // The walk went through the lambdas, the async bodies and the shared code behind them.
        IReadOnlySet<string> reached = walk.Reached;
        Assert.Contains("PRWatch.Limits.Build", reached);
        Assert.Contains("PRWatch.TokenBrake.Each", reached);
        Assert.Contains("PRWatch.RunJudge.IsRetry", reached);
        Assert.Contains("PRWatch.PrRules.IsRequestUsed", reached);
        Assert.Contains("PRWatch.UpdateInfo.Read", reached);
        Assert.Contains("PRWatch.KnownWorkersFile.Read", reached);
        Assert.Contains("PRWatch.WaitingTapsFile.Read", reached);
        Assert.Contains(reached, name => name.StartsWith("PRWatch.Page.PageRoutes+<SubmitRequest>", StringComparison.Ordinal)
            && name.EndsWith(".MoveNext", StringComparison.Ordinal));
        Assert.DoesNotContain(reached, name => name.StartsWith("PRWatch.PrivateFileReader", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(typeof(TakesAStore), "worker type PRWatch.StatusStore")]
    [InlineData(typeof(AsksForTheLedger), "worker type PRWatch.UsageLedger")]
    [InlineData(typeof(NamesTheLock), "worker type PRWatch.UpdateLock")]
    [InlineData(typeof(TakesTheWatcher), "worker type PRWatch.Watcher")]
    [InlineData(typeof(TakesARunner), "worker type PRWatch.IReviewRunner")]
    [InlineData(typeof(WritesARequest), "worker type PRWatch.RequestWriter")]
    [InlineData(typeof(StartsAProcess), "process System.Diagnostics.Process")]
    [InlineData(typeof(ReadsAFile), "file System.IO.File")]
    [InlineData(typeof(ListsAFolder), "file System.IO.Directory")]
    [InlineData(typeof(OpensAWriter), "file System.IO.StreamWriter")]
    [InlineData(typeof(SendsAFile), "file Microsoft.AspNetCore.Http.SendFileResponseExtensions")]
    [InlineData(typeof(ReadsAFactoryRoot), "RoomKit RoomKit.ProjectFinder")]
    [InlineData(typeof(CallsNativeCode), "native code PRWatch.Tests.PageBoundaryTests+CallsNativeCode")]
    [InlineData(typeof(ReadsAPrivateFile), "native code PRWatch.PrivateFileReader")]
    [InlineData(typeof(UsesAHelper), "file System.IO.File")]
    [InlineData(typeof(UsesAnInterface), "file System.IO.File")]
    [InlineData(typeof(UsesAStaticConstructor), "file System.IO.File")]
    [InlineData(typeof(UsesAnAsyncLambda), "file System.IO.File")]
    [InlineData(typeof(ReadsTheRootsInfo), "file System.IO.")]
    public void ForbiddenUse_IsReported(Type sample, string use)
    {
        CodeWalk walk = Walk([sample, .. sample.GetNestedTypes(BindingFlags.NonPublic)]);

        Assert.Contains(walk.Findings, finding => finding.Contains(" uses " + use, StringComparison.Ordinal));
    }

    /// <summary>The page server's program and the code it shares with the worker's.</summary>
    private static readonly Assembly[] PageAssemblies = [typeof(PrWatchApp).Assembly, typeof(IWorkerLink).Assembly];

    /// <summary>What the page server's program may use beyond the page itself.</summary>
    private static readonly Type[] PageServerOnly =
        [typeof(WorkerProcess), typeof(PrivateFileReader), typeof(PrivateFolder), typeof(WindowsFiles), typeof(WindowsJob)];

    [Fact]
    public void PageServersProgram_UsesNothingOfTheWorkersAssembly()
    {
        string worker = typeof(WorkerServices).Assembly.GetName().Name!;
        Assert.Equal("PRWatch.Worker", worker);
        foreach (Assembly assembly in PageAssemblies)
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), name => name.Name == worker);
        }
    }

    /// <summary>Every type of both assemblies, <c>PrWatchApp</c> and the starter included.</summary>
    [Fact]
    public void PageServersProgram_StartsAProcessOnlyInWorkerProcess()
    {
        CodeWalk walk = new(
            PageAssemblies,
            (used, _) => PageServerOnly.Contains(Outer(used)),
            member => Forbidden(member) is { } use && IsProcessUse(use) ? use : null);
        walk.Run(PageAssemblies.SelectMany(assembly => assembly.GetTypes())
            .Where(type => !PageServerOnly.Contains(Outer(type))));

        Assert.Empty(walk.Findings);
        Assert.Contains("PRWatch.WorkerStarter.StartAsync", walk.Reached);
    }

    [Fact]
    public void FactoryRoot_IsReadOnlyByWorkerProcess()
    {
        List<string> readers = [];
        foreach (string folder in new[] { "src/PRWatch", "src/PRWatch.Link" })
        {
            string full = RepoFiles.PathOf(folder);
            readers.AddRange(Directory.EnumerateFiles(full, "*.cs", SearchOption.AllDirectories)
                .Where(file => !Path.GetRelativePath(full, file).StartsWith("obj", StringComparison.Ordinal)
                    && File.ReadAllText(file).Contains("FactoryRoot\"", StringComparison.Ordinal))
                .Select(file => Path.GetFileName(file)));
        }

        Assert.Equal(["WorkerProcess.cs"], readers);
    }

    private static bool IsProcessUse(string use)
    {
        return use.StartsWith("process ", StringComparison.Ordinal)
            || use.StartsWith("native code ", StringComparison.Ordinal)
            || use.StartsWith("worker type ", StringComparison.Ordinal);
    }

    [Fact]
    public void EachWorkerType_IsReported()
    {
        foreach (Type type in WorkerTypes)
        {
            Assert.Equal("worker type " + type.FullName, Forbidden(type));
        }
    }

    private static CodeWalk Walk(IEnumerable<Type> roots)
    {
        CodeWalk walk = new(
            [.. PageAssemblies, typeof(WorkerServices).Assembly, typeof(PageBoundaryTests).Assembly], Stop, Forbidden);
        walk.Run(roots);
        return walk;
    }

    /// <summary>Behind the link is the worker; <see cref="PrivateFileReader"/> is allowed to <see cref="UpdateInfo"/>
    /// alone, <see cref="PrivateFolder"/> to <see cref="KnownWorkersFile"/> and
    /// <see cref="WaitingTapsFile"/>.</summary>
    private static bool Stop(Type used, Type? user)
    {
        return used == typeof(IWorkerLink)
            || (used == typeof(PrivateFileReader) && user == typeof(UpdateInfo))
            || (used == typeof(PrivateFolder) && (user == typeof(KnownWorkersFile) || user == typeof(WaitingTapsFile)));
    }

    private static string? Forbidden(MemberInfo member)
    {
        Type type = member as Type ?? member.DeclaringType ?? typeof(object);
        if (type.IsGenericType)
        {
            type = type.GetGenericTypeDefinition();
        }

        Type outer = Outer(type);
        if (WorkerTypes.Contains(outer))
        {
            return "worker type " + outer.FullName;
        }

        if (member is MethodBase { Attributes: var attributes } && attributes.HasFlag(MethodAttributes.PinvokeImpl))
        {
            return "native code " + type.FullName;
        }

        string space = outer.Namespace ?? "";
        if (outer == typeof(NativeLibrary)
            || (outer == typeof(Marshal) && member.Name.Contains("FunctionPointer", StringComparison.Ordinal)))
        {
            return "native code " + type.FullName;
        }

        if (outer == typeof(Process) || outer == typeof(ProcessStartInfo))
        {
            return "process " + type.FullName;
        }

        bool isFile = IsIn(space, "System.IO") ? !MemoryIo.Contains(outer)
            : IsIn(space, "Microsoft.Extensions.FileProviders") || IsIn(space, "Microsoft.Win32.SafeHandles")
                || member.Name.StartsWith("SendFile", StringComparison.Ordinal)
                || (outer.Name is "Results" or "TypedResults" && member.Name.EndsWith("File", StringComparison.Ordinal));
        if (isFile)
        {
            return "file " + type.FullName;
        }

        // RoomKit has file, git and process helpers: the page takes only what maps its routes.
        return outer.Assembly == typeof(RoomRoutes).Assembly && outer != typeof(RoomRoutes)
            ? "RoomKit " + type.FullName
            : null;
    }

    private static Type Outer(Type type)
    {
        while (type.DeclaringType is { } declaring)
        {
            type = declaring;
        }

        return type;
    }

    private static bool IsIn(string space, string parent)
    {
        return space == parent || space.StartsWith(parent + ".", StringComparison.Ordinal);
    }

    // --- one sample per forbidden use; none of this code runs ------------------------------------

    private static class TakesAStore
    {
        public static Delegate Route()
        {
            return (StatusStore store) => store.GetHashCode();
        }
    }

    private static class AsksForTheLedger
    {
        public static object Route(IServiceProvider services)
        {
            return services.GetRequiredService<UsageLedger>();
        }
    }

    private static class NamesTheLock
    {
        public static object? Route(IServiceProvider services)
        {
            return services.GetService(typeof(UpdateLock));
        }
    }

    private static class TakesTheWatcher
    {
        public static void Route(Watcher watcher)
        {
            watcher.PollSoon();
        }
    }

    private static class TakesARunner
    {
        public static bool Route(IReviewRunner runner)
        {
            return runner is null;
        }
    }

    private static class WritesARequest
    {
        public static bool Route(PrRequest request)
        {
            return RequestWriter.Write("/", request);
        }
    }

    private static class StartsAProcess
    {
        public static void Route()
        {
            using Process? process = Process.Start("true");
        }
    }

    private static class ReadsAFile
    {
        public static string Route()
        {
            return File.ReadAllText("settings");
        }
    }

    private static class ListsAFolder
    {
        public static string[] Route()
        {
            return Directory.GetDirectories("/");
        }
    }

    private static class OpensAWriter
    {
        public static void Route()
        {
            using StreamWriter writer = new("status");
        }
    }

    private static class SendsAFile
    {
        public static Task Route(HttpResponse response)
        {
            return response.SendFileAsync("status");
        }
    }

    private static class ReadsAFactoryRoot
    {
        public static int Route()
        {
            return ProjectFinder.Find("/").Count;
        }
    }

    private static class CallsNativeCode
    {
        public static int Route()
        {
            return GetPid();
        }

        [DllImport("libc", EntryPoint = "getpid")]
        private static extern int GetPid();
    }

    private static class ReadsAPrivateFile
    {
        public static object Route()
        {
            return PrivateFileReader.Read("/", "status", 1);
        }
    }

    private static class UsesAHelper
    {
        public static string Route()
        {
            return Helper.Read();
        }
    }

    private static class UsesAnInterface
    {
        public static string Route(IHelper helper)
        {
            return helper.Get();
        }
    }

    private static class UsesAStaticConstructor
    {
        public static int Route()
        {
            return HelperWithStart.Length;
        }
    }

    private static class UsesAnAsyncLambda
    {
        public static Func<Task<string>> Route()
        {
            return async () =>
            {
                await Task.Yield();
                return await File.ReadAllTextAsync("status");
            };
        }
    }

    private static class ReadsTheRootsInfo
    {
        public static object Route()
        {
            return FactoryInfoReader.Read("/");
        }
    }

    private interface IHelper
    {
        public string Get();
    }

    private sealed class FileHelper : IHelper
    {
        public string Get()
        {
            return Helper.Read();
        }
    }

    private static class Helper
    {
        public static string Read()
        {
            return File.ReadAllText("settings");
        }
    }

    private static class HelperWithStart
    {
        public static readonly int Length = File.ReadAllText("settings").Length;
    }
}
