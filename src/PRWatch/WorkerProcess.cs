using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace PRWatch;

/// <summary>The only place where the page server starts a process, and the only one it starts: the worker beside it,
/// with a fixed argument list, no shell, only <c>HOME</c>, <c>USER</c>, <c>TMPDIR</c> and <c>PATH</c> (=
/// <see cref="ChildEnvironment.FixedPath"/>) in its environment, and stdin as a pipe that is held open: its end tells
/// the worker that the page server is gone. It is also the only place that reads the config value <c>FactoryRoot</c>,
/// which the page server only hands on. On Windows the variables are
/// <see cref="ChildEnvironment.WindowsVariables"/> with the system folder as <c>PATH</c>, and the worker is in a job that
/// ends with the page server. The access token is never handed over; the worker reads its file.</summary>
internal sealed class WorkerProcess : IWorkerRun
{
    public const string ProgramName = "PRWatch.Worker";

    /// <summary>The config values handed on when the page server has them.</summary>
    private static readonly string[] PassedValues =
        ["TokenFile", "FactoryRoot", "PollTimeoutSeconds", "RunTimeoutSeconds", "TailnetHost", "TailnetPort"];

    private const int SigKill = 9;

    private readonly Process process;

    private readonly int pid;

    /// <summary>The <see cref="WindowsJob"/>; <c>null</c> on the Mac.</summary>
    private readonly IDisposable? job;

    private WorkerProcess(Process process, IDisposable? job)
    {
        this.job = job;
        this.process = process;
        pid = process.Id;
        Exited = process.WaitForExitAsync();
    }

    public Task Exited { get; }

    /// <summary>Starts the worker, or returns <c>null</c> when it can't be started.</summary>
    public static WorkerProcess? Start(ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return StartInJob(start);
            }

            return Process.Start(start) is { } process ? new WorkerProcess(process, null) : null;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    /// <summary>Starts the worker and puts it into a job of the page server, so it ends too when the page server is
    /// killed and its stdin isn't read any more. A worker that can't be put there is ended. It makes a job of its own
    /// before it starts anything, so none of its programs is missed in between.</summary>
    [SupportedOSPlatform("windows")]
    private static WorkerProcess? StartInJob(ProcessStartInfo start)
    {
        WindowsJob? job = WindowsJob.Create();
        if (job is null)
        {
            return null;
        }

        Process? process = null;
        try
        {
            process = Process.Start(start);
            if (process is not null && job.Add(process))
            {
                return new WorkerProcess(process, job);
            }
        }
        catch
        {
            job.Dispose();
            throw;
        }

        if (process is { HasExited: false })
        {
            process.Kill();
        }

        process?.Dispose();
        job.Dispose();
        return null;
    }

    /// <summary>How the worker is started: the program <c>PRWatch.Worker</c> in <paramref name="folder"/> (the page
    /// server's own), or <c>dotnet PRWatch.Worker.dll</c> when <paramref name="ownProgram"/>, the page server's, is
    /// <c>dotnet</c>.</summary>
    public static ProcessStartInfo StartInfo(string? ownProgram, string folder, IConfiguration configuration,
        DevOptions dev, Func<string, string?> readVariable, HostSystem? system = null)
    {
        system ??= HostSystem.Current;
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(dev);
        ArgumentNullException.ThrowIfNull(readVariable);
        string worker = Path.Combine(folder, ProgramName);
        bool isDotnet = Path.GetFileNameWithoutExtension(ownProgram) == "dotnet";
        ProcessStartInfo start = new()
        {
            FileName = isDotnet ? ownProgram : system.IsWindows ? worker + ".exe" : worker,
            UseShellExecute = false,
            RedirectStandardInput = true,
        };
        if (isDotnet)
        {
            start.ArgumentList.Add(worker + ".dll");
        }

        foreach (string name in PassedValues)
        {
            if (configuration[name] is { Length: > 0 } value)
            {
                start.ArgumentList.Add("--" + name + "=" + value);
            }
        }

        if (dev.Port is int port)
        {
            start.ArgumentList.Add(DevOptions.PortName + "=" + port.ToString(CultureInfo.InvariantCulture));
        }

        if (dev.ToolPath is { } toolPath)
        {
            start.ArgumentList.Add(DevOptions.ToolPathName + "=" + toolPath);
        }

        start.Environment.Clear();
        foreach (string name in system.IsWindows ? ChildEnvironment.WindowsVariables : ChildEnvironment.PassedVariables)
        {
            if (readVariable(name) is { Length: > 0 } value)
            {
                start.Environment[name] = value;
            }
        }

        start.Environment["PATH"] = system.IsWindows ? Environment.SystemDirectory : ChildEnvironment.FixedPath;
        return start;
    }

    public void Ask()
    {
        try
        {
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // The worker is gone.
        }
    }

    /// <summary>The worker leads its own group, so the group's id is its pid. A group that is already empty is no
    /// error. The worker itself is killed too, in case it died before it led a group.
    /// After an exit the worker may be reaped already, so an empty group's number is free; another group of this user
    /// could only be hit if the system handed out that very pid again in the moment before this call. Accepted:
    /// <see cref="Process"/> can't see an exit without reaping it. On Windows it ends the job.</summary>
    public void KillGroup()
    {
        if (OperatingSystem.IsWindows())
        {
            (job as WindowsJob)?.End();
            return;
        }

        _ = Kill(-pid, SigKill);
        if (!Exited.IsCompleted)
        {
            process.Kill();
        }
    }

    public void Dispose()
    {
        process.Dispose();
        job?.Dispose();
    }

    // DllImport, not LibraryImport: the generated code would need AllowUnsafeBlocks.
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
}
