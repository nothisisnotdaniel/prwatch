namespace PRWatch;

/// <summary>Writes PRWatch's own files in the data folder with <see cref="SafeFileWriter"/>, as <c>0600</c>: a missing
/// file is first created empty with <c>0600</c> (<see cref="FileMode.CreateNew"/>, which fails on anything already
/// there, a symlink too), and <see cref="SafeFileWriter"/> keeps an existing file's mode. On Windows
/// <see cref="PrivateFolder"/> writes it, and a file or folder that isn't private is an
/// <see cref="IOException"/>.</summary>
internal static class PrivateFileWriter
{
    private const UnixFileMode Private = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    public static void Write(string path, byte[] bytes)
    {
        if (OperatingSystem.IsWindows())
        {
            string folder = Path.GetDirectoryName(path)!;
            if (!PrivateFolder.MakeOrCheck(folder) || !PrivateFolder.Replace(folder, Path.GetFileName(path), bytes))
            {
                throw new IOException("The data folder or a file in it is not private, or could not be written.");
            }

            return;
        }

        FileInfo target = new(path);
        if (!target.Exists && target.LinkTarget is null)
        {
            try
            {
                FileStreamOptions options = new()
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    UnixCreateMode = Private,
                };
                using FileStream created = new(path, options);
            }
            catch (IOException)
            {
                // Something appeared in between; SafeFileWriter decides whether it may be replaced.
            }
        }

        SafeFileWriter.Write(path, bytes);
    }
}
