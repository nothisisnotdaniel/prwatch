using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace PRWatch;

/// <summary>How a read through <see cref="PrivateFolder"/> ended.</summary>
internal enum PrivateEntry
{
    /// <summary>The folder passed its check and truly has no entry of that name.</summary>
    Missing,

    /// <summary>The folder or the entry failed its check, or a call failed.</summary>
    Refused,

    /// <summary>The bytes were read.</summary>
    Read,
}

/// <summary>How a read through <see cref="PrivateFolder.ReadKey"/> ended.</summary>
internal enum PrivateKeyRead
{
    /// <summary>Anything not named below: a link, another kind of file or folder, too many bytes, a call that failed,
    /// or a platform without the checks.</summary>
    Invalid,

    /// <summary>There is truly no folder, or no entry of that name in a folder that passed the check.</summary>
    Missing,

    /// <summary>The folder or the file belongs to another account, gives group or others any permission, or can't be
    /// opened for want of permission.</summary>
    NotPrivate,

    /// <summary>The bytes were read.</summary>
    Read,
}

/// <summary>The files of PRWatch's data folder that decide who may connect to whom: the worker's key and page address,
/// and the page server's list of paired workers. Every call opens the folder without following a link and checks on the
/// descriptor that it is a real folder of the current user with mode <c>0700</c>; files are opened, made, replaced and
/// removed relative to that descriptor. A file must be a regular one of the current user with mode <c>0600</c>, checked
/// on its descriptor. <see cref="ReadKey"/> alone reads a file that PRWatch didn't make, outside that folder, and says
/// why it refused one. macOS and Linux glibc x64/arm64; on Windows <see cref="WindowsFiles"/> asks for the owner and
/// the access list instead of the mode, and <see cref="ReadKey"/> refuses. Elsewhere everything is refused.</summary>
internal static class PrivateFolder
{
    private const int TypeMask = 0xF000;

    private const int TypeRegular = 0x8000;

    private const int TypeDirectory = 0x4000;

    /// <summary>Permission and special bits (<c>07777</c>).</summary>
    private const int ModeBits = 0xFFF;

    /// <summary><c>0700</c>.</summary>
    private const int FolderMode = 448;

    /// <summary><c>0600</c>.</summary>
    private const int FileMode = 384;

    private const int Enoent = 2;

    private const int Eintr = 4;

    private const int Eperm = 1;

    private const int Eacces = 13;

    /// <summary>What group and others may do (<c>077</c>).</summary>
    private const int OthersBits = 0x3F;

    private const int StatBufferBytes = 512;

    /// <summary>For a call that gets an absolute path, which needs no folder.</summary>
    private const int NoFolder = -1;

    private static readonly Layout Flags = CreateLayout();

    /// <summary>Makes a missing <paramref name="folder"/> with mode <c>0700</c>, then says whether it passes the
    /// check.</summary>
    public static bool MakeOrCheck(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (OperatingSystem.IsWindows())
        {
            return WindowsFiles.MakeOrCheckFolder(folder);
        }

        if (!Flags.Supported)
        {
            return false;
        }

        try
        {
            // Leaves an existing folder as it is.
            Directory.CreateDirectory(
                folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        return InFolder(folder, _ => true, refused: false);
    }

    /// <summary>False only when there is truly no entry at <c>&lt;folder&gt;/&lt;name&gt;</c>, whatever the folder's
    /// mode and also when the folder is a link. The entry itself is never followed, so a dangling link is
    /// one. Where these calls don't exist, as on Windows, the answer is always false.</summary>
    public static bool HasEntry(string folder, string name)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!Flags.Supported || !IsName(name))
        {
            return Flags.Supported;
        }

        byte[] buffer = new byte[StatBufferBytes];
        string path = Path.Combine(folder, name);
        int result = Flags.MacInode64Symbol
            ? FstatatInode64(NoFolder, path, buffer, Flags.SymlinkNoFollow)
            : Fstatat(NoFolder, path, buffer, Flags.SymlinkNoFollow);
        return result == 0 || Marshal.GetLastPInvokeError() != Enoent;
    }

    /// <summary>Reads the file <paramref name="name"/>, at most <paramref name="max"/> bytes.</summary>
    public static PrivateEntry Read(string folder, string name, int max, out byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (OperatingSystem.IsWindows())
        {
            return ReadOnWindows(folder, name, max, out bytes);
        }

        byte[] read = [];
        PrivateEntry entry = !IsName(name) || max < 0
            ? PrivateEntry.Refused
            : InFolder(folder, descriptor => ReadIn(descriptor, name, max, out read), PrivateEntry.Refused);
        bytes = entry == PrivateEntry.Read ? read : [];
        return entry;
    }

