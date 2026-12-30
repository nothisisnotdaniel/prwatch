using System.Globalization;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The command <c>devices</c>, the only way to trust or remove a device for Face ID: the user runs it on the
/// worker's machine. It reads the request that the worker left, shows the device with its code and asks. It needs no
/// running worker and opens no connection. Every text is fixed but for names, addresses, dates and the code.</summary>
internal sealed class DevicesCommand
{
    public const string Name = "devices";

    public const string Confirm = "confirm";

    public const string Remove = "remove";

    public const string Usage =
        "Usage: devices                  lists the devices registered for Face ID\n"
        + "       devices confirm          asks whether to register the device that waits\n"
        + "       devices remove <name>    removes a device (quote a name with spaces)\n"
        + "Each also takes --TokenFile <file>.";

    public const string UnreadableText =
        "The list of devices can't be read: devices.json in the data folder is a link, has a wrong owner or mode, or isn't "
        + "valid, or the folder itself isn't private. Nothing was changed. Correct or remove the file, on a Mac usually in "
        + "~/Library/Application Support/PRWatch.";

    public const string EmptyText = "No device is registered.";

    public const string AddressText = "A registration counts only for the address it was made for.";

    /// <summary>Follows a device whose address isn't the page's any more.</summary>
    public const string AgainText = ": must be registered again";

    public const string NoRequestText =
        "No registration waits. Register the device on PRWatch's page first, then run this within 5 minutes.";

    public const string CompareText = "Say yes only if the page on your device shows the same code.";

    public const string AskText = "Trust this device? [y/N] ";

    public const string DeclinedText =
        "Not registered. The passkey stays on the device until you delete it there in the Passwords app.";

    public const string GoneText =
        "This registration ended meanwhile: it is too old, was used or was replaced by another one. Nothing was "
        + "registered. Start again on the page.";

    public const string BusyText =
        "The devices can't be locked: something else is changing them, or the data folder can't be used. Nothing was "
        + "changed.";

    public const string NameTakenText =
        "A device with this name is registered already. Remove it first, or register again with another name. Nothing was "
        + "registered.";

    public const string AlreadyText = "This passkey is registered already. Nothing was changed.";

    public const string TooManyText = "20 devices are registered, which is the most. Remove one first. Nothing was registered.";

    public const string NotSavedText = "The device can't be saved. Nothing was registered. Start again on the page.";

    public const string SavedText = "Registered.";

    public const string UnknownText = "No device has this name. Nothing was changed.";

    public const string NotRemovedText = "The list can't be saved. Nothing was removed.";

    public const string RemovedText = "Removed. The passkey stays on the device until you delete it there in the Passwords app.";

    private const string TokenFileOption = "--TokenFile";

    private readonly TextReader input;

    private readonly TextWriter output;

    private readonly TimeProvider time;

    private readonly HostSystem system;

    public DevicesCommand(TextReader input, TextWriter output, TimeProvider time, HostSystem? system = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(time);
        this.input = input;
        this.output = output;
        this.time = time;
        this.system = system ?? HostSystem.Current;
    }

    /// <summary>True when <paramref name="args"/> begin with the command.</summary>
    public static bool IsCommand(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return args.Count > 0 && args[0] == Name;
    }

    /// <summary>Runs the command in <paramref name="args"/> and gives the exit code: 0 done, 1 refused, declined or failed,
    /// 2 a wrong command line.</summary>
    public int Run(IReadOnlyList<string> args)
    {
        if (!IsCommand(args) || !TryRead(args, out List<string> words, out string? tokenFile))
        {
            return Say(Usage, DevOptions.RefusedExitCode);
        }

        if (words is not ([] or [Confirm] or [Remove, _]))
        {
            return Say(Usage, DevOptions.RefusedExitCode);
        }

        if (system.IsWindows)
        {
            return Say(HostSystem.NoFaceIdText + " Nothing was changed.", 1);
        }

        string folder = DataPaths.DataFolder(tokenFile);
        DeviceFiles files = new(folder, time);
        return words switch
        {
            [Confirm] => Ask(files),
            [Remove, string name] => RemoveDevice(files, name),
            _ => List(files, new RemoteFiles(folder).ReadTarget().Address),
        };
    }

    private int List(DeviceFiles files, PageAddress? address)
    {
        if (files.ReadList() is not { } devices)
        {
            return Say(UnreadableText, 1);
        }

        if (devices.Count == 0)
        {
            return Say(EmptyText, 0);
        }

        foreach (Device device in devices)
        {
            output.WriteLine(device.Name + ", registered " + Date(device.RegisteredAt) + " for " + device.Address
                + (address is not null && address.Text != device.Address ? AgainText : ""));
        }

        return Say(AddressText, 0);
    }

