using System.Text.Json;
using System.Text.Json.Nodes;

namespace PRWatch;

/// <summary>The outcome of <see cref="SettingsStore.Change"/>: the saved settings, or the invalid fields, or a
/// failed save.</summary>
internal sealed record SettingsChange(Settings? Saved, IReadOnlyList<string> Fields, bool SaveFailed);

/// <summary>The settings before and after a saved <see cref="SettingsStore.Change"/>.</summary>
internal sealed class SettingsChangedEventArgs : EventArgs
{
    public SettingsChangedEventArgs(Settings previous, Settings current)
    {
        Previous = previous;
        Current = current;
    }

    public Settings Previous { get; }

    public Settings Current { get; }
}

/// <summary>Loads and saves <c>prwatch-settings.json</c> in the data folder (never RoomKit's
/// <c>settings.json</c>). A missing file gives the defaults. A file that can't be read or breaks a rule is never
/// overwritten on load: the settings are the defaults (so <c>enabled</c> is off) and the status gets
/// <c>settings_unreadable</c>. A file of the old shape (one root, no <c>roots</c>) becomes <c>roots.claude</c> and
/// is saved back in the new shape; if that save fails, the migrated settings are used and the file is left as it
/// was. Saves are atomic through <see cref="PrivateFileWriter"/>: a new file is <c>0600</c>, an existing one (a
/// migrated one too) keeps its mode.</summary>
internal sealed class SettingsStore
{
    public const string FileName = "prwatch-settings.json";

    public const long MaxFileBytes = 64 * 1024;

    private readonly object gate = new();

    private readonly Settings defaults;

    private Settings current;

    public SettingsStore(string folder, string? configuredFactoryRoot, StatusStore status)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(status);
        Path = System.IO.Path.Combine(folder, FileName);
        defaults = Settings.Defaults(configuredFactoryRoot);
        // The config value FactoryRoot fills roots.claude.path only while there is no settings file.
        Settings? loaded = Load(Path, Settings.Defaults(null), out bool unreadable, out bool migrated);
        current = loaded ?? defaults;
        if (loaded is not null && migrated)
        {
            Save(Path, loaded);
        }

        if (unreadable)
        {
            status.RecordError(StatusError.SettingsUnreadable);
        }
    }

    /// <summary>Raised after <see cref="Change"/> has saved new settings (outside the store's lock).</summary>
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <summary>The full path of <c>prwatch-settings.json</c>.</summary>
    public string Path { get; }

    /// <summary>The current settings.</summary>
    public Settings Current
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>Merges the object's fields into the current settings, checks them and saves them. Nothing is
    /// written when a field is invalid or the save fails.</summary>
    public SettingsChange Change(JsonElement body)
    {
        Settings previous;
        Settings? merged;
        lock (gate)
        {
            merged = SettingsRules.Merge(current, body, out IReadOnlyList<string> fields);
            if (merged is null)
            {
                return new SettingsChange(null, fields, SaveFailed: false);
            }

            if (!Save(Path, merged))
            {
                return new SettingsChange(null, [], SaveFailed: true);
            }

            previous = current;
            current = merged;
        }

        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, merged));
        return new SettingsChange(merged, [], SaveFailed: false);
    }

    /// <summary>The settings as the API returns them: every shared field, and per kind of
    /// <see cref="RootKinds"/> in <c>roots</c> its fields (<c>path</c> <c>null</c> while unset) plus the read-only
    /// <c>effectiveMode</c>, <c>effectiveModel</c> (that mode's <c>reviewer-code</c> model), <c>knownProjects</c>
    /// and <c>knownModes</c>, each read from that root only.</summary>
    public static JsonObject View(Settings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        JsonObject view = (JsonObject)JsonSerializer.SerializeToNode(settings, PrWatchJson.Options)!;
        JsonObject roots = new();
        foreach (string kind in RootKinds.Names)
        {
            RootSettings root = settings.Root(kind);
            JsonObject entry = (JsonObject)JsonSerializer.SerializeToNode(root, PrWatchJson.Options)!;
            FactoryInfo info = FactoryInfo.Read(root.Path);
            string? mode = root.ReviewerMode ?? info.DefaultMode;
            if (mode is not null && !info.Modes.Contains(mode, StringComparer.Ordinal))
            {
                mode = null;
            }

            string? model = mode is not null && info.ReviewerModels.TryGetValue(mode, out string? found)
                ? found
                : null;
            entry["effectiveMode"] = mode;
            entry["effectiveModel"] = model;
            entry["knownProjects"] = new JsonArray(
                [.. info.Projects.Select(name => (JsonNode?)JsonValue.Create(name))]);
            entry["knownModes"] = new JsonArray([.. info.Modes.Select(name => (JsonNode?)JsonValue.Create(name))]);
            roots[kind] = entry;
        }

        view["roots"] = roots;
        return view;
    }

    /// <summary>Writes the settings atomically (a new file as <c>0600</c>, an existing one keeps its mode); false
    /// when the save fails.</summary>
    private static bool Save(string path, Settings settings)
    {
        try
        {
            PrivateFileWriter.Write(path, JsonSerializer.SerializeToUtf8Bytes(settings, PrWatchJson.FileOptions));
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>The settings in the file, <c>null</c> when it is missing (<paramref name="unreadable"/> false) or
    /// can't be used (<paramref name="unreadable"/> true). <paramref name="migrated"/> is true for a file of the
    /// old shape.</summary>
    private static Settings? Load(string path, Settings defaults, out bool unreadable, out bool migrated)
    {
        unreadable = false;
        migrated = false;
        FileInfo file = new(path);
        if (!file.Exists && file.LinkTarget is null)
        {
            return null;
        }

        unreadable = true;
        byte[]? bytes = SafeFileReader.ReadBytes(path, MaxFileBytes);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(bytes);
            Settings? loaded = SettingsRules.MergeFile(defaults, document.RootElement, out migrated);
            unreadable = loaded is null;
            return loaded;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