    [SupportedOSPlatform("windows")]
    private static PrivateEntry ReadOnWindows(string folder, string name, int max, out byte[] bytes)
    {
        bytes = [];
        using SafeFileHandle? opened = max < 0 ? null : WindowsFiles.OpenPrivateFolder(folder);
        if (opened is null)
        {
            return PrivateEntry.Refused;
        }

        PrivateEntry entry = WindowsFiles.ReadIn(opened, name, max, mustBePrivate: true, out byte[] read);
        if (read.Length > max)
        {
            CryptographicOperations.ZeroMemory(read);
            return PrivateEntry.Refused;
        }

        bytes = read;
        return entry;
    }

    /// <summary>Reads a key file that another program made, at most <paramref name="max"/> bytes. Neither
    /// <paramref name="folder"/> nor the file is followed when it is a link; kind, owner and mode of both are checked
    /// on their open descriptors (<see cref="JudgeKeyEntry"/>).</summary>
    public static PrivateKeyRead ReadKey(string folder, string name, int max, out byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(folder);
        bytes = [];
        if (!Flags.Supported || !IsName(name) || max < 0)
        {
            return PrivateKeyRead.Invalid;
        }

        int opened = Open(folder, Flags.Directory | Flags.NoFollow | Flags.CloseOnExec, 0);
        if (opened < 0)
        {
            return OpenFailure(Marshal.GetLastPInvokeError());
        }

        try
        {
            PrivateKeyRead judged = JudgeKeyDescriptor(opened, TypeDirectory);
            return judged == PrivateKeyRead.Read ? ReadKeyIn(opened, name, max, out bytes) : judged;
        }
        finally
        {
            _ = Close(opened);
        }
    }

    private static PrivateKeyRead ReadKeyIn(int folder, string name, int max, out byte[] bytes)
    {
        bytes = [];
        int file = OpenAt(folder, name, Flags.NoFollow | Flags.NonBlock | Flags.CloseOnExec, 0);
        if (file < 0)
        {
            return OpenFailure(Marshal.GetLastPInvokeError());
        }

        try
        {
            PrivateKeyRead judged = JudgeKeyDescriptor(file, TypeRegular);
            if (judged != PrivateKeyRead.Read)
            {
                return judged;
            }

            if (ReadCapped(file, max) is not { } read)
            {
                return PrivateKeyRead.Invalid;
            }

            bytes = read;
            return PrivateKeyRead.Read;
        }
        finally
        {
            _ = Close(file);
        }
    }

    /// <summary>A link gives another error than a missing entry, a dangling one too.</summary>
    private static PrivateKeyRead OpenFailure(int error)
    {
        return error switch
        {
            Enoent => PrivateKeyRead.Missing,
            Eacces or Eperm => PrivateKeyRead.NotPrivate,
            _ => PrivateKeyRead.Invalid,
        };
    }

    private static PrivateKeyRead JudgeKeyDescriptor(int descriptor, int type)
    {
        return TryStat(descriptor, out int mode, out uint owner)
            ? JudgeKeyEntry(mode, owner, GetEuid(), type == TypeDirectory)
            : PrivateKeyRead.Invalid;
    }

    /// <summary>Whether a key file (or its folder) with this <c>st_mode</c> and <paramref name="owner"/> may be used by
    /// the account <paramref name="self"/>: <see cref="PrivateKeyRead.Read"/>, or why not. The owner's own bits don't
    /// matter, so <c>0400</c> is fine.</summary>
    internal static PrivateKeyRead JudgeKeyEntry(int mode, uint owner, uint self, bool isFolder)
    {
        return (mode & TypeMask) != (isFolder ? TypeDirectory : TypeRegular) ? PrivateKeyRead.Invalid
            : owner != self || (mode & OthersBits) != 0 ? PrivateKeyRead.NotPrivate
            : PrivateKeyRead.Read;
    }

    /// <summary>Makes the new file <paramref name="name"/> with mode <c>0600</c>; false when anything is there
    /// already.</summary>
    public static bool Create(string folder, string name, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(bytes);
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle? opened = WindowsFiles.OpenPrivateFolder(folder);
            return opened is not null && WindowsFiles.CreateIn(opened, name, bytes);
        }

