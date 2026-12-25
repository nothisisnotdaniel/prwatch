using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace PRWatch;

/// <summary>The updater's last result and last check as <c>GET /api/update-result</c> serves them: read-only from
/// <c>&lt;data folder&gt;/update-result.json</c> and <c>&lt;data folder&gt;/last-check</c> (both written by RoomKit's
/// <c>scripts/updater.sh</c>, never by PRWatch) through <see cref="PrivateFileReader"/>. The answer is exactly
/// <c>{"state","run","result","version","previous","reason","lastCheck","folder"}</c>: <c>state</c> is <c>ok</c>,
/// <c>missing</c>, <c>folder_not_private</c> (the data folder is the user's but its mode is not exactly
/// <c>0700</c>) or <c>refused</c>; only an <c>ok</c> state fills <c>run</c> (ISO-8601 UTC), <c>result</c>,
/// <c>version</c> and <c>previous</c> (updated) or <c>reason</c> (update_failed), every value checked against the
/// fixed codes and patterns. <c>lastCheck</c> is the stamp as ISO-8601 UTC, or null. <c>folder</c> is the data
/// folder as given, only for <c>folder_not_private</c> (so the page can name it in its fix), else null; it is the
/// one path in the answer. Nothing read is logged, and a refused file's text never reaches the answer.</summary>
internal static partial class UpdateInfo
{
    public const string ResultFileName = "update-result.json";

    public const string LastCheckFileName = "last-check";

    /// <summary>The largest <c>update-result.json</c> read (as RoomKit's own reader).</summary>
    public const int MaxResultBytes = 4096;

    /// <summary>The largest <c>last-check</c> read: 15 digits and a line break (the updater's own cap).</summary>
    public const int MaxStampBytes = 16;

    public const string Ok = "ok";

    public const string Missing = "missing";

    public const string Refused = "refused";

    /// <summary>The data folder passed the no-follow open, the type and the owner check but its mode is not
    /// exactly <c>0700</c>; every check stays, only the reason is told.</summary>
    public const string FolderNotPrivate = "folder_not_private";

    public const string Updated = "updated";

    public const string Failed = "update_failed";

    /// <summary>The fixed failure codes <c>updater.sh</c> writes.</summary>
    public static readonly string[] Reasons = ["check", "no_answer", "swap", "bootstrap_failed", "rollback_failed"];

    /// <summary>The answer for the data folder <paramref name="folder"/> at <paramref name="now"/>.</summary>
    public static JsonObject Read(string folder, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(folder);
        PrivateRead result = PrivateFileReader.Read(folder, ResultFileName, MaxResultBytes);
        Parsed? parsed = result.State == PrivateReadState.Read ? Parse(result.Bytes!) : null;
        string state = result.State switch
        {
            PrivateReadState.Missing => Missing,
            PrivateReadState.FolderMode => FolderNotPrivate,
            PrivateReadState.Read when parsed is not null => Ok,
            _ => Refused,
        };
        return new JsonObject
        {
            ["state"] = state,
            ["run"] = parsed?.Run,
            ["result"] = parsed?.Result,
            ["version"] = parsed?.Version,
            ["previous"] = parsed?.Previous,
            ["reason"] = parsed?.Reason,
            ["lastCheck"] = LastCheck(folder, now),
            ["folder"] = state == FolderNotPrivate ? folder : null,
        };
    }

    /// <summary>The <c>last-check</c> stamp as ISO-8601 UTC: only digits (1 to 15) and one line break, epoch seconds
    /// at or before <paramref name="now"/>; null when the file is missing, refused or anything else.</summary>
    public static string? LastCheck(string folder, DateTimeOffset now)
    {
        PrivateRead stamp = PrivateFileReader.Read(folder, LastCheckFileName, MaxStampBytes);
        if (stamp.State != PrivateReadState.Read)
        {
            return null;
        }

        byte[] bytes = stamp.Bytes!;
        if (bytes.Length < 2 || bytes.Length > MaxStampBytes || bytes[^1] != (byte)'\n')
        {
            return null;
        }

        long seconds = 0;
        foreach (byte digit in bytes.AsSpan(0, bytes.Length - 1))
        {
            if (digit is < (byte)'0' or > (byte)'9')
            {
                return null;
            }

            seconds = (seconds * 10) + (digit - '0');
        }

        DateTimeOffset checkedAt;
        try
        {
            checkedAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }

        return checkedAt > now ? null : Iso(checkedAt);
    }

