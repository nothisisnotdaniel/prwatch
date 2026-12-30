using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace PRWatch;

/// <summary>The Windows side of <see cref="PrivateFolder"/> and of the worker's no-follow reads. Folders and files are
/// opened relative to the handle of the folder above them, a symbolic link or junction is opened as itself, and every
/// check asks the opened handle, so swapping a name afterwards changes nothing. "Private" means: owned by the current
/// user, with an access list that allows nobody else (as RoomKit makes and checks the token file). Nothing here throws
/// for a file it refuses; a check that can't be made counts as refused.</summary>
[SupportedOSPlatform("windows")]
internal static class WindowsFiles
{
    // Access rights.
    private const uint ReadData = 0x1; // for a folder: list it

    private const uint Traverse = 0x20;

    private const uint ReadAttributes = 0x80;

    private const uint DeleteRight = 0x10000;

    private const uint ReadControl = 0x20000;

    private const uint Synchronize = 0x100000;

    private const uint GenericWrite = 0x40000000;

    /// <summary>What passing through a folder needs; many folders above a program can't be listed.</summary>
    private const uint PassAccess = Traverse | ReadAttributes | Synchronize;

    private const uint FolderAccess = ReadData | Traverse | ReadAttributes | ReadControl | Synchronize;

    private const uint ReadAccess = ReadData | ReadAttributes | ReadControl | Synchronize;

    // CreateFileW.
    private const uint OpenExisting = 3;

    private const uint FlagOpenReparsePoint = 0x00200000;

    private const uint FlagBackupSemantics = 0x02000000;

    // NtCreateFile dispositions and options.
    private const uint NtOpen = 1;

    private const uint NtCreateNew = 2;

    private const uint NtOpenOrCreate = 3;

    private const uint OptionFolder = 0x1 | 0x20 | 0x200000; // DIRECTORY_FILE, SYNCHRONOUS_IO, OPEN_REPARSE_POINT

    private const uint OptionFile = 0x40 | 0x20 | 0x200000; // NON_DIRECTORY_FILE, SYNCHRONOUS_IO, OPEN_REPARSE_POINT

    private const uint CaseInsensitive = 0x40;

    private const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;

    private const int StatusNoSuchFile = unchecked((int)0xC000000F);

    private const int StatusNameNotFound = unchecked((int)0xC0000034);

    private const int StatusPathNotFound = unchecked((int)0xC000003A);

    private const int DispositionInformation = 4;

    private const int RenameInformationEx = 65;

    /// <summary>Replace the target, also while a reader still has the old file open.</summary>
    private const int RenameReplacePosix = 0x1 | 0x2;

    /// <summary>What <see cref="PlaceOfFile"/> and <see cref="PlaceOfFolder"/> begin with.</summary>
    public const string PlacePrefix = @"\\?\";

    /// <summary>The path Windows itself gives for the open regular file <paramref name="path"/> (<c>X:\…</c>), such as
    /// <c>\\?\C:\Git\cmd\git.exe</c>. <c>null</c> for anything but a file, for one with a link among its folders, each
    /// opened from the one above it, and for one that is not on a drive of this machine.</summary>
    public static string? PlaceOfFile(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        string[] parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2)
        {
            return null;
        }

