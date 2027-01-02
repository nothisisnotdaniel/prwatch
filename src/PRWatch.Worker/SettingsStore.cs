using System.Text.Json;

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

/// <summary>The settings in use, loaded from <c>prwatch-settings.json</c> in the data folder (<see cref="SettingsFile"/>,
/// never RoomKit's <c>settings.json</c>). A missing file gives the defaults. A file that can't be read or breaks a rule is
/// never overwritten on load: the settings are the defaults (so <c>enabled</c> is off) and the status gets
/// <c>settings_unreadable</c>. A file of the old shape (one root, no <c>roots</c>) becomes <c>roots.claude</c> and
/// is saved back in the new shape; if that save fails, the migrated settings are used and the file is left as it
/// was. The command <c>paths</c> writes the same file: every save applies its change to what the file holds then, and
/// <see cref="StartLooking"/> takes up what someone else saved.</summary>
internal sealed class SettingsStore : IDisposable
{
    public const string FileName = SettingsFile.FileName;

    /// <summary>How often the store looks at its file.</summary>
    public static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(5);

    /// <summary>Held while <see cref="current"/> is read or set, never for longer.</summary>
    private readonly object gate = new();

    /// <summary>Held for a whole <see cref="Change"/> or <see cref="Look"/>, the wait for the file's lock
    /// included.</summary>
    private readonly object saving = new();

    private readonly SettingsFile file;

    private readonly StatusStore status;

    private readonly TimeProvider time;

    private readonly HostSystem system;

    private Settings current;

    private ITimer? looking;

    public SettingsStore(string folder, string? configuredFactoryRoot, StatusStore status, TimeProvider time,
        HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(folder);
        ArgumentNullException.ThrowIfNull(status);
        ArgumentNullException.ThrowIfNull(time);
        this.status = status;
        this.time = time;
        this.system = system ?? HostSystem.Current;
        file = new SettingsFile(folder, time, this.system);
        SettingsRead read = file.Read();
        if (read is { Kind: SettingsFileKind.Valid, OldShape: true })
        {
            read = Migrate(read);
        }

        // The config value FactoryRoot fills roots.claude.path only while there is no settings file.
        current = read is { Kind: SettingsFileKind.Valid, Values: { } loaded }
            ? loaded
            : Settings.Defaults(configuredFactoryRoot);
        if (read.Kind is not (SettingsFileKind.Valid or SettingsFileKind.Missing))
        {
            status.RecordError(StatusError.SettingsUnreadable);
        }
    }

    /// <summary>Raised after new settings are in use, saved by <see cref="Change"/> or found by <see cref="Look"/>
    /// (outside the store's locks).</summary>
    public event EventHandler<SettingsChangedEventArgs>? Changed;

    /// <summary>The full path of <c>prwatch-settings.json</c>.</summary>
    public string Path => file.Path;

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

    /// <summary>Applies the object's fields to the settings, checks them and saves them, under the file's lock. They are
    /// applied to the file's values when it is valid, and to the settings in memory when it is missing or can't be used
    /// (the save then replaces it). While a stored path isn't valid, only a switch-off is saved: it changes nothing else in
    /// the file. Nothing is written when a field is invalid, the lock can't be had or the save fails. Which paths a page may
    /// name is <see cref="WorkerLink"/>'s check, made before.</summary>
    public SettingsChange Change(JsonElement body)
    {
        bool switchOff = SettingsRules.IsSwitchOff(body);
        Settings previous;
        Settings next;
        lock (saving)
        {
            using SettingsLock? held = file.Lock();
            if (held is null)
            {
                return Failed();
            }

            SettingsRead read = file.Read();
            if (read.Kind == SettingsFileKind.Linked)
            {
                return Failed();
            }

            bool stale = read.Kind == SettingsFileKind.Stale;
            previous = Current;
            Settings basis = read.Kind == SettingsFileKind.Valid ? read.Values! : previous;
            if (switchOff)
            {
                next = basis with { Enabled = false };
            }
            else if (stale)
            {
                return new SettingsChange(null, read.StalePaths, SaveFailed: false);
            }
            else if (SettingsRules.Merge(basis, body, out IReadOnlyList<string> fields, system) is { } merged)
            {
                next = merged;
            }
            else
            {
                return new SettingsChange(null, fields, SaveFailed: false);
            }

            if (!file.Save(stale ? read.Values! with { Enabled = false } : next))
            {
                return Failed();
            }

            Use(next);
            // A switch-off is saved unchecked, so the file may still have a fault.
            if (!stale && (!switchOff || SettingsRules.Check(next, system).Count == 0))
            {
                status.ForgetError(StatusError.SettingsUnreadable);
            }
        }

        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, next));
        return new SettingsChange(next, [], SaveFailed: false);
    }

    /// <summary>Looks at the file every <see cref="LookInterval"/> from now on, until the store is disposed.</summary>
    public void StartLooking()
    {
        lock (saving)
        {
            looking ??= time.CreateTimer(_ => Look(), null, LookInterval, LookInterval);
        }
    }

    /// <summary>Uses a valid file whose values differ from the settings in memory, as after a saved change: the login
    /// state is reset and <see cref="Changed"/> raised. Any other file changes nothing. Skipped while a save
    /// runs.</summary>
    internal void Look()
    {
        if (!Monitor.TryEnter(saving))
        {
            return;
        }

        Settings previous;
        Settings next;
        try
        {
            if (file.Read() is not { Kind: SettingsFileKind.Valid, Values: { } values })
            {
                return;
            }

            status.ForgetError(StatusError.SettingsUnreadable);
            previous = Current;
            next = values;
            if (SettingsRules.Same(previous, next))
            {
                return;
            }

            Use(next);
            status.ResetLogin();
        }
        finally
        {
            Monitor.Exit(saving);
        }

        Changed?.Invoke(this, new SettingsChangedEventArgs(previous, next));
    }

    public void Dispose()
    {
        looking?.Dispose();
    }

    /// <summary>Saves a file of the old shape in the new one and gives what the file holds then; a failed save leaves it
    /// as it was.</summary>
    private SettingsRead Migrate(SettingsRead before)
    {
        using SettingsLock? held = file.Lock();
        if (held is null)
        {
            return before;
        }

        SettingsRead read = file.Read();
        if (read is { Kind: SettingsFileKind.Valid, OldShape: true, Values: { } values })
        {
            file.Save(values);
        }

        return read;
    }

    private void Use(Settings settings)
    {
        lock (gate)
        {
            current = settings;
        }
    }

    private static SettingsChange Failed()
    {
        return new SettingsChange(null, [], SaveFailed: true);
    }
}
