namespace PRWatch;

/// <summary>Reads PRWatch's own files in the data folder: with RoomKit's <see cref="SafeFileReader"/>, and on Windows
/// only as private files of a private folder (<see cref="PrivateFolder"/>).</summary>
internal static class StoredFile
{
    /// <summary>The bytes of <paramref name="path"/>, or <c>null</c> when it is missing, refused or longer than
    /// <paramref name="max"/>.</summary>
    public static byte[]? ReadBytes(string path, long max)
    {
        if (!OperatingSystem.IsWindows())
        {
            return SafeFileReader.ReadBytes(path, max);
        }

        return PrivateFolder.Read(Path.GetDirectoryName(path)!, Path.GetFileName(path), (int)max, out byte[] bytes)
            == PrivateEntry.Read ? bytes : null;
    }
}
