using System.Text;

namespace PRWatch;

/// <summary>This machine's GUID in the data folder: a part of its labels on GitHub (<see cref="ReviewTag"/>) and of the
/// text that a tap's signature covers (<see cref="TapChecks"/>).</summary>
internal static class MachineId
{
    public const string FileName = "machine-id";

    private const int MaxBytes = 64;

    /// <summary>The GUID, made once; <c>null</c> when the file can't be used or a new one can't be saved.</summary>
    public static Guid? ReadOrMake(string folder)
    {
        ArgumentNullException.ThrowIfNull(folder);
        if (!PrivateFolder.MakeOrCheck(folder))
        {
            return null;
        }

        PrivateEntry entry = PrivateFolder.Read(folder, FileName, MaxBytes, out byte[] bytes);
        if (entry == PrivateEntry.Missing)
        {
            Guid made = Guid.NewGuid();
            if (PrivateFolder.Create(folder, FileName, Encoding.ASCII.GetBytes(made.ToString("D") + "\n")))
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