        SafeFileHandle? folder = OpenFolder(parts[0] + "\\", PassAccess, follow: false);
        try
        {
            foreach (string name in parts[1..^1])
            {
                if (folder is null)
                {
                    return null;
                }

                SafeFileHandle? next = Open(folder, name, PassAccess, ShareAll, NtOpen, OptionFolder, null, out _);
                next = next is null ? null : KeepIf(next, isFolder: true);
                folder.Dispose();
                folder = next;
            }

            if (folder is null)
            {
                return null;
            }

            using SafeFileHandle? file = OpenRegular(folder, parts[^1], ReadAttributes | Synchronize,
                mustBePrivate: false, out _);
            string? place = file is null ? null : PlaceOf(file);
            // \\?\UNC\… is a file on another machine, also behind a drive letter.
            return place is { Length: > 6 } && place[5] == ':' ? place : null;
        }
        finally
        {
            folder?.Dispose();
        }
    }

    /// <summary>The path Windows itself gives for the folder that <paramref name="path"/> leads to, through links too;
    /// <c>null</c> when it can't be opened.</summary>
    public static string? PlaceOfFolder(string path)
    {
        using SafeFileHandle? folder = OpenFolder(path, PassAccess, follow: true);
        return folder is null ? null : PlaceOf(folder);
    }

    /// <summary>Makes a missing <paramref name="path"/> as a private folder, then says whether it is one.</summary>
    public static bool MakeOrCheckFolder(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        try
        {
            DirectoryInfo folder = new(path);
            if (!folder.Exists && folder.LinkTarget is null)
            {
                SecurityIdentifier user = CurrentUser();
                DirectorySecurity security = new();
                security.SetOwner(user);
                security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
                security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                    AccessControlType.Allow));
                folder.Create(security);
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return false;
        }

        using SafeFileHandle? opened = OpenPrivateFolder(path);
        return opened is not null;
    }

    /// <summary>The handle of the private folder <paramref name="path"/>, or <c>null</c> for a link, another kind of
    /// entry, or one that isn't private.</summary>
    public static SafeFileHandle? OpenPrivateFolder(string path)
    {
        SafeFileHandle? folder = OpenFolder(path, follow: false);
        if (folder is not null && !IsPrivate(folder))
        {
            folder.Dispose();
            return null;
        }

        return folder;
    }

    /// <summary>The handle of the folder <paramref name="path"/>; its last part may be a link only with
    /// <paramref name="follow"/>.</summary>
    public static SafeFileHandle? OpenFolder(string path, bool follow)
    {
        return OpenFolder(path, FolderAccess, follow);
    }

    private static SafeFileHandle? OpenFolder(string path, uint access, bool follow)
    {
        ArgumentNullException.ThrowIfNull(path);
        SafeFileHandle folder = CreateFileW(path, access, ShareAll, 0, OpenExisting,
            FlagBackupSemantics | (follow ? 0 : FlagOpenReparsePoint), 0);
        return KeepIf(folder, isFolder: true);
    }

    /// <summary>The handle of the folder <paramref name="name"/> in <paramref name="parent"/>, or <c>null</c> for a
    /// link or anything but a folder.</summary>
    public static SafeFileHandle? OpenFolderIn(SafeFileHandle parent, string name)
    {
        SafeFileHandle? folder = Open(parent, name, FolderAccess, ShareAll, NtOpen, OptionFolder, null, out _);
        return folder is null ? null : KeepIf(folder, isFolder: true);
    }

    /// <summary>Reads at most <paramref name="max"/> + 1 bytes of the regular file <paramref name="name"/>, so a caller
    /// can tell a longer one.</summary>
    /// <param name="mustBePrivate">Refuse a file that isn't private.</param>
    public static PrivateEntry ReadIn(SafeFileHandle folder, string name, int max, bool mustBePrivate, out byte[] bytes)
    {
        bytes = [];
        using SafeFileHandle? file = OpenRegular(folder, name, ReadAccess, mustBePrivate, out bool missing);
        if (file is null)
        {
            return missing ? PrivateEntry.Missing : PrivateEntry.Refused;
        }

        byte[] buffer = new byte[max + 1];
        try
        {
            int total = 0;
            int count;
            do
            {
                count = RandomAccess.Read(file, buffer.AsSpan(total), total);
                total += count;
            }
            while (count > 0 && total < buffer.Length);
            bytes = buffer[..total];
            return PrivateEntry.Read;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return PrivateEntry.Refused;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>Makes the new private file <paramref name="name"/>; false when anything is there already.</summary>
    public static bool CreateIn(SafeFileHandle folder, string name, byte[] bytes)
    {
        return WriteNew(folder, name, bytes, newName: null);
    }

    /// <summary>Puts a new private file in the place of <paramref name="name"/>. What is there now must be nothing or a
    /// private regular file: a link, another kind of entry and a file with another owner or wider access stay as they
    /// are.</summary>
    public static bool ReplaceIn(SafeFileHandle folder, string name, byte[] bytes)
    {
        using (SafeFileHandle? old = OpenRegular(folder, name, ReadAccess, mustBePrivate: true, out bool missing))
        {
            if (old is null && !missing)
            {
                return false;
            }
        }

        string temp = "." + name + "." + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + ".tmp";
        return WriteNew(folder, temp, bytes, name);
    }

    /// <summary>Removes the private regular file <paramref name="name"/>; true when none is there afterwards.</summary>
    public static bool DeleteIn(SafeFileHandle folder, string name)
    {
        using SafeFileHandle? file = OpenRegular(folder, name, ReadAccess | DeleteRight, mustBePrivate: true,
            out bool missing);
        return file is null ? missing : MarkDeleted(file);
    }

    /// <summary>Opens the private lock file <paramref name="name"/>, made when it is missing; <c>null</c> for a link,
    /// another kind of entry or a file that isn't private. No child inherits the handle.</summary>
    public static SafeFileHandle? OpenLockIn(SafeFileHandle folder, string name)
    {
        try
        {
            SafeFileHandle? file = Open(folder, name, ReadAccess | GenericWrite, ShareAll, NtOpenOrCreate, OptionFile,
                FileDescriptor(), out _);
            file = file is null ? null : KeepIf(file, isFolder: false);
            if (file is null || IsPrivate(file))
            {
                return file;
            }

            file.Dispose();
            return null;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return null;
        }
    }

    /// <summary>Takes the exclusive lock on <paramref name="file"/> without waiting; false when another handle has it.
    /// Closing the handle, also by the end of the process, gives it back.</summary>
    public static bool TryLock(SafeFileHandle file)
    {
        const uint FailImmediately = 0x1;
        const uint Exclusive = 0x2;
        NativeOverlapped start = default;
        return LockFileEx(file, FailImmediately | Exclusive, 0, 1, 0, ref start);
    }

    /// <summary>True when the open <paramref name="entry"/> is private to the current user.</summary>
    public static bool IsPrivate(SafeFileHandle entry)
    {
        try
        {
            return IsPrivate(entry, CurrentUser());
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="user"/> owns the open <paramref name="entry"/> and its access list allows
    /// nobody else. No list at all means everyone, and an entry of an unknown kind counts as someone else.</summary>
    internal static bool IsPrivate(SafeFileHandle entry, SecurityIdentifier user)
    {
        const int OwnerAndAccessList = 0x1 | 0x4;
        _ = GetKernelObjectSecurity(entry, OwnerAndAccessList, null, 0, out int length);
        byte[] bytes = new byte[Math.Max(length, 1)];
        if (length <= 0 || !GetKernelObjectSecurity(entry, OwnerAndAccessList, bytes, bytes.Length, out _))
        {
            return false;
        }

        RawSecurityDescriptor descriptor = new(bytes, 0);
        if (descriptor.Owner != user || descriptor.DiscretionaryAcl is null)
        {
            return false;
        }

        foreach (GenericAce entryRule in descriptor.DiscretionaryAcl)
        {
            bool isFine = entryRule is CommonAce rule
                && (rule.AceQualifier == AceQualifier.AccessDenied
                    || (rule.AceQualifier == AceQualifier.AccessAllowed && rule.SecurityIdentifier == user));
            if (!isFine)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The account this process runs as.</summary>
    internal static SecurityIdentifier CurrentUser()
    {
        using WindowsIdentity identity = WindowsIdentity.GetCurrent();
        return identity.User ?? throw new UnauthorizedAccessException();
    }

    private static bool IsExpected(Exception exception)
    {
        return exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or InvalidOperationException or NotSupportedException;
    }

    /// <summary>The descriptor a new file gets when it is made, so no handle ever sees it more open.</summary>
    private static byte[] FileDescriptor()
    {
        SecurityIdentifier user = CurrentUser();
        FileSecurity security = new();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(
            new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return security.GetSecurityDescriptorBinaryForm();
    }

    /// <summary>Writes the new private file <paramref name="name"/> and then gives it <paramref name="newName"/>, if
    /// any. A failure removes it by its handle.</summary>
    private static bool WriteNew(SafeFileHandle folder, string name, byte[] bytes, string? newName)
    {
        try
        {
            using SafeFileHandle? file = Open(folder, name, ReadAccess | GenericWrite | DeleteRight,
                FileShare.Read | FileShare.Delete, NtCreateNew, OptionFile, FileDescriptor(), out _);
            if (file is null)
            {
                return false;
            }

            bool written = false;
            try
            {
                if (IsPrivate(file))
                {
                    RandomAccess.Write(file, bytes, 0);
                    RandomAccess.FlushToDisk(file);
                    written = newName is null || Rename(file, newName);
                }
            }
            finally
            {
                if (!written)
                {
                    _ = MarkDeleted(file);
                }
            }

            return written;
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            return false;
        }
    }

    private static SafeFileHandle? OpenRegular(SafeFileHandle folder, string name, uint access, bool mustBePrivate,
        out bool missing)
    {
        SafeFileHandle? file = Open(folder, name, access, ShareAll, NtOpen, OptionFile, null, out missing);
        file = file is null ? null : KeepIf(file, isFolder: false);
        if (file is not null && mustBePrivate && !IsPrivate(file))
        {
            file.Dispose();
            return null;
        }

        return file;
    }

    /// <summary>The handle itself when it is open and no link but a folder or a regular file, as asked; else it is
    /// closed.</summary>
    private static SafeFileHandle? KeepIf(SafeFileHandle handle, bool isFolder)
    {
        try
        {
            if (!handle.IsInvalid)
            {
                FileAttributes attributes = File.GetAttributes(handle);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0
                    && ((attributes & FileAttributes.Directory) != 0) == isFolder)
                {
                    return handle;
                }
            }
        }
        catch (Exception exception) when (IsExpected(exception))
        {
            // Closed below.
        }

        handle.Dispose();
        return null;
    }

    private static string? PlaceOf(SafeFileHandle entry)
    {
        // The longest path Windows has. The result is the length without the closing zero, or 0 for a failure.
        char[] path = new char[32768];
        uint length = GetFinalPathNameByHandleW(entry, path, (uint)path.Length, 0);
        return length > 0 && length < path.Length ? new string(path, 0, (int)length) : null;
    }

    private static bool IsName(string name)
    {
        return name.Length > 0 && name is not ("." or "..") && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    /// <summary>Opens or makes one name in <paramref name="folder"/>, resolved from that open folder and never from a
    /// path.</summary>
    private static SafeFileHandle? Open(SafeFileHandle folder, string name, uint access, FileShare share,
        uint disposition, uint options, byte[]? descriptor, out bool missing)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(name);
        missing = false;
        if (!IsName(name))
        {
            return null;
        }

        nint characters = Marshal.StringToHGlobalUni(name);
        nint text = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
        nint security = Marshal.AllocHGlobal(Math.Max(descriptor?.Length ?? 0, 1));
        bool isHeld = false;
        try
        {
            folder.DangerousAddRef(ref isHeld);
            ushort length = checked((ushort)(name.Length * sizeof(char)));
            Marshal.StructureToPtr(
                new UnicodeString { Length = length, MaximumLength = length, Buffer = characters }, text, false);
            if (descriptor is not null)
            {
                Marshal.Copy(descriptor, 0, security, descriptor.Length);
            }

            ObjectAttributes attributes = new()
            {
                Length = Marshal.SizeOf<ObjectAttributes>(),
                RootDirectory = folder.DangerousGetHandle(),
                ObjectName = text,
                Attributes = CaseInsensitive,
                SecurityDescriptor = descriptor is null ? 0 : security,
            };
            int status = NtCreateFile(out SafeFileHandle opened, access, ref attributes, out _, 0,
                (uint)FileAttributes.Normal, share, disposition, options, 0, 0);
            if (status >= 0)
            {
                return opened;
            }

            opened.Dispose();
            missing = status is StatusNoSuchFile or StatusNameNotFound or StatusPathNotFound;
            return null;
        }
        finally
        {
            if (isHeld)
            {
                folder.DangerousRelease();
            }

            Marshal.FreeHGlobal(security);
            Marshal.FreeHGlobal(text);
            Marshal.FreeHGlobal(characters);
        }
    }

    /// <summary>Renames the open <paramref name="file"/> within its own folder: no root handle and a single name.</summary>
    private static bool Rename(SafeFileHandle file, string name)
    {
        // FILE_RENAME_INFORMATION: flags, padding, a root handle, the name's length in bytes, the name.
        byte[] text = System.Text.Encoding.Unicode.GetBytes(name);
        int lengthOffset = 2 * nint.Size;
        int nameOffset = lengthOffset + sizeof(uint);
        byte[] information = new byte[Math.Max(nameOffset + text.Length, 3 * nint.Size)];
        BitConverter.TryWriteBytes(information, RenameReplacePosix);
        BitConverter.TryWriteBytes(information.AsSpan(lengthOffset), text.Length);
        text.CopyTo(information, nameOffset);
        return NtSetInformationFile(file, out _, information, information.Length, RenameInformationEx) >= 0;
    }

    private static bool MarkDeleted(SafeFileHandle file)
    {
        byte delete = 1;
        return SetFileInformationByHandle(file, DispositionInformation, ref delete, 1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public nint RootDirectory;
        public nint ObjectName;
        public uint Attributes;
        public nint SecurityDescriptor;
        public nint SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public nint Status;
        public nuint Information;
    }

    // DllImport, not LibraryImport: the generated code would need AllowUnsafeBlocks.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint length,
        uint flags);

    [DllImport("ntdll.dll")]
    private static extern int NtCreateFile(out SafeFileHandle handle, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock result, nint allocation, uint fileAttributes, FileShare share, uint disposition, uint options,
        nint extendedAttributes, uint extendedLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetInformationFile(SafeFileHandle handle, out IoStatusBlock result, byte[] information,
        int length, int kind);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int kind, ref byte information,
        uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LockFileEx(SafeFileHandle file, uint flags, uint reserved, uint lengthLow,
        uint lengthHigh, ref NativeOverlapped start);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKernelObjectSecurity(SafeFileHandle handle, int information, byte[]? descriptor,
        int length, out int needed);
}
