using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace PRWatch;

/// <summary>The outcome of one poll: the parsed output (an object with <c>prs</c> and <c>skipped</c> arrays), or
/// one of the fixed <see cref="StatusError"/> poll codes.</summary>
internal sealed class PollOutcome : IDisposable
{
    private PollOutcome(JsonDocument? output, string? error)
    {
        Output = output;
        Error = error;
    }

    public JsonDocument? Output { get; }

    public string? Error { get; }

    public static PollOutcome Ok(JsonDocument output)
    {
        return new PollOutcome(output, null);
    }

    public static PollOutcome Failed(string error)
    {
        return new PollOutcome(null, error);
    }

    public void Dispose()
    {
        Output?.Dispose();
    }
}

/// <summary>Runs <c>python3 &lt;root&gt;/factory/tools/job.py pr poll</c>: the first <c>python3</c> on
/// <see cref="FixedPath"/>, a fixed <see cref="ProcessStartInfo.ArgumentList"/>, no shell, cwd the factory root,
/// stdin closed and only <c>HOME</c>, <c>USER</c>, <c>TMPDIR</c> and <c>PATH</c> (= <see cref="FixedPath"/>) in the
/// environment. A run over the timeout is killed with its process tree. Stdout is capped at
/// <see cref="MaxOutputBytes"/>; stderr is read up to <see cref="MaxErrorBytes"/> and thrown away, never stored or
/// logged. On Windows (<see cref="Windows"/>) the programs come from <see cref="WindowsPrograms"/>, the cwd is the
/// system folder and the environment is <see cref="ChildEnvironment.WindowsVariables"/> with a fixed <c>PATH</c>,
/// <c>PATHEXT</c> and <c>PYTHONUTF8</c>; the worker's job object ends what a killed worker leaves.</summary>
internal sealed class PollRunner
{
    /// <summary>ControlRoom's <c>FIXED_PATH</c>.</summary>
    public const string FixedPath = ChildEnvironment.FixedPath;

    public const int MaxOutputBytes = 4 * 1024 * 1024;

    public const int MaxErrorBytes = 64 * 1024;

    public const int DefaultTimeoutSeconds = 120;

    /// <summary>The variables passed on from PRWatch's own environment (<c>PATH</c> is always
    /// <see cref="FixedPath"/>).</summary>
    public static readonly string[] PassedVariables = ChildEnvironment.PassedVariables;

    private readonly string searchPath;

    private readonly TimeProvider time;

    public PollRunner(TimeSpan timeout, string searchPath = FixedPath, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(searchPath);
        Timeout = timeout;
        this.searchPath = searchPath;
        this.time = time ?? TimeProvider.System;
    }

    public TimeSpan Timeout { get; }

    /// <summary>Test-only: awaited with the timeout token after the process has exited and both pipes are settled,
    /// before the outcome is decided. Always <c>null</c> in production; never set from config or a request. Only the
    /// tests set it (through <c>InternalsVisibleTo</c>).</summary>
    internal Func<CancellationToken, Task>? AfterExit { get; init; }

    /// <summary>Test-only: invoked each time the runner is about to call <see cref="Process.Kill(bool)"/> (after the
    /// check that the process has not exited). Always <c>null</c> in production; never set from config or a request.
    /// Only the tests set it (through <c>InternalsVisibleTo</c>).</summary>
    internal Action? BeforeKill { get; init; }

    /// <summary>Test-only: reads the <see cref="PassedVariables"/> from PRWatch's own environment. Always
    /// <see cref="Environment.GetEnvironmentVariable(string)"/> in production; never set from config or a request.
    /// Only the tests set it (through <c>InternalsVisibleTo</c>), so they never write the process environment.</summary>
    internal Func<string, string?> ReadVariable { get; init; } = Environment.GetEnvironmentVariable;

    /// <summary>Finds the poll's programs on Windows; <c>null</c> on the Mac.</summary>
    internal WindowsPrograms? Windows { get; init; }

    /// <summary>A runner with the timeout from the config value <c>PollTimeoutSeconds</c> (default 120).</summary>
    public static PollRunner FromConfiguration(IConfiguration configuration, WindowsPrograms? windows = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        int seconds = configuration.GetValue("PollTimeoutSeconds", DefaultTimeoutSeconds);
        return new PollRunner(TimeSpan.FromSeconds(seconds > 0 ? seconds : DefaultTimeoutSeconds)) { Windows = windows };
    }

    /// <summary>The first executable <c>python3</c> in the absolute folders of <paramref name="path"/>, or
    /// <c>null</c>.</summary>
    public static string? FindPython(string path = FixedPath)
    {
        ArgumentNullException.ThrowIfNull(path);
        return ProgramPath.Find("python3", path);
    }