        return IsName(name) && InFolder(folder, descriptor => CreateIn(descriptor, name, bytes), refused: false);
    }

    /// <summary>Puts a new file with mode <c>0600</c> in the place of whatever <paramref name="name"/> is, a link
    /// included, without following it. On Windows a link or a file that isn't private stays, and the answer is
    /// false.</summary>
    public static bool Replace(string folder, string name, byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(bytes);
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle? opened = WindowsFiles.OpenPrivateFolder(folder);
            return opened is not null && WindowsFiles.ReplaceIn(opened, name, bytes);
        }

        if (!IsName(name))
        {
            return false;
        }

        string temp = "." + name + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + ".tmp";
        return InFolder(folder, descriptor =>
        {
            if (!CreateIn(descriptor, temp, bytes))
            {
                return false;
            }

            if (RenameAt(descriptor, temp, descriptor, name) == 0)
            {
                return true;
            }

            _ = UnlinkAt(descriptor, temp, 0);
            return false;
        }, refused: false);
    }

    /// <summary>Removes the entry <paramref name="name"/>, a link itself and not its target; true when none is there
    /// afterwards.</summary>
    public static bool Delete(string folder, string name)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (OperatingSystem.IsWindows())
        {
            using SafeFileHandle? opened = WindowsFiles.OpenPrivateFolder(folder);
            return opened is not null && WindowsFiles.DeleteIn(opened, name);
        }

        return IsName(name) && InFolder(folder,
            descriptor => UnlinkAt(descriptor, name, 0) == 0 || Marshal.GetLastPInvokeError() == Enoent,
            refused: false);
    }

    private static bool IsName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(['/', '\0']) < 0;
    }

    /// <summary>What <paramref name="use"/> gives for the descriptor of a folder that passed the check, else
    /// <paramref name="refused"/>.</summary>
    private static T InFolder<T>(string path, Func<int, T> use, T refused)
    {
        if (!Flags.Supported)
        {
            return refused;
        }

        int folder = Open(path, Flags.Directory | Flags.NoFollow | Flags.CloseOnExec, 0);
        if (folder < 0)
        {
            return refused;
        }

        try
        {
            return Passes(folder, TypeDirectory, FolderMode) ? use(folder) : refused;
        }
        finally
        {
            _ = Close(folder);
        }
    }

    private static PrivateEntry ReadIn(int folder, string name, int max, out byte[] bytes)
    {
        bytes = [];
        int file = OpenAt(folder, name, Flags.NoFollow | Flags.NonBlock | Flags.CloseOnExec, 0);
        if (file < 0)
        {
            return Marshal.GetLastPInvokeError() == Enoent ? PrivateEntry.Missing : PrivateEntry.Refused;
        }

        try
        {
            if (!Passes(file, TypeRegular, FileMode) || ReadCapped(file, max) is not { } read)
            {
                return PrivateEntry.Refused;
            }

            bytes = read;
            return PrivateEntry.Read;
        }
        finally
        {
            _ = Close(file);
        }
    }

    private static bool CreateIn(int folder, string name, byte[] bytes)
    {
        int flags = Flags.WriteOnly | Flags.Create | Flags.Exclusive | Flags.NoFollow | Flags.CloseOnExec;
        int file = Flags.VariadicOnStack
            ? OpenAtStackMode(folder, name, flags, 0, 0, 0, 0, 0, FileMode)
            : OpenAt(folder, name, flags, FileMode);
        if (file < 0)
        {
            return false;
        }

        // fchmod makes the mode 0600 whatever the umask; the file is new, so nothing else had it open.
        bool written = Fchmod(file, FileMode) == 0 && WriteAll(file, bytes) && Fsync(file) == 0;
        written &= Close(file) == 0;
        if (!written)
        {
            _ = UnlinkAt(folder, name, 0);
        }

        return written;
    }

    /// <summary>True when the open <paramref name="descriptor"/> has this type, the current user as owner and exactly
    /// this mode.</summary>
    private static bool Passes(int descriptor, int type, int mode)
    {
        return TryStat(descriptor, out int bits, out uint owner)
            && (bits & TypeMask) == type
            && owner == GetEuid()
            && (bits & ModeBits) == mode;
    }

    private static bool TryStat(int descriptor, out int mode, out uint owner)
    {
        byte[] buffer = new byte[StatBufferBytes];
        int result = Flags.MacInode64Symbol ? FstatInode64(descriptor, buffer) : Fstat(descriptor, buffer);
        mode = Flags.ModeWidth == 2
            ? BitConverter.ToUInt16(buffer, Flags.ModeOffset)
            : (int)BitConverter.ToUInt32(buffer, Flags.ModeOffset);
        owner = BitConverter.ToUInt32(buffer, Flags.UidOffset);
        return result == 0;
    }

    /// <summary>The file's bytes, or <c>null</c> when it holds more than <paramref name="max"/> or a read
    /// fails. The buffer is cleared either way, so the caller has the only copy to clear.</summary>
    private static byte[]? ReadCapped(int file, int max)
    {
        byte[] buffer = new byte[max + 1];
        try
        {
            int total = 0;
            while (total < buffer.Length)
            {
                nint count = ReadBytes(file, ref buffer[total], buffer.Length - total);
                if (count == 0)
                {
                    break;
                }

                if (count > 0)
                {
                    total += (int)count;
                }
                else if (Marshal.GetLastPInvokeError() != Eintr)
                {
                    return null;
                }
            }

            return total > max ? null : buffer[..total];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static bool WriteAll(int file, byte[] bytes)
    {
        byte[] rest = bytes;
        while (rest.Length > 0)
        {
            nint count = WriteBytes(file, rest, rest.Length);
            if (count >= 0)
            {
                rest = rest[(int)count..];
            }
            else if (Marshal.GetLastPInvokeError() != Eintr)
            {
                return false;
            }
        }

        return true;
    }

    private static Layout CreateLayout()
    {
        Architecture architecture = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsMacOS() && architecture is Architecture.X64 or Architecture.Arm64)
        {
            // <sys/fcntl.h>; struct stat with a 64-bit inode: st_mode uint16 at 4, st_uid uint32 at 16.
            return new Layout(true, WriteOnly: 0x1, Create: 0x200, Exclusive: 0x800, NoFollow: 0x100, NonBlock: 0x4,
                Directory: 0x100000, CloseOnExec: 0x1000000, SymlinkNoFollow: 0x20, ModeOffset: 4, ModeWidth: 2,
                UidOffset: 16, MacInode64Symbol: architecture == Architecture.X64,
                VariadicOnStack: architecture == Architecture.Arm64);
        }

        if (OperatingSystem.IsLinux() && !RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal))
        {
            if (architecture == Architecture.X64)
            {
                // struct stat (x86_64): st_mode uint32 at 24, st_uid uint32 at 28.
                return new Layout(true, WriteOnly: 0x1, Create: 0x40, Exclusive: 0x80, NoFollow: 0x20000,
                    NonBlock: 0x800, Directory: 0x10000, CloseOnExec: 0x80000, SymlinkNoFollow: 0x100, ModeOffset: 24,
                    ModeWidth: 4, UidOffset: 28, MacInode64Symbol: false, VariadicOnStack: false);
            }

            if (architecture == Architecture.Arm64)
            {
                // struct stat (asm-generic): st_mode uint32 at 16, st_uid uint32 at 24.
                return new Layout(true, WriteOnly: 0x1, Create: 0x40, Exclusive: 0x80, NoFollow: 0x8000,
                    NonBlock: 0x800, Directory: 0x4000, CloseOnExec: 0x80000, SymlinkNoFollow: 0x100, ModeOffset: 16,
                    ModeWidth: 4, UidOffset: 24, MacInode64Symbol: false, VariadicOnStack: false);
            }
        }

        return new Layout(false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, false, false);
    }

    /// <summary>The platform's flag values (<c>O_RDONLY</c> is 0 everywhere) and <c>struct stat</c> layout.</summary>
    private sealed record Layout(bool Supported, int WriteOnly, int Create, int Exclusive, int NoFollow, int NonBlock,
        int Directory, int CloseOnExec, int SymlinkNoFollow, int ModeOffset, int ModeWidth, int UidOffset,
        bool MacInode64Symbol, bool VariadicOnStack);

    // DllImport, not LibraryImport: the generated code would need AllowUnsafeBlocks. openat with O_CREAT needs its
    // variadic mode on the stack on Apple arm64: there OpenAtStackMode fills the registers first.
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags,
        int mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAtStackMode(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags,
        nint unused3, nint unused4, nint unused5, nint unused6, nint unused7, nint mode);

    [DllImport("libc", EntryPoint = "fstatat", SetLastError = true)]
    private static extern int Fstatat(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[] buffer, int flags);

    [DllImport("libc", EntryPoint = "fstatat$INODE64", SetLastError = true)]
    private static extern int FstatatInode64(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [Out] byte[] buffer, int flags);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int Fstat(int descriptor, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FstatInode64(int descriptor, [Out] byte[] buffer);

    [DllImport("libc", EntryPoint = "fchmod", SetLastError = true)]
    private static extern int Fchmod(int file, int mode);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint ReadBytes(int file, ref byte buffer, nint count);

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint WriteBytes(int file, byte[] bytes, nint count);

    [DllImport("libc", EntryPoint = "fsync", SetLastError = true)]
    private static extern int Fsync(int file);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int file);

    [DllImport("libc", EntryPoint = "renameat", SetLastError = true)]
    private static extern int RenameAt(int fromFolder, [MarshalAs(UnmanagedType.LPUTF8Str)] string fromName,
        int toFolder, [MarshalAs(UnmanagedType.LPUTF8Str)] string toName);

    [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
    private static extern int UnlinkAt(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();
}
