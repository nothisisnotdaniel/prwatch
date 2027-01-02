using System.Text.Json;

namespace PRWatch;

/// <summary>What <see cref="SettingsFile.Read"/> found.</summary>
internal enum SettingsFileKind
{
    /// <summary>There is no file.</summary>
    Missing,

    /// <summary>Every rule holds.</summary>
    Valid,

    /// <summary>The only faults are stored paths that are no longer valid.</summary>
    Stale,

    /// <summary>No JSON, too large, not readable, or any other fault.</summary>
    Unusable,

    /// <summary>The file is a symlink; it is neither read nor written.</summary>
    Linked,
}

/// <summary>The file as it was read. <paramref name="Values"/> only for a valid or stale one;
/// <paramref name="StalePaths"/> are the field names of a stale one's paths; <paramref name="OldShape"/> is true for the
/// shape without <c>roots</c>.</summary>
internal sealed record SettingsRead(SettingsFileKind Kind, Settings? Values, IReadOnlyList<string> StalePaths,
    bool OldShape);

/// <summary><c>prwatch-settings.json</c> in the data folder, as the worker (<see cref="SettingsStore"/>) and the command
/// <c>paths</c> (<see cref="PathsCommand"/>) share it. A save holds the <see cref="SettingsLock"/>, reads the file again
/// under it, applies only its own fields and writes atomically through <see cref="PrivateFileWriter"/>: a new file is
/// <c>0600</c>, an existing one keeps its mode, and a link is refused.</summary>
internal sealed class SettingsFile
{
    public const string FileName = "prwatch-settings.json";

    public const int MaxBytes = 64 * 1024;

    private readonly string folder;

    private readonly TimeProvider time;

    private readonly HostSystem? system;

    public SettingsFile(string folder, TimeProvider time, HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(time);
        this.folder = folder;
        this.time = time;
        this.system = system;
        Path = System.IO.Path.Combine(folder, FileName);
    }

    public string Path { get; }

    /// <summary>The lock for one save, or <c>null</c> when it can't be had (<see cref="SettingsLock.Take"/>).</summary>
    public SettingsLock? Lock()
    {
        return SettingsLock.Take(folder, time);
    }

    /// <summary>Reads the file without following a link; its type, and on Windows its owner and access list, is
    /// checked on the opened handle.</summary>
    public SettingsRead Read()
    {
        try
        {
            FileInfo file = new(Path);
            if (file.LinkTarget is not null)
            {
                return Without(SettingsFileKind.Linked);
            }

            if (!file.Exists)
            {
                return Without(SettingsFileKind.Missing);
            }

            byte[]? bytes = OperatingSystem.IsWindows()
                ? StoredFile.ReadBytes(Path, MaxBytes)
                : FolderHandleWriter.ReadNoFollow(folder, [], FileName, MaxBytes);
            if (bytes is null || bytes.Length > MaxBytes)
            {
                return Without(SettingsFileKind.Unusable);
            }

            using JsonDocument document = JsonDocument.Parse(bytes);
            Settings? values = SettingsRules.MergeFile(Settings.Defaults(null), document.RootElement,
                out IReadOnlyList<string> stalePaths, out bool oldShape, system);
            return values is null
                ? Without(SettingsFileKind.Unusable)
                : new SettingsRead(stalePaths.Count == 0 ? SettingsFileKind.Valid : SettingsFileKind.Stale, values,
                    stalePaths, oldShape);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or IOException
            or UnauthorizedAccessException)
        {
            // InvalidOperationException: a name or text that is no valid UTF-16.
            return Without(SettingsFileKind.Unusable);
        }
    }

    /// <summary>Writes the settings; false when that fails. Only under the lock.</summary>
    public bool Save(Settings settings)
    {
        try
        {
            PrivateFileWriter.Write(Path, JsonSerializer.SerializeToUtf8Bytes(settings, PrWatchJson.FileOptions));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static SettingsRead Without(SettingsFileKind kind)
    {
        return new SettingsRead(kind, null, [], OldShape: false);
    }
}
