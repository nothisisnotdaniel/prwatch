using System.Text;

namespace PRWatch;

/// <summary>This machine's GUID in the data folder: a part of its labels on GitHub (<see cref="ReviewTag"/>) and of the
/// text that a tap's signature covers (<see cref="TapChecks"/>).</summary>
internal static class MachineId
{
    public const string FileName = "machine-id";

    private const int MaxBytes = 64;

    /// <summary>One for the whole process, because <see cref="TapChecks"/> and <see cref="ReviewTag"/> are separate
    /// objects: a new file has its name before its content, so nobody may read it while another call makes it.</summary>
    private static readonly object Gate = new();

    /// <summary>The GUID, made once; <c>null</c> when the file can't be used or a new one can't be saved. A call waits
    /// until another one has ended.</summary>
    public static Guid? ReadOrMake(string folder)
    {
        return ReadOrMake(folder, PrivateFolder.Create);
    }

    /// <summary><see cref="ReadOrMake(string)"/> with another <paramref name="create"/> (folder, name, content) in place
    /// of <see cref="PrivateFolder.Create"/>. Only the tests call it (through <c>InternalsVisibleTo</c>).</summary>
    internal static Guid? ReadOrMake(string folder, Func<string, string, byte[], bool> create)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(create);
        lock (Gate)
        {
            return ReadOrMakeAlone(folder, create);
        }
    }

    private static Guid? ReadOrMakeAlone(string folder, Func<string, string, byte[], bool> create)
    {
        if (!PrivateFolder.MakeOrCheck(folder))
        {
            return null;
        }

        PrivateEntry entry = PrivateFolder.Read(folder, FileName, MaxBytes, out byte[] bytes);
        if (entry == PrivateEntry.Missing)
        {
            Guid made = Guid.NewGuid();
            if (create(folder, FileName, Encoding.ASCII.GetBytes(made.ToString("D") + "\n")))
            {
                return made;
            }

            // Somebody else may have made it meanwhile.
            entry = PrivateFolder.Read(folder, FileName, MaxBytes, out bytes);
        }

        return entry == PrivateEntry.Read
            && Guid.TryParseExact(Encoding.ASCII.GetString(bytes).TrimEnd('\n'), "D", out Guid id)
            && id != Guid.Empty
                ? id
                : null;
    }
}
