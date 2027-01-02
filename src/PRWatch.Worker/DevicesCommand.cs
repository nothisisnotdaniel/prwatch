using System.Globalization;
using PRWatch.Link;

namespace PRWatch;

/// <summary>The command <c>devices</c>, the only way to trust or remove a device for Face ID and to set the page's
/// address for it: the user runs it on the worker's machine. It reads the request that the worker left, shows the
/// device with its code and asks. It needs no running worker and opens no connection. Every text is fixed but for
/// names, addresses, dates and the code.</summary>
internal sealed class DevicesCommand
{
    public const string Name = "devices";

    public const string Confirm = "confirm";

    public const string Remove = "remove";

    public const string Address = "address";

    /// <summary>In the place of an address: removes the stored one.</summary>
    public const string NoAddress = "none";

    public const string Usage =
        "Usage: devices                      lists the devices registered for Face ID\n"
        + "       devices confirm              asks whether to register the device that waits\n"
        + "       devices remove <name>        removes a device (quote a name with spaces)\n"
        + "       devices address              shows the page's address for Face ID\n"
        + "       devices address <address>    sets it, for example https://mac.example.ts.net:8443\n"
        + "       devices address none         removes it\n"
        + "Each also takes --TokenFile <file>.";

    public const string UnreadableText =
        "The list of devices can't be read: devices.json in the data folder is a link, has a wrong owner or "
        + "mode, or isn't valid, or the folder itself isn't private. Nothing was changed. Correct or remove the "
        + "file, on a Mac usually in ~/Library/Application Support/PRWatch.";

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
        "A device with this name is registered already. Remove it first, or register again with another name. "
        + "Nothing was registered.";

    public const string AlreadyText = "This passkey is registered already. Nothing was changed.";

    public const string TooManyText =
        "20 devices are registered, which is the most. Remove one first. Nothing was registered.";

    public const string NotSavedText = "The device can't be saved. Nothing was registered. Start again on the page.";

    public const string SavedText = "Registered.";

    public const string UnknownText = "No device has this name. Nothing was changed.";

    public const string NotRemovedText = "The list can't be saved. Nothing was removed.";

    public const string RemovedText =
        "Removed. The passkey stays on the device until you delete it there in the Passwords app.";

    /// <summary>Under the list while no address is known, whatever the reason: the command it names says
    /// more.</summary>
    public const string ListNoAddressText =
        "The page's address isn't known, so no device can be registered. See: scripts/launch-agent.sh devices address";

    public const string NoAddressText =
        "No address is set, so no device can be registered. Set the address at which you open PRWatch's page over "
        + "Tailscale (tailscale serve status shows it):\n"
        + "scripts/launch-agent.sh devices address https://<machine>.<tailnet>.ts.net[:<port>]";

    public const string AddressFormText =
        "This is not an address that PRWatch's page can have. The right form is "
        + "https://<machine>.<tailnet>.ts.net, with :<port> after it for a port other than 443, and nothing else. "
        + "Nothing was changed.";

    public const string AddressUnreadableText =
        "The address can't be read: face-id-address.json in the data folder is a link, has a wrong owner or "
        + "mode, or isn't valid, or the folder itself isn't private. No device can be registered. Set the address "
        + "again:\n"
        + "scripts/launch-agent.sh devices address https://<machine>.<tailnet>.ts.net[:<port>]";

    public const string ElsewhereUnreadableText =
        "The address can't be read: page-address.json in the data folder, which counts for a machine connected "
        + "to a page server elsewhere, can't be used. No device can be registered. Correct or remove that file.";

    public const string FromStoredText = "It comes from face-id-address.json (devices address).";

    public const string FromElsewhereText =
        "It comes from page-address.json: this machine is connected to a page server elsewhere.";

    public const string ElsewhereText =
        "This machine has the file page-address.json for a page server elsewhere, and Face ID uses the address in it. "
        + "Nothing was changed.";

    /// <summary>Before the question whether to remove the stored address while another one counts.</summary>
    public const string NotInForceText =
        "This is only the stored address in face-id-address.json. Face ID uses page-address.json, which stays. A "
        + "registration that waits ends.";

    public const string SameAddressText = "This address is set already. Nothing was changed.";

    public const string NoneSetText = "No address is set. Nothing was changed.";

    /// <summary>For <c>none</c> with nothing stored while another file counts.</summary>
    public const string NoneStoredText =
        "No address is stored in face-id-address.json, and page-address.json stays. Nothing was changed.";

    public const string AddressEffectText =
        "Devices registered for another address stay in the list but don't count. A registration that waits ends.";

    public const string AskAddressText = "Change the address? [y/N] ";

    public const string AddressKeptText = "The address was not changed.";

    public const string AddressBusyText =
        "The address can't be locked: something else is changing it, or the data folder can't be used. Nothing "
        + "was changed.";

    public const string AddressNotSavedText =
        "The change can't be saved. The address was not changed, but a registration that waited may have ended.";

