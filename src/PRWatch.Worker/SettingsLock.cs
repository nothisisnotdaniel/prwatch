using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PRWatch;

/// <summary>The exclusive lock on <c>.prwatch-settings.lock</c> in the data folder, which every save of
/// <c>prwatch-settings.json</c> holds: the worker's and the command <c>paths</c>'s. <see cref="DeviceFiles"/> takes the
/// same kind of lock on a file of its own. The file is never deleted, and the system frees the lock when a process
/// dies.</summary>
internal sealed class SettingsLock : IDisposable
{
    public const string FileName = ".prwatch-settings.lock";

    /// <summary>How long a save waits for the lock.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan Retry = TimeSpan.FromMilliseconds(25);

    // <sys/file.h>, the same on macOS and Linux.
    private const int Exclusive = 2;

    private const int NonBlocking = 4;

    private const int Unlock = 8;

    private readonly SafeFileHandle file;

    private SettingsLock(SafeFileHandle file)
    {
        this.file = file;
    }

    /// <summary>The lock, or <c>null</c> when its file can't be opened (<see cref="FolderHandleWriter.OpenLockFile"/>) or
    /// someone else held it for all of <see cref="Wait"/>.</summary>
    public static SettingsLock? Take(string folder, TimeProvider time, string fileName = FileName)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(fileName);
        SafeFileHandle? file = FolderHandleWriter.OpenLockFile(folder, fileName);
        if (file is null)
        {
            return null;
        }

        if (TryLock(file))
        {
            return new SettingsLock(file);
        }

        // Not disposed: the timer may still set it while this returns.
        ManualResetEventSlim late = new();
        using ITimer timer = time.CreateTimer(_ => late.Set(), null, Wait, Timeout.InfiniteTimeSpan);
        while (!late.Wait(Retry))
        {
            if (TryLock(file))
            {
                return new SettingsLock(file);
            }
        }

        file.Dispose();
        return null;
    }

    public void Dispose()
    {
        // Named, not left to the close: a child that is just being started may still have a copy of the descriptor.
        // Windows gives it back with the handle, which no child has.
        if (!OperatingSystem.IsWindows() && !file.IsClosed)
        {
            _ = Flock(file, Unlock);
        }

        file.Dispose();
    }

    private static bool TryLock(SafeFileHandle file)
    {
        return OperatingSystem.IsWindows()
            ? WindowsFiles.TryLock(file)
            : Flock(file, Exclusive | NonBlocking) == 0;
    }

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle file, int operation);
}