    /// <summary>Runs the poll in <paramref name="root"/>. Cancelling kills the poll with its process tree and
    /// throws <see cref="OperationCanceledException"/>.</summary>
    public async Task<PollOutcome> RunAsync(string root, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(root);
        PollPrograms? windows = Windows?.Look();
        if (windows?.Missing is { } missing)
        {
            return PollOutcome.Failed(missing);
        }

        string? python = windows is null ? FindPython(searchPath) : windows.Python;
        if (python is null)
        {
            return PollOutcome.Failed(StatusError.PythonMissing);
        }

        ProcessStartInfo start = new(python)
        {
            WorkingDirectory = windows?.SystemFolder ?? root,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add(Path.Combine(root, "factory", "tools", "job.py"));
        start.ArgumentList.Add("pr");
        start.ArgumentList.Add("poll");
        start.Environment.Clear();
        foreach (string name in windows is null ? PassedVariables : ChildEnvironment.WindowsVariables)
        {
            string? value = ReadVariable(name);
            if (!string.IsNullOrEmpty(value))
            {
                start.Environment[name] = value;
            }
        }

        start.Environment["PATH"] = windows?.SearchPath ?? FixedPath;
        if (windows is not null)
        {
            // Plain "git" is only ever git.exe, never a script, and the output is UTF-8 whatever the code page.
            start.Environment["PATHEXT"] = ".EXE";
            start.Environment["PYTHONUTF8"] = "1";
        }

        // The timeout is armed before the start, so it is running by the time the poll can do anything.
        using CancellationTokenSource timeout = new(Timeout, time);
        using CancellationTokenSource reads = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using Process process = new() { StartInfo = start };
        try
        {
            if (!process.Start())
            {
                return PollOutcome.Failed(StatusError.PollFailed);
            }
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            return PollOutcome.Failed(StatusError.PollFailed);
        }

        process.StandardInput.Close();

        // Only a process the timeout found still running counts as killed by it. A process that exits between the
        // check and the kill still counts, which is the fail-safe side.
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
        Task<byte[]?> output = ReadCapped(process.StandardOutput.BaseStream, MaxOutputBytes, reads.Token);
        Task error = Drain(process.StandardError.BaseStream, MaxErrorBytes, reads.Token);
        byte[]? bytes = await Settle(output);
        bool readToEnd = output.IsCompletedSuccessfully;
        if (bytes is null)
        {
            Kill(process);
        }

        await Settle(error);
        await process.WaitForExitAsync(CancellationToken.None);

        // The process has exited and been reaped, so its PID may already belong to another process: no kill may run
        // from here on. Dispose waits for a callback that is already running, so once it returns none can run.
        timeoutKiller.Dispose();
        callerKiller.Dispose();
        if (AfterExit is { } afterExit)
        {
            await afterExit(timeout.Token);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (Volatile.Read(ref killedByTimeout) == 1 || (!readToEnd && timeout.IsCancellationRequested))
        {
            return PollOutcome.Failed(StatusError.PollTimeout);
        }

        if (bytes is null)
        {
            return PollOutcome.Failed(StatusError.PollOutputInvalid);
        }

        if (process.ExitCode != 0)
        {
            return PollOutcome.Failed(StatusError.PollFailed);
        }

        return Parse(bytes);
    }

    /// <summary>The task's result, or the default when it was cancelled or its pipe failed.</summary>
    private static async Task<T?> Settle<T>(Task<T?> task)
    {
        try
        {
            return await task;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            return default;
        }
    }

    private static async Task Settle(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException)
        {
            // Stderr is thrown away anyway.
        }
    }

    /// <summary>The output when it is a JSON object with <c>prs</c> and <c>skipped</c> arrays, else
    /// <c>poll_output_invalid</c>.</summary>
    public static PollOutcome Parse(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return PollOutcome.Failed(StatusError.PollOutputInvalid);
        }

        JsonElement top = document.RootElement;
        if (top.ValueKind != JsonValueKind.Object
            || !top.TryGetProperty("prs", out JsonElement prs) || prs.ValueKind != JsonValueKind.Array
            || !top.TryGetProperty("skipped", out JsonElement skipped) || skipped.ValueKind != JsonValueKind.Array)
        {
            document.Dispose();
            return PollOutcome.Failed(StatusError.PollOutputInvalid);
        }

        return PollOutcome.Ok(document);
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

    /// <summary>Kills the process with its tree, unless it has already exited. A process whose state cannot be told
    /// is still killed, which is the fail-safe side. A small window stays open: the process can exit and be reaped
    /// between the check and <see cref="Process.Kill(bool)"/>; closing it would need pidfd or process-group
    /// signalling.</summary>
    private void Kill(Process process)
    {
        if (HasExited(process))
        {
            return;
        }

        BeforeKill?.Invoke();
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            // Already gone.
        }
    }

    /// <summary>The whole stream, or <c>null</c> as soon as it passes <paramref name="max"/> bytes.</summary>
    private static async Task<byte[]?> ReadCapped(Stream stream, int max, CancellationToken cancellationToken)
    {
        using MemoryStream buffer = new();
        byte[] chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > max)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    /// <summary>Reads the stream to its end so the child never blocks on a full pipe, keeping at most
    /// <paramref name="max"/> bytes, which are then thrown away.</summary>
    private static async Task Drain(Stream stream, int max, CancellationToken cancellationToken)
    {
        byte[] kept = new byte[max];
        int length = 0;
        byte[] chunk = new byte[8192];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            int take = Math.Min(read, max - length);
            Array.Copy(chunk, 0, kept, length, take);
            length += take;
        }

        Array.Clear(kept, 0, length);
    }
}