    public const string AddressSavedText = "Saved.";

    public const string AddressRemovedText = "Removed.";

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

    /// <summary>Runs the command in <paramref name="args"/> and gives the exit code: 0 done, 1 refused, declined or
    /// failed, 2 a wrong command line.</summary>
    public int Run(IReadOnlyList<string> args)
    {
        if (!IsCommand(args) || !TryRead(args, out List<string> words, out string? tokenFile))
        {
            return Say(Usage, DevOptions.RefusedExitCode);
        }

        if (words is not ([] or [Confirm] or [Remove, _] or [Address] or [Address, _]))
        {
            return Say(Usage, DevOptions.RefusedExitCode);
        }

        if (system.IsWindows)
        {
            return Say(HostSystem.NoFaceIdText + " Nothing was changed.", 1);
        }

        DeviceFiles files = new(DataPaths.DataFolder(tokenFile), time);
        return words switch
        {
            [Confirm] => Ask(files),
            [Remove, string name] => RemoveDevice(files, name),
            [Address] => ShowAddress(files),
            [Address, NoAddress] => ChangeAddress(files, null),
            [Address, string text] => DeviceFiles.ReadTailnetAddress(text) is { } address
                ? ChangeAddress(files, address)
                : Say(AddressFormText, DevOptions.RefusedExitCode),
            _ => List(files),
        };
    }

    private int List(DeviceFiles files)
    {
        if (files.ReadList() is not { } devices)
        {
            return Say(UnreadableText, 1);
        }

        PageAddress? address = files.ReadAddress().Address;
        foreach (Device device in devices)
        {
            output.WriteLine(device.Name + ", registered " + Date(device.RegisteredAt) + " for " + device.Address
                + (address is not null && address.Text != device.Address ? AgainText : ""));
        }

        output.WriteLine(devices.Count == 0 ? EmptyText : AddressText);
        return address is null ? Say(ListNoAddressText, 0) : 0;
    }

    private int ShowAddress(DeviceFiles files)
    {
        DeviceAddress now = files.ReadAddress();
        if (now.Unusable)
        {
            return Say(now.Elsewhere ? ElsewhereUnreadableText : AddressUnreadableText, 1);
        }

        if (now.Address is null)
        {
            return Say(NoAddressText, 0);
        }

        output.WriteLine("Address: " + now.Address.Text);
        return Say(now.Elsewhere ? FromElsewhereText : FromStoredText, 0);
    }

    /// <summary>Stores <paramref name="wanted"/>, or removes the stored address without one, after a yes.</summary>
    private int ChangeAddress(DeviceFiles files, PageAddress? wanted)
    {
        DeviceAddress now = files.ReadAddress();
        bool elsewhere = now.Elsewhere;
        if (elsewhere && wanted is not null)
        {
            return RefuseElsewhere(now);
        }

        DeviceAddress stored = files.ReadStoredAddress();
        if (!stored.Unusable && stored.Address == wanted)
        {
            return Say(wanted is not null ? SameAddressText : elsewhere ? NoneStoredText : NoneSetText, 0);
        }

        output.WriteLine("Old address: " + (stored.Unusable ? "can't be read" : stored.Address?.Text ?? NoAddress));
        output.WriteLine("New address: " + (wanted?.Text ?? NoAddress));
        output.WriteLine(elsewhere ? NotInForceText : AddressEffectText);
        // As in Ask, the lock isn't held meanwhile.
        if (!IsYes(AskAddressText))
        {
            return Say(AddressKeptText, 1);
        }

        using SettingsLock? held = files.Lock();
        if (held is null)
        {
            return Say(AddressBusyText, 1);
        }

        if (wanted is not null && files.ReadAddress() is { Elsewhere: true } found)
        {
            return RefuseElsewhere(found);
        }

        // The request first: none may wait for an address that no longer counts.
        if (!files.RemoveRequest() || !(wanted is null ? files.RemoveAddress() : files.SaveAddress(wanted)))
        {
            return Say(AddressNotSavedText, 1);
        }

        return Say(wanted is null ? AddressRemovedText : AddressSavedText, 0);
    }

    /// <summary>Why no address is set on a machine that is connected to a page server elsewhere.</summary>
    private int RefuseElsewhere(DeviceAddress found) =>
        Say(found.Unusable ? ElsewhereUnreadableText + " Nothing was changed." : ElsewhereText, 1);

    private bool IsYes(string question)
    {
        output.Write(question);
        output.Flush();
        return input.ReadLine()?.Trim() is "y" or "Y" or "yes";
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
        bool yes = IsYes(AskText);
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

    /// <summary>Uses the request up, then stores its device: a request never counts twice, whatever fails
    /// after.</summary>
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
        if (!files.SaveList([.. devices, device]))
        {
            return Say(NotSavedText, 1);
        }

        files.KeepFaceId();
        return Say(SavedText, 0);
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
