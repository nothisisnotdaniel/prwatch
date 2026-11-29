using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace PRWatch;

/// <summary>Checks, before a <c>claude</c> start, that the PR can be fetched (<see cref="RepositoryCheck"/> in
/// production).</summary>
internal interface IRepositoryCheck
{
    /// <summary><c>null</c> when the PR's head can be reached, else one of <see cref="PrWaiting.All"/>. Cancelling
    /// ends the check and throws <see cref="OperationCanceledException"/>.</summary>
    public Task<string?> CheckAsync(string root, string project, int number, CancellationToken cancellationToken);
}

/// <summary>Runs <c>git ls-remote --exit-code origin refs/pull/&lt;n&gt;/head</c>: the first <c>git</c> on
/// <see cref="PollRunner.FixedPath"/>, a fixed <see cref="ProcessStartInfo.ArgumentList"/>, no shell, cwd the
/// project's repo (the root for <c>factory</c>), stdin closed and only the environment of
/// <see cref="GitAccess.SetEnvironment"/>. A check over <see cref="Timeout"/> is killed with its process tree. Its
/// output is read up to <see cref="MaxOutputBytes"/> per stream (more kills it) and thrown away, never stored, shown
/// or logged.</summary>
internal sealed class RepositoryCheck : IRepositoryCheck
{
    public const int MaxOutputBytes = 64 * 1024;

    public const string FactoryProject = "factory";

    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

    private readonly TimeProvider time;

    private readonly string searchPath;

    public RepositoryCheck(TimeProvider time, string searchPath = PollRunner.FixedPath)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(searchPath);
        this.time = time;
        this.searchPath = searchPath;
    }

    /// <summary>Test-only: reads the <see cref="PollRunner.PassedVariables"/> from PRWatch's own environment. Always
    /// <see cref="Environment.GetEnvironmentVariable(string)"/> in production; never set from config or a request.
    /// Only the tests set it (through <c>InternalsVisibleTo</c>), so they never write the process environment.</summary>
    internal Func<string, string?> ReadVariable { get; init; } = Environment.GetEnvironmentVariable;

    public async Task<string?> CheckAsync(string root, string project, int number, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(project);
        cancellationToken.ThrowIfCancellationRequested();
        string? git = ProgramPath.Find("git", searchPath);
        IReadOnlyDictionary<string, string>? variables = GitAccess.Variables(searchPath);
        if (git is null
            || variables is null
            || !PrRules.IsNumber(number)
            || !PrRules.IsProjectName(project)
            || !FactoryInfo.Read(root).Projects.Contains(project, StringComparer.Ordinal))
        {
            return PrWaiting.Unreachable;
        }

        ProcessStartInfo start = new(git)
        {
            WorkingDirectory = project == FactoryProject ? root : Path.Combine(root, project),
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("ls-remote");
        start.ArgumentList.Add("--exit-code");
        start.ArgumentList.Add("origin");
        start.ArgumentList.Add("refs/pull/" + number.ToString(CultureInfo.InvariantCulture) + "/head");
        GitAccess.SetEnvironment(start, ReadVariable, variables);

        // The timeout is armed before the start, so it is running by the time the check can do anything.
        using CancellationTokenSource timeout = new(Timeout, time);
        using CancellationTokenSource reads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using Process process = new() { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return PrWaiting.Unreachable;
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return PrWaiting.Unreachable;
        }

        int killedByTimeout = 0;
        using CancellationTokenRegistration timeoutKiller = timeout.Token.Register(() =>
        {
            if (!HasExited(process))
            {
                Volatile.Write(ref killedByTimeout, 1);
            }

            Kill(process);
        });
        using CancellationTokenRegistration callerKiller = cancellationToken.Register(() => Kill(process));
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // Already gone.
        }

        Task<bool> output = Discard(process.StandardOutput.BaseStream, process, reads.Token);
        Task<bool> error = Discard(process.StandardError.BaseStream, process, reads.Token);
        bool readToEnd = await output & await error;
        await process.WaitForExitAsync(CancellationToken.None);

        // As in PollRunner: the PID may already belong to another process, so no kill may run from here on.
        timeoutKiller.Dispose();
        callerKiller.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref killedByTimeout) == 1 || (!readToEnd && timeout.IsCancellationRequested))
        {
            return PrWaiting.Timeout;
        }

        return readToEnd && process.ExitCode == 0 ? null : PrWaiting.Unreachable;
    }

    /// <summary>Reads the stream to its end and throws it away; kills the process and returns false past
    /// <see cref="MaxOutputBytes"/>, and returns false when the read is cancelled or the pipe fails.</summary>
    private static async Task<bool> Discard(Stream stream, Process process, CancellationToken cancellationToken)
    {
        byte[] chunk = new byte[8192];
        int total = 0;
        try
        {
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
            {
                total += read;
                if (total > MaxOutputBytes)
                {
                    Kill(process);
                    return false;
                }
            }

            return true;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            return false;
        }
    }

    /// <summary>True once the process has exited; <c>false</c> when that cannot be told.</summary>
    private static bool HasExited(Process process)
    {
        try
        {
            return process.HasExited;
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    /// <summary>Kills the process with its tree, unless it has already exited.</summary>
    private static void Kill(Process process)
    {
        if (HasExited(process))
        {
            return;
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception
            or NotSupportedException or AggregateException)
        {
            // Already gone (or not all of the tree could be reached).
        }
    }
}
