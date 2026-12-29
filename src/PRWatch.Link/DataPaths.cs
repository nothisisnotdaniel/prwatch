namespace PRWatch;

/// <summary>Where both programs find PRWatch's data folder and RoomKit's token file in it.</summary>
internal static class DataPaths
{
    public const string FolderName = "PRWatch";

    /// <summary>RoomKit's name of the token file in the data folder.</summary>
    public const string TokenFileName = "access-token";

    /// <summary>The full path of the token file: the config value <c>TokenFile</c>, else
    /// <c>~/Library/Application Support/PRWatch/access-token</c>.</summary>
    public static string TokenFile(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }

        string data = Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return Path.Combine(data, FolderName, TokenFileName);
    }

    /// <summary>The data folder: the folder of <see cref="TokenFile"/>.</summary>
    public static string DataFolder(string? configuredTokenFile)
    {
        return Path.GetDirectoryName(TokenFile(configuredTokenFile))!;
    }
}
