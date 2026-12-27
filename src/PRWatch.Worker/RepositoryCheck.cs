using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace PRWatch;

/// <summary>Checks, before a <c>claude</c> start, that the PR can be fetched and <c>gh</c>'s login works
/// (<see cref="RepositoryCheck"/> in production).</summary>
internal interface IRepositoryCheck
{
    /// <summary><c>null</c> when the PR's head can be reached and the login works, else one of <see cref="PrWaiting.All"/>. Cancelling
    /// ends the check and throws <see cref="OperationCanceledException"/>.</summary>
    public Task<string?> CheckAsync(string root, string project, int number, CancellationToken cancellationToken);
}

/// <summary>Runs, one after the other and within one <see cref="Timeout"/>:
/// <c>git ls-remote --exit-code origin refs/pull/&lt;n&gt;/head</c> in the project's repo (the root for
/// <c>factory</c>), then <c>gh api --hostname github.com --method GET --silent user</c> in the root: an authenticated
/// request with the credential <c>gh</c> reads from where it keeps it, because <c>ls-remote</c> passes without a login
/// for a public repo. PRWatch never sees the token: it is in no argument, and <c>--silent</c> prints no body.
/// Both are the first on <see cref="PollRunner.FixedPath"/>, with a fixed <see cref="ProcessStartInfo.ArgumentList"/>,
/// no shell, stdin closed and only the environment of <see cref="GitAccess.SetEnvironment"/>. At the timeout the
/// running one is killed with its process tree. The output is read up to <see cref="MaxOutputBytes"/> per stream (more
/// kills it) and thrown away, never stored, shown or logged. Only the exit code picks the waiting code: a non-zero
/// <c>gh</c> exit is <see cref="PrWaiting.LoginCheckFailed"/>, every other failure <see cref="PrWaiting.Unreachable"/>
/// or <see cref="PrWaiting.Timeout"/>.</summary>
internal sealed class RepositoryCheck : IRepositoryCheck
{
    public const int MaxOutputBytes = 64 * 1024;

    private const int MaxHeadBytes = 4096;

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
        string? gh = ProgramPath.Find("gh", searchPath);
        IReadOnlyDictionary<string, string>? variables = GitAccess.Variables(searchPath);
        if (git is null || gh is null || variables is null || !PrRules.IsNumber(number)
            || RepositoryFolder(root, project) is not { } repository)
        {
            return PrWaiting.Unreachable;
        }

        // The timeout is armed before the start, so it is running by the time the check can do anything.
        using CancellationTokenSource timeout = new(Timeout, time);
        string? waiting = await RunAsync(
            git,
            ["ls-remote", "--exit-code", "origin", "refs/pull/" + number.ToString(CultureInfo.InvariantCulture) + "/head"],
            repository, variables, PrWaiting.Unreachable, timeout.Token, cancellationToken);
        return waiting ?? await RunAsync(
            gh,
            ["api", "--hostname", "github.com", "--method", "GET", "--silent", "user"],
            root, variables, PrWaiting.LoginCheckFailed, timeout.Token, cancellationToken);
    }

    /// <summary>The folder of <paramref name="project"/>'s own repo (the root for <c>factory</c>), or <c>null</c> for a
    /// project the root doesn't list or a folder that is no repo itself: git and <c>gh</c> would then ask another repo's
    /// <c>origin</c>.</summary>
    internal static string? RepositoryFolder(string root, string project)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(project);
        if (!PrRules.IsProjectName(project)
            || !FactoryInfoReader.Read(root).Projects.Contains(project, StringComparer.Ordinal))
        {
            return null;
        }

        if (project == FactoryProject)
        {
            return root;
        }

        string repository = Path.Combine(root, project);
        return IsRepository(repository) ? repository : null;
    }

    /// <summary>True when git would take <paramref name="folder"/> itself as the repo: a <c>.git</c> file (git stops
    /// there, valid or not), or a <c>.git</c> folder that passes git's own test. Otherwise git would search on upwards
    /// and ask the factory root's <c>origin</c>.</summary>
    private static bool IsRepository(string folder)
    {
        string git = Path.Combine(folder, ".git");
        if (File.Exists(git))
        {
            return true;
        }

        if (!Directory.Exists(Path.Combine(git, "objects"))
            || !Directory.Exists(Path.Combine(git, "refs"))
            || Path.Exists(Path.Combine(git, "commondir")))
        {
            return false;
        }

        byte[]? head = SafeFileReader.ReadBytesAt(git, "HEAD", MaxHeadBytes);
        if (head is null)
        {
            return false;
        }

        string text = Encoding.UTF8.GetString(head).TrimEnd();
        return text.StartsWith("ref: refs/", StringComparison.Ordinal)
            || (text.Length is 40 or 64 && text.All(char.IsAsciiHexDigit));
    }

    /// <summary>Runs one program; <c>null</c> when it exits 0, else one of <see cref="PrWaiting.All"/>:
    /// <paramref name="nonZeroExit"/> only when it started, its output was read to the end within the limit, the
    /// timeout did not kill it and it exited non-zero; <see cref="PrWaiting.Timeout"/> at the timeout; else
    /// <see cref="PrWaiting.Unreachable"/>.</summary>
    private async Task<string?> RunAsync(string program, string[] arguments, string folder,
        IReadOnlyDictionary<string, string> variables, string nonZeroExit, CancellationToken timeout,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (timeout.IsCancellationRequested)
        {
            return PrWaiting.Timeout;
        }

        ProcessStartInfo start = new(program)
        {
            WorkingDirectory = folder,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        GitAccess.SetEnvironment(start, ReadVariable, variables);
        using CancellationTokenSource reads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout);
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
        using CancellationTokenRegistration timeoutKiller = timeout.Register(() =>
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

        if (!readToEnd)
        {
            return PrWaiting.Unreachable;
        }

        return process.ExitCode == 0 ? null : nonZeroExit;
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
