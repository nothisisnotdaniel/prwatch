using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace PRWatch;

/// <summary>A Windows job object that ends every process in it, and every process those started, once its last handle
/// closes: also when the program that holds it is killed hard. It takes the place of the Mac's process group.</summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsJob : IDisposable
{
    /// <summary><c>JobObjectExtendedLimitInformation</c>.</summary>
    private const int ExtendedLimits = 9;

    /// <summary><c>JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE</c>. Without a breakaway flag beside it, no child can leave the
    /// job.</summary>
    private const uint KillOnClose = 0x2000;

    private readonly SafeFileHandle job;

    private WindowsJob(SafeFileHandle job)
    {
        this.job = job;
    }

    /// <summary>An empty job, or <c>null</c> when a call fails. Its handle isn't inherited by a child.</summary>
    public static WindowsJob? Create()
    {
        SafeFileHandle job = CreateJobObjectW(0, null);
        ExtendedLimitInformation limits = default;
        limits.LimitFlags = KillOnClose;
        if (!job.IsInvalid
            && SetInformationJobObject(job, ExtendedLimits, ref limits, Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            return new WindowsJob(job);
        }

        job.Dispose();
        return null;
    }

    /// <summary>Puts <paramref name="process"/> into the job; false when that fails.</summary>
    public bool Add(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            return AssignProcessToJobObject(job, process.SafeHandle.DangerousGetHandle());
        }
        catch (InvalidOperationException)
        {
            // It has ended already.
            return false;
        }
    }

    /// <summary>Puts this process into the job; false when that fails.</summary>
    public bool AddCurrentProcess()
    {
        return AssignProcessToJobObject(job, GetCurrentProcess());
    }

    /// <summary>Ends every process in the job now.</summary>
    public void End()
    {
        if (!job.IsClosed)
        {
            _ = TerminateJobObject(job, 1);
        }
    }

    public void Dispose()
    {
        job.Dispose();
    }

    /// <summary><c>JOBOBJECT_EXTENDED_LIMIT_INFORMATION</c>, with its two inner structures written out.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint security, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int kind, ref ExtendedLimitInformation limits,
        int length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, nint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);

    [DllImport("kernel32.dll")]
    private static extern nint GetCurrentProcess();
}