    private int Ask(DeviceFiles files)
    {
        if (files.ReadList() is not { } devices)
        {
            return Say(UnreadableText, 1);
        }

        if (files.ReadRequest() is not { } shown || !shown.IsOpen(time.GetUtcNow()))
        {
            return Say(NoRequestText, 1);
        }

        if (DeviceFiles.Refusal(devices, shown.Name, shown.CredentialId) is { } refusal)
        {
            return Say(RefusalText(refusal), 1);
        }

        string code = shown.Code();
        output.WriteLine("Device:  " + shown.Name);
        output.WriteLine("Address: " + shown.Address);
        output.WriteLine("Code:    " + code[..4] + " " + code[4..]);
        output.WriteLine(CompareText);
        // The lock isn't held meanwhile: the answer may take as long as it likes.
        output.Write(AskText);
        output.Flush();
        bool yes = input.ReadLine()?.Trim() is "y" or "Y" or "yes";
        DateTimeOffset answeredAt = time.GetUtcNow();
        using SettingsLock? held = files.Lock();
        if (held is null)
        {
            return Say(BusyText, 1);
        }

        bool isShown = files.ReadRequest() == shown;
        if (!yes)
        {
            return Say(!isShown || files.RemoveRequest() ? DeclinedText : BusyText, 1);
        }

        return isShown && shown.IsOpen(answeredAt) ? Trust(files, shown, answeredAt) : Say(GoneText, 1);
    }

    /// <summary>Uses the request up, then stores its device: a request never counts twice, whatever fails after.</summary>
    private int Trust(DeviceFiles files, DeviceRequest request, DateTimeOffset now)
    {
        if (!files.RemoveRequest())
        {
            return Say(NotSavedText, 1);
        }

        if (files.ReadList() is not { } devices)
        {
            return Say(UnreadableText, 1);
        }

        if (DeviceFiles.Refusal(devices, request.Name, request.CredentialId) is { } refusal)
        {
            return Say(RefusalText(refusal), 1);
        }

        Device device = new()
        {
            Name = request.Name,
            CredentialId = request.CredentialId,
            PublicKey = request.PublicKey,
            Address = request.Address,
            RegisteredAt = now,
        };
        return files.SaveList([.. devices, device]) ? Say(SavedText, 0) : Say(NotSavedText, 1);
    }

    private int RemoveDevice(DeviceFiles files, string name)
    {
        // Looked at without the lock first, which would make its file.
        if (files.ReadList() is not { } before)
        {
            return Say(UnreadableText, 1);
        }

        if (!before.Any(device => DeviceFiles.IsNamed(device, name)))
        {
            return Say(UnknownText, 1);
        }

        using SettingsLock? held = files.Lock();
        if (held is null)
        {
            return Say(BusyText, 1);
        }

        if (files.ReadList() is not { } devices)
        {
            return Say(UnreadableText, 1);
        }

        List<Device> left = [.. devices.Where(device => !DeviceFiles.IsNamed(device, name))];
        if (left.Count == devices.Count)
        {
            return Say(UnknownText, 1);
        }

        return files.SaveList(left) ? Say(RemovedText, 0) : Say(NotRemovedText, 1);
    }

    private static string RefusalText(string code)
    {
        return code switch
        {
            DeviceErrors.NameTaken => NameTakenText,
            DeviceErrors.AlreadyRegistered => AlreadyText,
            _ => TooManyText,
        };
    }

    /// <summary>The words after the command and the token file; false for a repeated option or one without a
    /// value.</summary>
    private static bool TryRead(IReadOnlyList<string> args, out List<string> words, out string? tokenFile)
    {
        words = [];
        tokenFile = null;
        for (int index = 1; index < args.Count; index++)
        {
            string arg = args[index];
            bool joined = arg.StartsWith(TokenFileOption + "=", StringComparison.Ordinal);
            if (!joined && arg != TokenFileOption)
            {
                words.Add(arg);
                continue;
            }

            string? value = joined ? arg[(TokenFileOption.Length + 1)..] : ++index < args.Count ? args[index] : null;
            if (tokenFile is not null || string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            tokenFile = value;
        }

        return true;
    }

    private static string Date(DateTimeOffset at)
    {
        return at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + " UTC";
    }

    private int Say(string text, int code)
    {
        output.WriteLine(text);
        return code;
    }
}