    /// <summary>The result when <paramref name="bytes"/> are valid UTF-8 holding exactly one JSON object of
    /// string values: <c>run</c>, <c>result</c> and <c>version</c>, and <c>previous</c> for <c>updated</c> or
    /// <c>reason</c> (one of <see cref="Reasons"/>) for <c>update_failed</c>; no other, duplicate or missing key;
    /// else null.</summary>
    private static Parsed? Parse(byte[] bytes)
    {
        try
        {
            _ = new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return null;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            Dictionary<string, string> fields = new(StringComparer.Ordinal);
            foreach (JsonProperty property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind != JsonValueKind.String
                    || !fields.TryAdd(property.Name, property.Value.GetString()!))
                {
                    return null;
                }
            }

            if (fields.Count != 4
                || !fields.TryGetValue("run", out string? run) || RunTime(run) is not { } runAt
                || !fields.TryGetValue("result", out string? result)
                || !fields.TryGetValue("version", out string? version) || !IsVersion(version))
            {
                return null;
            }

            if (result == Updated)
            {
                return fields.TryGetValue("previous", out string? previous) && IsVersion(previous)
                    ? new Parsed(Iso(runAt), Updated, version, previous, null)
                    : null;
            }

            if (result == Failed)
            {
                return fields.TryGetValue("reason", out string? reason) && Reasons.Contains(reason, StringComparer.Ordinal)
                    ? new Parsed(Iso(runAt), Failed, version, null, reason)
                    : null;
            }

            return null;
        }
    }

    /// <summary>True for a SemVer-like version as the updater writes it (no leading <c>v</c>).</summary>
    public static bool IsVersion(string? value)
    {
        return value is not null && VersionPattern().IsMatch(value);
    }

    /// <summary>The time of a run id like <c>20261118T201500Z</c> (UTC), else null.</summary>
    private static DateTimeOffset? RunTime(string? value)
    {
        if (value is null || !RunPattern().IsMatch(value))
        {
            return null;
        }

        return DateTimeOffset.TryParseExact(value, "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out DateTimeOffset at)
            ? at
            : null;
    }

    private static string Iso(DateTimeOffset at)
    {
        return at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
    }

    [GeneratedRegex("^[0-9]+\\.[0-9]+\\.[0-9]+(-[0-9A-Za-z.-]+)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();

    [GeneratedRegex("^[0-9]{8}T[0-9]{6}Z\\z", RegexOptions.CultureInvariant)]
    private static partial Regex RunPattern();

    private sealed record Parsed(string Run, string Result, string Version, string? Previous, string? Reason);
}

/// <summary>How a <see cref="PrivateFileReader.Read"/> ended.</summary>
internal enum PrivateReadState
{
    /// <summary>The folder or the file is not there.</summary>
    Missing,

    /// <summary>The folder or the file broke a rule, or a call failed.</summary>
    Refused,

    /// <summary>The opened folder is a folder of the current user, but its mode is not exactly <c>0700</c>.</summary>
    FolderMode,

    /// <summary>The bytes were read.</summary>
    Read,
}

/// <summary>The outcome of a read; <see cref="Bytes"/> is set only for <see cref="PrivateReadState.Read"/>.</summary>
internal readonly record struct PrivateRead(PrivateReadState State, byte[]? Bytes);

/// <summary>Reads one small private file of the user's: the folder is opened with <c>O_NOFOLLOW | O_DIRECTORY</c>
/// (a symlink or anything but a folder is refused) and, on that descriptor, must be a folder of the current user
/// with mode <c>0700</c> (checked in that order: type, owner, mode; only a folder that fails just the mode check
/// reads as <see cref="PrivateReadState.FolderMode"/>, every other failure is refused); the file is opened
/// relative to it with <c>O_NOFOLLOW | O_NONBLOCK</c> and, on its own descriptor (<c>fstat</c>), must be a regular
/// file of the current user with mode <c>0600</c> and at most the cap. It never writes, creates or deletes
/// anything. macOS and Linux glibc x64/arm64 only; elsewhere every read is refused.</summary>
internal static class PrivateFileReader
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

    private const int StatBufferBytes = 512;

    private static readonly Layout Flags = CreateLayout();

    /// <summary>Reads <c>&lt;folder&gt;/&lt;fileName&gt;</c> (<paramref name="fileName"/> one path component) by the
    /// rules above, at most <paramref name="max"/> bytes.</summary>
    public static PrivateRead Read(string folder, string fileName, int max)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(fileName);
        if (!Flags.Supported || max < 0 || fileName.Length == 0 || fileName is "." or ".."
            || fileName.IndexOfAny(['/', '\0']) >= 0)
        {
            return new PrivateRead(PrivateReadState.Refused, null);
        }

        try
        {
            return ReadChecked(folder, fileName, max);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException)
        {
            return new PrivateRead(PrivateReadState.Refused, null);
        }
    }

    private static PrivateRead ReadChecked(string folderPath, string fileName, int max)
    {
        int folder = Open(folderPath, Flags.ReadOnly | Flags.Directory | Flags.NoFollow | Flags.CloseOnExec, 0);
        if (folder < 0)
        {
            return Failure(Marshal.GetLastPInvokeError());
        }

        try
        {
            Ownership folderCheck = Check(folder, TypeDirectory, FolderMode);
            if (folderCheck != Ownership.Passed)
            {
                return new PrivateRead(
                    folderCheck == Ownership.WrongMode ? PrivateReadState.FolderMode : PrivateReadState.Refused, null);
            }

            int file = OpenAt(folder, fileName, Flags.ReadOnly | Flags.NoFollow | Flags.NonBlock | Flags.CloseOnExec, 0);
            if (file < 0)
            {
                return Failure(Marshal.GetLastPInvokeError());
            }

            try
            {
                if (Check(file, TypeRegular, FileMode) != Ownership.Passed)
                {
                    return new PrivateRead(PrivateReadState.Refused, null);
                }

                byte[]? bytes = ReadCapped(file, max);
                return bytes is null
                    ? new PrivateRead(PrivateReadState.Refused, null)
                    : new PrivateRead(PrivateReadState.Read, bytes);
            }
            finally
            {
                _ = Close(file);
            }
        }
        finally
        {
            _ = Close(folder);
        }
    }

    private static PrivateRead Failure(int errno)
    {
        return new PrivateRead(errno == Enoent ? PrivateReadState.Missing : PrivateReadState.Refused, null);
    }

    /// <summary>How <see cref="Check"/> ended.</summary>
    private enum Ownership
    {
        /// <summary>The type, the owner and exactly the mode are right.</summary>
        Passed,

        /// <summary>The type and the owner are right, the mode is not.</summary>
        WrongMode,

        /// <summary><c>fstat</c> failed, or the type or the owner is wrong.</summary>
        Failed,
    }

    /// <summary>Checks <c>fstat</c> on the descriptor in this order: the type, the current user as owner, then
    /// exactly the mode.</summary>
    private static Ownership Check(int descriptor, int type, int mode)
    {
        byte[] buffer = new byte[StatBufferBytes];
        int result = Flags.MacInode64Symbol ? FstatInode64(descriptor, buffer) : Fstat(descriptor, buffer);
        if (result != 0)
        {
            return Ownership.Failed;
        }

        int bits = Flags.ModeWidth == 2
            ? BitConverter.ToUInt16(buffer, Flags.ModeOffset)
            : (int)BitConverter.ToUInt32(buffer, Flags.ModeOffset);
        uint owner = BitConverter.ToUInt32(buffer, Flags.UidOffset);
        if ((bits & TypeMask) != type || owner != GetEuid())
        {
            return Ownership.Failed;
        }

        return (bits & ModeBits) == mode ? Ownership.Passed : Ownership.WrongMode;
    }

    /// <summary>The file's bytes, or null when it holds more than <paramref name="max"/> or a read fails.</summary>
    private static byte[]? ReadCapped(int file, int max)
    {
        byte[] buffer = new byte[max + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            nint count = ReadBytes(file, ref buffer[total], buffer.Length - total);
            if (count < 0)
            {
                if (Marshal.GetLastPInvokeError() == Eintr)
                {
                    continue;
                }

                return null;
            }

            if (count == 0)
            {
                break;
            }

            total += (int)count;
        }

        return total > max ? null : buffer[..total];
    }

    private static Layout CreateLayout()
    {
        Architecture architecture = RuntimeInformation.OSArchitecture;
        if (OperatingSystem.IsMacOS() && architecture is Architecture.X64 or Architecture.Arm64)
        {
            // <sys/fcntl.h>: O_RDONLY 0, O_NONBLOCK 0x4, O_NOFOLLOW 0x100, O_DIRECTORY 0x100000, O_CLOEXEC
            // 0x1000000. struct stat (64-bit inode): st_dev int32 at 0, st_mode uint16 at 4, st_nlink at 6, st_ino
            // at 8, st_uid uint32 at 16.
            return new Layout(true, ReadOnly: 0, NoFollow: 0x100, NonBlock: 0x4, Directory: 0x100000,
                CloseOnExec: 0x1000000, ModeOffset: 4, ModeWidth: 2, UidOffset: 16,
                MacInode64Symbol: architecture == Architecture.X64);
        }

        if (OperatingSystem.IsLinux() && !RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.Ordinal))
        {
            if (architecture == Architecture.X64)
            {
                // x86_64: O_NONBLOCK 04000, O_DIRECTORY 0200000, O_NOFOLLOW 0400000, O_CLOEXEC 02000000; struct
                // stat: st_mode uint32 at 24, st_uid uint32 at 28.
                return new Layout(true, ReadOnly: 0, NoFollow: 0x20000, NonBlock: 0x800, Directory: 0x10000,
                    CloseOnExec: 0x80000, ModeOffset: 24, ModeWidth: 4, UidOffset: 28, MacInode64Symbol: false);
            }

            if (architecture == Architecture.Arm64)
            {
                // aarch64: O_DIRECTORY 040000, O_NOFOLLOW 0100000; struct stat (asm-generic): st_mode uint32 at
                // 16, st_nlink at 20, st_uid uint32 at 24.
                return new Layout(true, ReadOnly: 0, NoFollow: 0x8000, NonBlock: 0x800, Directory: 0x4000,
                    CloseOnExec: 0x80000, ModeOffset: 16, ModeWidth: 4, UidOffset: 24, MacInode64Symbol: false);
            }
        }

        return new Layout(false, 0, 0, 0, 0, 0, 0, 0, 0, false);
    }

    private sealed record Layout(bool Supported, int ReadOnly, int NoFollow, int NonBlock, int Directory,
        int CloseOnExec, int ModeOffset, int ModeWidth, int UidOffset, bool MacInode64Symbol);

    // Neither open nor openat is called with O_CREAT, so their variadic mode is never read.
    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, int mode);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags,
        int mode);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int Fstat(int descriptor, byte[] buffer);

    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int FstatInode64(int descriptor, byte[] buffer);

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern nint ReadBytes(int file, ref byte buffer, nint count);

    [DllImport("libc", EntryPoint = "close", SetLastError = true)]
    private static extern int Close(int file);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEuid();
}
